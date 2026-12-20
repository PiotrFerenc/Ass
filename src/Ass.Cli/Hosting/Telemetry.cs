using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Ass.Cli.Hosting;

public static class Telemetry
{
    public const string AgentSourceName = "Ass.Agent";

    /// <summary>
    /// Exports the agent's activity source over OTLP when OTEL_EXPORTER_OTLP_ENDPOINT is set. Without it nothing is registered:
    /// a tracer with no exporter would only make every span be created and thrown away.
    /// (The console exporter is intentionally never used: it would corrupt the TUI.)
    /// </summary>
    public static IServiceCollection AddAssTelemetry(this IServiceCollection services, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(env("OTEL_EXPORTER_OTLP_ENDPOINT"))) return services;
        services.AddOpenTelemetry().WithTracing(t => t.AddSource(AgentSourceName).AddOtlpExporter());
        return services;
    }
}
