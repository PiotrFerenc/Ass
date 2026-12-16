using Ass.Agent.Providers;
using Ass.Application.Models;
using Ass.Cli.Hosting;
using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Startup;

/// <summary>Friendly first-run help when provider/model/API key are not configured. Never asks for the key interactively.</summary>
public static class FirstRunGuidance
{
    public static IReadOnlyList<string> Check(AssSettings s, IEnumerable<IChatClientProvider> providers)
    {
        var problems = new List<string>();
        var list = providers.ToList();
        if (string.IsNullOrWhiteSpace(s.Provider)) problems.Add("provider");
        else if (list.FirstOrDefault(p => string.Equals(p.Name, s.Provider.Trim(), StringComparison.OrdinalIgnoreCase)) is { } p)
        {
            if (string.IsNullOrWhiteSpace(s.Model)) problems.Add("model");
            if (p.RequiresApiKey && string.IsNullOrWhiteSpace(s.ApiKey)) problems.Add("apiKey");
        }
        else problems.Add("provider-unknown");
        if (problems.Contains("provider") && string.IsNullOrWhiteSpace(s.Model)) problems.Add("model");
        return problems;
    }

    public static void Render(IAnsiConsole console, Theme theme, AppPaths paths, IReadOnlyList<string> problems, IEnumerable<IChatClientProvider> providers)
    {
        void W(string t, Style? st = null) { console.Write(new Text(t, st ?? theme.Plain)); console.WriteLine(); }
        var names = string.Join(", ", providers.Select(p => p.Name).Order(StringComparer.Ordinal));
        W("Ass is not configured yet.", theme.Warning);
        W($"Missing: {string.Join(", ", problems.Select(Describe))}", theme.Plain);
        W("");
        W("1. Create the user settings file (outside any repository):", theme.Accent);
        W($"     {paths.UserSettingsFile}");
        W("   with content like:");
        W("     {");
        W("       \"provider\": \"anthropic\",");
        W("       \"model\": \"<model id>\",");
        W("       \"apiKey\": \"<your key>\"");
        W("     }");
        W($"   Available providers: {names}.", theme.Dim);
        W("");
        W("2. Or keep the key out of files and set an environment variable:", theme.Accent);
        W("     ANTHROPIC_API_KEY, OPENAI_API_KEY, AZURE_OPENAI_API_KEY or ASS_API_KEY");
        W("");
        W("Never put the API key in the project (.ass/settings.json): it is ignored there and could end up in git.", theme.Warning);
        W($"Project-level settings (model, command allow/deny lists) go to: {paths.ProjectSettingsFile}", theme.Dim);
    }

    private static string Describe(string p) => p switch
    {
        "provider" => "provider",
        "provider-unknown" => "known provider",
        "model" => "model",
        "apiKey" => "API key",
        _ => p,
    };
}
