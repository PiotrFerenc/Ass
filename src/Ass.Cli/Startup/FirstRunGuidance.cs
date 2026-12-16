using Ass.Agent.Providers;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Startup;

/// <summary>Friendly first-run help when the model is not configured. Endpoint, headers and key are optional. Never asks for secrets interactively.</summary>
public static class FirstRunGuidance
{
    public static IReadOnlyList<string> Check(AssSettings s, IEnumerable<IChatClientProvider> providers)
    {
        var problems = new List<string>();
        if (!providers.Any(p => string.Equals(p.Name, s.EffectiveProvider, StringComparison.OrdinalIgnoreCase))) problems.Add("provider-unknown");
        if (string.IsNullOrWhiteSpace(s.Model)) problems.Add("model");
        return problems;
    }

    public static void Render(IAnsiConsole console, Theme theme, AppPaths paths, IReadOnlyList<string> problems, IEnumerable<IChatClientProvider> providers)
    {
        void W(string t, Style? st = null) { console.Write(new Text(t, st ?? theme.Plain)); console.WriteLine(); }
        var names = string.Join(", ", providers.Select(p => p.Name).Order(StringComparer.Ordinal));
        W("Ass is not configured yet.", theme.Warning);
        W($"Missing: {string.Join(", ", problems.Select(Describe))}", theme.Plain);
        W("");
        W("1. Edit the configuration file beside the program (standard appsettings.json, section \"Ass\"):", theme.Accent);
        W($"     {paths.AppSettingsFile}");
        W("   with content like (OpenAI-compatible endpoint, e.g. a company LLM gateway):");
        W("     { \"Ass\": { \"Model\": \"<model id>\", \"Endpoint\": \"https://llm.internal.example/v1\",");
        W("                \"Headers\": { \"X-Tenant\": \"<value>\" }, \"ApiKey\": \"<key, optional>\" } }");
        W($"   Provider: {names} (optional, the default). Endpoint defaults to https://api.openai.com/v1.", theme.Dim);
        W("   If that directory is read-only (dotnet tool) use the user override file instead:");
        W($"     {paths.UserSettingsFile}");
        W("   (same format; it overrides appsettings.json and receives /model changes).");
        W("");
        W("2. Or use environment variables (they override both files):", theme.Accent);
        W("     ASS_Ass__Model, ASS_Ass__Endpoint, ASS_Ass__Headers__<Header-Name>   (prefix ASS_, \"__\" separates sections)");
        W("     API key (optional): OPENAI_API_KEY, ASS_API_KEY or ASS_Ass__ApiKey");
        W("");
        W("Never commit a file containing the API key or header values; they are never logged.", theme.Warning);
    }

    private static string Describe(string p) => p switch
    {
        "provider-unknown" => "known provider (only \"openai\" is available)",
        "model" => "model",
        _ => p,
    };
}
