using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace Ass.Cli.Hosting;

/// <summary>Known secret values (API keys) that must never reach logs (SEC-5).</summary>
public sealed class SecretRegistry
{
    private readonly ConcurrentDictionary<string, byte> _secrets = new(StringComparer.Ordinal);

    public void Register(string? secret)
    {
        if (!string.IsNullOrWhiteSpace(secret) && secret.Length >= 6) _secrets[secret] = 0;
    }

    public string Scrub(string text)
    {
        foreach (var s in _secrets.Keys) text = text.Replace(s, "***", StringComparison.Ordinal);
        return KeyShape.Replace(text, "***");
    }

    public bool ContainsSecret(string text) => Scrub(text) != text;

    // Common API key shapes (sk-..., sk-ant-...) even when the registry does not know them yet.
    private static readonly Regex KeyShape = new(@"\bsk-[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled);
}

/// <summary>Serilog sink decorator: scrubs registered secrets from messages and properties, and masks ApiKey-named properties.</summary>
public sealed class RedactingSink(ILogEventSink inner, SecretRegistry secrets) : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var props = logEvent.Properties.Select(p => new LogEventProperty(p.Key, Scrub(p.Key, p.Value))).ToList();
        var exception = logEvent.Exception;
        if (exception is not null && secrets.ContainsSecret(exception.ToString()))
        {
            props.Add(new LogEventProperty("ExceptionRedacted", new ScalarValue(exception.GetType().FullName)));
            exception = null;
        }
        inner.Emit(new LogEvent(logEvent.Timestamp, logEvent.Level, exception, ScrubTemplate(logEvent.MessageTemplate), props));
    }

    private MessageTemplate ScrubTemplate(MessageTemplate t)
    {
        var text = secrets.Scrub(t.Text);
        return text == t.Text ? t : new Serilog.Parsing.MessageTemplateParser().Parse(text.Replace("{", "{{").Replace("}", "}}"));
    }

    private LogEventPropertyValue Scrub(string name, LogEventPropertyValue value)
    {
        if (name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase) || name.Contains("Secret", StringComparison.OrdinalIgnoreCase) || name.Contains("Password", StringComparison.OrdinalIgnoreCase))
            return new ScalarValue("***");
        return value switch
        {
            ScalarValue { Value: string s } => new ScalarValue(secrets.Scrub(s)),
            SequenceValue seq => new SequenceValue(seq.Elements.Select(e => Scrub(name, e))),
            StructureValue st => new StructureValue(st.Properties.Select(p => new LogEventProperty(p.Name, Scrub(p.Name, p.Value))), st.TypeTag),
            DictionaryValue d => new DictionaryValue(d.Elements.Select(kv => new KeyValuePair<ScalarValue, LogEventPropertyValue>(kv.Key, Scrub(name, kv.Value)))),
            _ => value,
        };
    }
}
