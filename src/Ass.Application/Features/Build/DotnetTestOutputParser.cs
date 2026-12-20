using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Application.Features.Build;

/// <summary>A failed test. Message is truncated; Path/Line come from the first stack frame that has a source location.</summary>
public sealed record TestFailure(string Name, string? Message, string? Path, int? Line);

public sealed record TestRunReport(bool SummaryFound, int Passed, int Failed, int Skipped, int Total, IReadOnlyList<TestFailure> Failures, int OmittedFailures);

/// <summary>Pure parser for the console output of <c>dotnet test</c> (VSTest console logger; also tolerates Microsoft.Testing.Platform).</summary>
public static class DotnetTestOutputParser
{
    public const int MaxFailures = 30;
    public const int MaxMessageChars = 400;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);
    private const RegexOptions Opts = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // "  Failed Ns.Class.Method(arg: 1) [12 ms]"  /  MTP: "failed Ns.Class.Method (12ms)"
    private static readonly Regex VsTestHeader = new(@"^ {0,2}Failed\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$", Opts, Timeout);
    private static readonly Regex MtpHeader = new(@"^\s*failed\s+(?<name>\S.*?)\s+\([\d.,]+\s*m?s\)\s*$", Opts, Timeout);
    private static readonly Regex Summary = new(@"^\s*(?:Passed|Failed)!\s*-\s*Failed:\s*(?<f>\d+),\s*Passed:\s*(?<p>\d+),\s*Skipped:\s*(?<s>\d+),\s*Total:\s*(?<t>\d+)", Opts, Timeout);
    private static readonly Regex LegacyCount = new(@"^\s*(?<k>Total tests|Passed|Failed|Skipped)\s*:\s*(?<n>\d+)\s*$", Opts, Timeout);
    private static readonly Regex MtpCount = new(@"^\s*(?<k>total|failed|succeeded|skipped)\s*:\s*(?<n>\d+)\s*$", Opts, Timeout);
    private static readonly Regex FrameLocation = new(@"\s(?:in|from)\s+(?<file>.+?):(?:line\s+)?(?<line>\d+)\s*$", Opts, Timeout);

    private enum Section { None, Message, Stack, Other }

    private sealed class Builder(string name)
    {
        public string Name { get; } = name;
        public StringBuilder Message { get; } = new();
        public string? Path { get; set; }
        public int? Line { get; set; }
    }

    public static TestRunReport Parse(string? output, string? workspaceRoot = null, int maxFailures = MaxFailures) =>
        ParseLines(MSBuildOutputParser.SplitLines(output), workspaceRoot, maxFailures);

    /// <summary>Same as <see cref="Parse"/> for output that is already split by <see cref="MSBuildOutputParser.SplitLines"/>.</summary>
    internal static TestRunReport ParseLines(IReadOnlyList<string> lines, string? workspaceRoot = null, int maxFailures = MaxFailures)
    {
        var failures = new List<Builder>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        Builder? cur = null;
        var section = Section.None;
        int passed = 0, failed = 0, skipped = 0, total = 0;
        var summary = false;
        int lp = 0, lf = 0, ls = 0, lt = 0;
        var legacy = false;
        var mtp = false;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 4000) line = line[..4000];
            try
            {
                var sm = Summary.Match(line);
                if (sm.Success)
                {
                    summary = true;
                    failed += int.Parse(sm.Groups["f"].Value, CultureInfo.InvariantCulture);
                    passed += int.Parse(sm.Groups["p"].Value, CultureInfo.InvariantCulture);
                    skipped += int.Parse(sm.Groups["s"].Value, CultureInfo.InvariantCulture);
                    total += int.Parse(sm.Groups["t"].Value, CultureInfo.InvariantCulture);
                    cur = null; section = Section.None;
                    continue;
                }

                var hm = VsTestHeader.Match(line);
                if (!hm.Success) hm = MtpHeader.Match(line);
                if (hm.Success)
                {
                    var name = hm.Groups["name"].Value;
                    cur = names.Add(name) ? new Builder(name) : null;
                    if (cur is not null) failures.Add(cur);
                    section = Section.None;
                    continue;
                }

                var trimmed = line.Trim();
                if (cur is not null)
                {
                    if (trimmed == "Error Message:") { section = Section.Message; continue; }
                    if (trimmed == "Stack Trace:") { section = Section.Stack; continue; }
                    if (trimmed is "Standard Output Messages:" or "Standard Output" or "Standard Error Messages:" or "Standard Error") { section = Section.Other; continue; }
                    if (section == Section.Message && trimmed.Length > 0 && cur.Message.Length <= MaxMessageChars)
                    {
                        if (cur.Message.Length > 0) cur.Message.Append('\n');
                        cur.Message.Append(trimmed);
                        continue;
                    }
                    if (section == Section.Stack && cur.Path is null && trimmed.StartsWith("at ", StringComparison.Ordinal))
                    {
                        var fm = FrameLocation.Match(trimmed);
                        if (fm.Success) { cur.Path = MSBuildOutputParser.Relative(fm.Groups["file"].Value, workspaceRoot); cur.Line = int.Parse(fm.Groups["line"].Value, CultureInfo.InvariantCulture); }
                        continue;
                    }
                    if (section != Section.None) continue;
                }

                var lm = LegacyCount.Match(line);
                if (lm.Success)
                {
                    legacy = true;
                    var n = int.Parse(lm.Groups["n"].Value, CultureInfo.InvariantCulture);
                    switch (lm.Groups["k"].Value) { case "Total tests": lt = n; break; case "Passed": lp = n; break; case "Failed": lf = n; break; default: ls = n; break; }
                    continue;
                }
                var mm = MtpCount.Match(line);
                if (mm.Success)
                {
                    mtp = true;
                    var n = int.Parse(mm.Groups["n"].Value, CultureInfo.InvariantCulture);
                    switch (mm.Groups["k"].Value) { case "total": lt = n; break; case "succeeded": lp = n; break; case "failed": lf = n; break; default: ls = n; break; }
                }
            }
            catch (RegexMatchTimeoutException) { }
            catch (OverflowException) { }
        }

        if (!summary && (legacy || mtp) && lt > 0) { summary = true; passed = lp; failed = lf; skipped = ls; total = lt; }

        var all = failures.Select(b =>
        {
            var msg = b.Message.ToString().Trim();
            if (msg.Length > MaxMessageChars) msg = msg[..MaxMessageChars] + "...";
            return new TestFailure(b.Name, msg.Length == 0 ? null : msg, b.Path, b.Line);
        }).ToList();
        var kept = all.Take(Math.Max(0, maxFailures)).ToList();
        if (all.Count > failed) failed = all.Count;
        return new TestRunReport(summary, passed, failed, skipped, total, kept, all.Count - kept.Count);
    }
}
