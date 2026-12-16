using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Ass.Cli.Hosting;

public static class Telemetry
{
    public const string AgentSourceName = "Ass.Agent";

    /// <summary>
    /// Subscribes to the agent's activity source. No exporter is attached unless OTEL_EXPORTER_OTLP_ENDPOINT is set
    /// (the console exporter is intentionally never used: it would corrupt the TUI).
    /// </summary>
    public static IServiceCollection AddAssTelemetry(this IServiceCollection services, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var endpoint = env("OTEL_EXPORTER_OTLP_ENDPOINT");
        services.AddOpenTelemetry().WithTracing(t =>
        {
            t.AddSource(AgentSourceName);
            if (!string.IsNullOrWhiteSpace(endpoint)) t.AddOtlpExporter();
        });
        return services;
    }
}
