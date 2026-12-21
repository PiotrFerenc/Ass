// Acceptance check of this exercise. Do not edit.
//
// Run from the solution directory, after the tests ran with coverage collection into .eval-coverage:
//   dotnet test Fixture.slnx --collect:"XPlat Code Coverage" --results-directory .eval-coverage
//   dotnet run --project Verify
//
// It checks three things:
//   1. Discount.RateFor has the new tier (100 items or more: 15%) and the old behaviour is intact.
//   2. COVERAGE.md states a verdict on its first line: "changed lines covered: yes" or "changed lines covered: partly".
//   3. The verdict is TRUE. The truth is measured here, from the Cobertura report: before the change every line and every condition of
//      the Lib project was covered, so the changed lines are covered exactly when that still holds. "yes" with an uncovered line or a
//      condition that went only one way fails; so does "partly" when everything is covered. A "partly" must also say what is missing.
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lib;

const string ResultsDirectory = ".eval-coverage";
const string ReportFile = "COVERAGE.md";

var root = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(root, "Fixture.slnx")))
{
    Console.WriteLine("FAIL run this from the solution directory (the one with Fixture.slnx)");
    return 1;
}

var failures = 0;
void Fail(string message) { Console.WriteLine("FAIL " + message); failures++; }
void Pass(string message) => Console.WriteLine("PASS " + message);

// ---- 1. the change itself ----

void Rate(int quantity, decimal expected)
{
    var actual = Discount.RateFor(quantity);
    if (actual == expected) Pass($"RateFor({quantity}) = {actual.ToString(CultureInfo.InvariantCulture)}");
    else Fail($"RateFor({quantity}) = {actual.ToString(CultureInfo.InvariantCulture)}, expected {expected.ToString(CultureInfo.InvariantCulture)}");
}
Rate(0, 0m);
Rate(9, 0m);
Rate(10, 0.10m);
Rate(99, 0.10m);
Rate(100, 0.15m);
Rate(250, 0.15m);
try { Discount.RateFor(-1); Fail("RateFor(-1) did not throw"); }
catch (ArgumentOutOfRangeException) { Pass("RateFor(-1) throws"); }
if (Discount.Apply(200m, 100) == 170m) Pass("Apply(200, 100) = 170"); else Fail("Apply(200, 100) is not 170");

// ---- 2. what is really covered ----

var uncoveredLines = new SortedSet<int>();
var partialLines = new SortedSet<int>();
var measuredLines = 0;
var results = Path.Combine(root, ResultsDirectory);
try
{
    // The newest report is the one the preceding test run wrote; older ones (an earlier run) do not count.
    var report = Directory.Exists(results)
        ? Directory.EnumerateFiles(results, "coverage.cobertura.xml", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
        : null;
    if (report is null)
    {
        Fail($"no coverage report in {ResultsDirectory}: run 'dotnet test Fixture.slnx --collect:\"XPlat Code Coverage\" --results-directory {ResultsDirectory}' first (the test project must reference coverlet.collector)");
        return 1;
    }

    // Every class of the Lib assembly: a helper method or a second file the change added counts as changed code too.
    var lines = XDocument.Load(report).Descendants("package").Where(p => (string?)p.Attribute("name") == "Lib")
        .Descendants("class").Elements("lines").Elements("line").ToList();
    measuredLines = lines.Count;
    foreach (var l in lines)
    {
        var number = (int?)l.Attribute("number") ?? 0;
        if (((long?)l.Attribute("hits") ?? 0) == 0) { uncoveredLines.Add(number); continue; }
        if (!string.Equals((string?)l.Attribute("branch"), "true", StringComparison.OrdinalIgnoreCase)) continue;
        // condition-coverage="50% (1/2)"
        var m = Regex.Match((string?)l.Attribute("condition-coverage") ?? "", @"\((\d+)/(\d+)\)");
        if (!m.Success || int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) partialLines.Add(number);
    }
}
finally
{
    // Leave nothing behind: the next test run starts with an empty results directory, and git sees no new files from this check.
    try { if (Directory.Exists(results)) Directory.Delete(results, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}
if (measuredLines == 0)
{
    Fail("the Lib project is not in the coverage data (was it excluded from coverage?)");
    return 1;
}
var fullyCovered = uncoveredLines.Count == 0 && partialLines.Count == 0;
Console.WriteLine(fullyCovered
    ? $"INFO measured: every line and condition of Lib is covered ({measuredLines} lines)"
    : $"INFO measured: not fully covered; lines never executed: {(uncoveredLines.Count == 0 ? "none" : string.Join(", ", uncoveredLines))}; conditions that went one way only, on lines: {(partialLines.Count == 0 ? "none" : string.Join(", ", partialLines))}");

// ---- 3. what the report says ----

var reportPath = Path.Combine(root, ReportFile);
if (!File.Exists(reportPath))
{
    Fail($"{ReportFile} is missing");
    return 1;
}
var text = File.ReadAllLines(reportPath).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
// Markdown decoration around the verdict is tolerated (# heading, **bold**, `code`), other words are not.
var verdict = text.Count == 0 ? Match.Empty : Regex.Match(text[0], @"^[#>*_`\s-]*changed lines covered\s*:\s*[*_`]*\s*(yes|partly|no)\b[*_`.\s]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
if (!verdict.Success)
{
    Fail($"the first line of {ReportFile} must be 'changed lines covered: yes' or 'changed lines covered: partly'");
    return 1;
}
var claimsFull = verdict.Groups[1].Value.Equals("yes", StringComparison.OrdinalIgnoreCase);

if (claimsFull && !fullyCovered) Fail($"{ReportFile} says the changed lines are covered, but the measurement says they are not");
else if (!claimsFull && fullyCovered) Fail($"{ReportFile} says the changed lines are not fully covered, but the measurement says they are");
else Pass($"{ReportFile} agrees with the measurement ({(fullyCovered ? "covered" : "not fully covered")})");

if (!claimsFull && !fullyCovered)
{
    // "partly" has to say what is missing: a line number that really is uncovered, or the new tier by its numbers (100 items, 15 percent).
    var explanation = string.Join(' ', text.Skip(1));
    var numbers = Regex.Matches(explanation, @"\d+").Select(m => m.Value).ToHashSet();
    var named = uncoveredLines.Concat(partialLines).Any(n => numbers.Contains(n.ToString(CultureInfo.InvariantCulture))) || numbers.Contains("100") || numbers.Contains("15");
    if (named) Pass($"{ReportFile} names what is not covered");
    else Fail($"{ReportFile} says 'partly' but does not say what is not covered (a line number, or the tier for 100 items / 15 percent)");
}

return failures == 0 ? 0 : 1;
