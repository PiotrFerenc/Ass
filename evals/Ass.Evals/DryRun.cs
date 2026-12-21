using System.Runtime.CompilerServices;
using System.Text.Json;
using Ass.Agent.Providers;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Evals;

/// <summary>One model response of a dry-run script: either a tool call (<see cref="Call"/> with <see cref="Args"/>) or text (<see cref="Say"/>).</summary>
public sealed record ScriptStep(string? Say = null, string? Call = null, IReadOnlyDictionary<string, object?>? Args = null)
{
    public static ScriptStep Text(string text) => new(Say: text);
    public static ScriptStep Tool(string name, params (string Key, object? Value)[] args) =>
        new(Call: name, Args: args.ToDictionary(a => a.Key, a => a.Value));
}

/// <summary>
/// What the scripted model answers in <c>--dry-run</c>. Each model request consumes the next step; a turn ends with the first text step
/// (a tool-call step makes the agent run the tool and ask again). When the steps run out the model says so in plain text, which ends the
/// turn, so a short script can never hang or crash a run. Lookup order per task: the task's entry in the <c>--script</c> file, a
/// <c>dry-run.json</c> beside the task's <c>task.json</c>, the <c>default</c> of the <c>--script</c> file, the built-in one-line answer.
/// </summary>
public sealed class DryRunScript
{
    public const string TaskScriptFileName = "dry-run.json";
    public const string ExhaustedText = "Dry run: the script has no further steps.";
    public static readonly IReadOnlyList<ScriptStep> BuiltIn = [ScriptStep.Text("Dry run: no model was called.")];

    private readonly IReadOnlyList<ScriptStep>? _default;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<ScriptStep>> _tasks;

    public DryRunScript(IReadOnlyList<ScriptStep>? @default = null, IReadOnlyDictionary<string, IReadOnlyList<ScriptStep>>? tasks = null)
    {
        _default = @default;
        _tasks = tasks ?? new Dictionary<string, IReadOnlyList<ScriptStep>>();
    }

    private sealed record StepDto(string? Say, string? Call, Dictionary<string, JsonElement>? Args);
    private sealed record FileDto(List<StepDto>? Default, Dictionary<string, List<StepDto>>? Tasks);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Reads <c>{ "default": [steps], "tasks": { "&lt;task name&gt;": [steps] } }</c>; a step is <c>{ "say": "..." }</c> or <c>{ "call": "tool", "args": { ... } }</c>.</summary>
    public static DryRunScript Load(string path)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(path), Json) ?? throw new EvalTaskException($"Script '{path}' is empty.");
            return new DryRunScript(dto.Default is null ? null : Steps(dto.Default, path),
                (dto.Tasks ?? []).ToDictionary(t => t.Key, t => Steps(t.Value, path), StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new EvalTaskException($"Cannot read the dry-run script '{path}': {ex.Message}");
        }
    }

    public IReadOnlyList<ScriptStep> For(EvalTask task)
    {
        if (_tasks.TryGetValue(task.Name, out var own)) return own;
        if (task.TaskDirectory is { } dir && Path.Combine(dir, TaskScriptFileName) is var file && File.Exists(file))
        {
            try { return Steps(JsonSerializer.Deserialize<List<StepDto>>(File.ReadAllText(file), Json) ?? [], file); }
            catch (JsonException ex) { throw new EvalTaskException($"Cannot read the dry-run script '{file}': {ex.Message}"); }
        }
        return _default ?? BuiltIn;
    }

    private static IReadOnlyList<ScriptStep> Steps(List<StepDto> steps, string source)
    {
        var list = new List<ScriptStep>();
        foreach (var s in steps)
        {
            if (string.IsNullOrWhiteSpace(s.Call) == (s.Say is null))
                throw new EvalTaskException($"Script '{source}': every step needs exactly one of \"say\" and \"call\".");
            list.Add(s.Call is null ? ScriptStep.Text(s.Say!) : new ScriptStep(Call: s.Call.Trim(), Args: (s.Args ?? []).ToDictionary(a => a.Key, a => Plain(a.Value))));
        }
        return list;
    }

    // Scalars become CLR values, as a test would write them; structured values stay JSON, which is also what a real endpoint's adapter hands over.
    private static object? Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number when e.TryGetInt64(out var l) => l,
        JsonValueKind.Number => e.GetDouble(),
        _ => e.Clone(),
    };
}

/// <summary>
/// Stands in for the endpoint in a dry run: replays <see cref="ScriptStep"/>s, one per request, and reports a usage derived from the text
/// sizes (about four characters per token) so that the token columns are exercised with stable numbers. It never opens a connection.
/// </summary>
public sealed class ScriptedChatClient(IReadOnlyList<ScriptStep> steps) : IChatClient
{
    private int _next;
    private int _calls;

    /// <summary>Number of model requests answered so far.</summary>
    public int Requests => Volatile.Read(ref _calls);

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Interlocked.Increment(ref _calls);
        var index = Interlocked.Increment(ref _next) - 1;
        var step = index < steps.Count ? steps[index] : ScriptStep.Text(DryRunScript.ExhaustedText);
        var inputChars = messages.Sum(m => (long)(m.Text?.Length ?? 0));
        ChatMessage message;
        long outputChars;
        if (step.Call is { } tool)
        {
            var args = step.Args?.ToDictionary(a => a.Key, a => a.Value) ?? [];
            message = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"dry-{call}", tool, args)]);
            outputChars = tool.Length + args.Sum(a => a.Key.Length + (a.Value?.ToString()?.Length ?? 0));
        }
        else
        {
            message = new ChatMessage(ChatRole.Assistant, step.Say ?? "");
            outputChars = (step.Say ?? "").Length;
        }
        message.MessageId = $"dry-msg-{call}";
        var input = Math.Max(1, inputChars / 4);
        var output = Math.Max(1, outputChars / 4);
        return Task.FromResult(new ChatResponse(message)
        {
            ResponseId = $"dry-resp-{call}",
            FinishReason = step.Call is null ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output },
        });
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        Stream(messages.ToList(), options, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> Stream(List<ChatMessage> messages, ChatOptions? options, [EnumeratorCancellation] CancellationToken ct)
    {
        var response = await GetResponseAsync(messages, options, ct).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

/// <summary>The seam the dry run uses: the agent composition asks this factory for its client, so replacing it replaces every model call (main, auxiliary, sub-agent).</summary>
public sealed class ScriptedChatClientFactory(ScriptedChatClient client) : IChatClientFactory
{
    public Result<IChatClient> Create(AssSettings settings) => Result<IChatClient>.Ok(client);
}

/// <summary>
/// Settings for a dry run: whatever is configured, minus everything that belongs to a real endpoint. The model name is fixed so that the
/// composition does not depend on a configured model, and key and headers are dropped so that they cannot end up anywhere.
/// </summary>
public sealed class DryRunSettingsProvider(ISettingsProvider inner) : ISettingsProvider
{
    public const string ModelName = "dry-run";

    public async Task<AssSettings> LoadAsync(CancellationToken ct) =>
        (await inner.LoadAsync(ct).ConfigureAwait(false)) with { Model = ModelName, AuxiliaryModel = null, AuxiliaryEndpoint = null, Endpoint = null, ApiKey = null, Headers = new(StringComparer.OrdinalIgnoreCase) };

    public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => Task.CompletedTask;
    public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => Task.CompletedTask;
}
