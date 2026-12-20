using Ass.Cli.Adapters;
using Ass.Cli.Hosting;
using Ass.Cli.Startup;
using Ass.Cli.Ui;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Spectre.Console;

return await CliProgram.RunAsync(args);

internal static class CliProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        var console = AnsiConsole.Console;

        if (args.Length > 1 || args.Any(a => a.StartsWith('-')))
        {
            console.WriteLine("Usage: ass [path]");
            console.WriteLine("  path  directory of the solution to work in (default: current directory).");
            return args.Any(a => a is "-h" or "--help") ? 0 : 64;
        }

        var rootArg = args.Length == 1 ? args[0] : Directory.GetCurrentDirectory();
        var root = Path.GetFullPath(rootArg);
        if (!Directory.Exists(root))
        {
            console.WriteLine($"Directory not found: {root}");
            return 66;
        }

        var paths = AppPaths.Resolve(root);
        var secrets = new SecretRegistry();

        var builder = CreateHostBuilder();

        // Logs go to a file only (never the console, which is the TUI) and are scrubbed of secrets.
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(secrets);
        builder.Services.AddSerilog(lc => lc
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Sink(new RedactingSink(
                new LoggerConfiguration().WriteTo.File(
                    Path.Combine(paths.LogDirectory, "ass-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    shared: true).CreateLogger(),
                secrets)));

        // Ctrl+C is owned by TurnCancellation (cancel turn / double press exits), not by the host lifetime.
        builder.Services.AddSingleton<IHostLifetime, DetachedHostLifetime>();
        builder.Services.AddAssTelemetry();
        builder.Services.AddAss(paths, console);

        using var host = builder.Build();
        await host.StartAsync();
        var sp = host.Services;
        var exit = 0;
        try
        {
            var cancellation = sp.GetRequiredService<TurnCancellation>();
            var theme = sp.GetRequiredService<Theme>();
            cancellation.Attach(outcome =>
            {
                var msg = outcome switch
                {
                    CancelOutcome.TurnCancelled => "Cancelling turn... (press Ctrl+C again within 2s to exit)",
                    CancelOutcome.ExitRequested => "Exiting.",
                    _ => "Press Ctrl+C again to exit (or type /exit).",
                };
                console.Write(new Text("\n" + msg, theme.Dim));
                console.WriteLine();
            });

            var startup = await sp.GetRequiredService<StartupCoordinator>().RunAsync(cancellation.ExitToken);
            if (!startup.ShouldRun) return startup.ExitCode;

            var session = sp.GetRequiredService<SessionHost>();
            var init = await session.InitializeAsync(cancellation.ExitToken, startup.Settings);
            if (init.IsFailure)
            {
                console.Write(new Text($"Cannot start the agent: {init.Error!.Message}", theme.Error));
                console.WriteLine();
                return 1;
            }
            if (session.SkillsStatus == Ass.Agent.Skills.ProjectSkillsStatus.Declined)
            {
                console.Write(new Text("Project skills were not loaded (not trusted).", theme.Dim));
                console.WriteLine();
            }

            await sp.GetRequiredService<ChatLoop>().RunAsync(cancellation.ExitToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            console.WriteLine($"Fatal error: {secrets.Scrub(ex.Message)}");
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Ass.Cli").LogError(ex, "Fatal error");
            exit = 1;
        }
        finally
        {
            await host.StopAsync();   // disposes the workspace and flushes logs when the container is disposed
        }
        return exit;
    }

    /// <summary>
    /// The host without the default configuration sources. The defaults would load appsettings.json from the content root, which
    /// here would be the user's project rather than Ass, and watch it for changes (on Linux a recursive watch over the whole workspace).
    /// Ass reads its own settings through ISettingsProvider; the host configuration only carries environment variables (the OTLP
    /// exporter reads its OTEL_* settings from it). The environment name still comes from DOTNET_ENVIRONMENT.
    /// </summary>
    internal static HostApplicationBuilder CreateHostBuilder(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var environment = env("DOTNET_ENVIRONMENT");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = string.IsNullOrWhiteSpace(environment) ? Environments.Production : environment,
        });
        builder.Configuration.AddEnvironmentVariables();
        var dev = builder.Environment.IsDevelopment();
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = dev, ValidateScopes = dev }));
        return builder;
    }
}

/// <summary>Host lifetime that does not hook SIGINT/Ctrl+C; the application handles cancellation itself.</summary>
internal sealed class DetachedHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
