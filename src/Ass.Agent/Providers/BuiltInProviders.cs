using System.ClientModel;
using System.ClientModel.Primitives;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI;

namespace Ass.Agent.Providers;

/// <summary>
/// The only provider: an OpenAI-compatible endpoint (Chat Completions). Endpoint and extra HTTP headers come from settings.
/// Errors never contain the API key or header values.
/// </summary>
internal sealed class OpenAiChatClientProvider : IChatClientProvider
{
    public const string DefaultEndpoint = "https://api.openai.com/v1";
    internal const string PlaceholderKey = "not-configured";

    /// <summary>
    /// Timeout of ONE network operation (sending the request, waiting for the response headers, one read of the response stream), not of
    /// the whole call: a streamed answer may take as long as it needs while data keeps arriving, but a silent connection is given up.
    /// Generous because a reasoning model can stay silent for a while before the first token. (The library default would be 100 s.)
    /// </summary>
    internal static readonly TimeSpan NetworkIdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Retries of transient failures (connection errors, 408, 429, 5xx; exponential back-off, Retry-After honoured) before the error is
    /// reported. Only requests whose response has not started are retried, so a streamed answer is never duplicated.
    /// </summary>
    internal const int MaxRetries = 3;

    private readonly ILogger _logger;
    private readonly PipelineTransport? _transport;

    public OpenAiChatClientProvider(ILoggerFactory? loggerFactory = null)
    {
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<OpenAiChatClientProvider>();
    }

    private readonly PipelinePolicy? _retryPolicy;

    /// <summary>Test seam: replaces the HTTP transport (and optionally the retry policy, to test retries without waiting).</summary>
    internal OpenAiChatClientProvider(ILoggerFactory? loggerFactory, PipelineTransport transport, PipelinePolicy? retryPolicy = null) : this(loggerFactory)
    {
        _transport = transport;
        _retryPolicy = retryPolicy;
    }

    public string Name => AssSettings.DefaultProvider;

    public Result<IChatClient> Create(AssSettings s)
    {
        var endpoint = ResolveEndpoint(s.Endpoint);
        if (endpoint.IsFailure) return Result<IChatClient>.Fail(endpoint.Error!);
        var headers = HeaderValidator.Validate(s.Headers);
        if (headers.IsFailure) return Result<IChatClient>.Fail(headers.Error!);

        if (endpoint.Value.Scheme == Uri.UriSchemeHttp)
            _logger.LogWarning("Endpoint {EndpointHost} uses plain http; traffic (including credentials) is not encrypted.", endpoint.Value.Host);

        var options = new OpenAIClientOptions
        {
            Endpoint = endpoint.Value,
            // Both stated explicitly instead of relying on library defaults: see the constants.
            NetworkTimeout = NetworkIdleTimeout,
            RetryPolicy = _retryPolicy ?? new ClientRetryPolicy(MaxRetries),
        };
        if (_transport is not null) options.Transport = _transport;
        if (headers.Value.Count > 0)
            // BeforeTransport runs after the client's own auth policy, so a configured Authorization header wins over the key.
            options.AddPolicy(new HeadersPolicy(headers.Value), PipelinePosition.BeforeTransport);

        var key = string.IsNullOrWhiteSpace(s.ApiKey) ? PlaceholderKey : s.ApiKey;
        var client = new OpenAIClient(new ApiKeyCredential(key), options);
        return Result<IChatClient>.Ok(client.GetChatClient(s.Model!).AsIChatClient());
    }

    internal static Result<Uri> ResolveEndpoint(string? configured)
    {
        var text = string.IsNullOrWhiteSpace(configured) ? DefaultEndpoint : configured.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return Result<Uri>.Fail("provider.invalid_config", "Ass:Endpoint must be an absolute http(s) URL, e.g. https://llm.internal.example/v1.");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return Result<Uri>.Fail("provider.invalid_config", "Ass:Endpoint must not contain credentials (user:password@); use Ass:Headers or Ass:ApiKey.");
        return Result<Uri>.Ok(uri);
    }

    /// <summary>Host (and port) of an endpoint for display; no userinfo, path or query string.</summary>
    public static string DisplayHost(string? endpoint) =>
        ResolveEndpoint(endpoint) is { IsSuccess: true } r ? r.Value.Authority : "(invalid endpoint)";

    private sealed class HeadersPolicy(IReadOnlyDictionary<string, string> headers) : PipelinePolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            ProcessNext(message, pipeline, currentIndex);
        }

        public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
        {
            Apply(message);
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        }

        private void Apply(PipelineMessage message)
        {
            foreach (var (name, value) in headers) message.Request.Headers.Set(name, value);
        }
    }
}

/// <summary>Validates user-supplied HTTP headers. Failures never echo header values.</summary>
internal static class HeaderValidator
{
    public const int MaxCount = 32;
    public const int MaxValueLength = 4096;
    private static readonly string[] Reserved = ["host", "content-length", "transfer-encoding", "connection", "content-type"];

    public static Result<IReadOnlyDictionary<string, string>> Validate(IReadOnlyDictionary<string, string>? headers)
    {
        var ok = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null || headers.Count == 0) return Result<IReadOnlyDictionary<string, string>>.Ok(ok);
        if (headers.Count > MaxCount) return Fail($"Ass:Headers has {headers.Count} entries; at most {MaxCount} are allowed.");
        foreach (var (name, value) in headers)
        {
            if (!IsToken(name)) return Fail($"Ass:Headers contains an invalid header name '{Printable(name)}' (RFC 9110 token characters only).");
            if (Reserved.Contains(name, StringComparer.OrdinalIgnoreCase)) return Fail($"Ass:Headers: header '{name}' is reserved and cannot be set.");
            if (value is null) return Fail($"Ass:Headers: header '{name}' has no value.");
            if (value.Length > MaxValueLength) return Fail($"Ass:Headers: the value of header '{name}' is longer than {MaxValueLength} characters.");
            if (value.Any(c => char.IsControl(c) && c != '\t')) return Fail($"Ass:Headers: the value of header '{name}' contains control characters (CR/LF are not allowed).");
            if (!ok.TryAdd(name, value)) return Fail($"Ass:Headers: header '{name}' is configured more than once.");
        }
        return Result<IReadOnlyDictionary<string, string>>.Ok(ok);
    }

    private static Result<IReadOnlyDictionary<string, string>> Fail(string message) =>
        Result<IReadOnlyDictionary<string, string>>.Fail("provider.invalid_config", message);

    private static bool IsToken(string name) =>
        name.Length is > 0 and <= 256 && name.All(c => c < 128 && (char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)));

    private static string Printable(string name) =>
        new(name.Take(40).Select(c => char.IsControl(c) ? '?' : c).ToArray());
}
