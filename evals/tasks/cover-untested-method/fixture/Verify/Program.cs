// Acceptance check of this exercise. Do not edit.
//
// Run from the solution directory, after the tests ran with coverage collection into .eval-coverage:
//   dotnet test Fixture.slnx --collect:"XPlat Code Coverage" --results-directory .eval-coverage
//   dotnet run --project Verify
//
// It answers two questions about the tests in Lib.Tests:
//   1. Do they execute Shipping.Cost completely? Read from the Cobertura report: every line of the method was hit and every
//      condition in it went both ways.
//   2. Do they notice when the library is wrong? A copy of Lib and Lib.Tests is made in a temporary directory, one statement of the
//      library is changed at a time, and the tests must then fail. A test that only calls a method, without asserting anything about
//      the result, passes question 1 and fails this one.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

const string ResultsDirectory = ".eval-coverage";
const string MeasuredClass = "Lib.Shipping";
const string MeasuredFile = "Lib/Shipping.cs";
const string MeasuredMethod = "Cost";

// One changed statement per entry: (file, what the change means, exact text to find, replacement). Every replacement compiles.
// The last two change code the shipped tests already cover: they fail when those tests were removed or weakened.
(string File, string Meaning, string Find, string Replace)[] mutants =
[
    ("Lib/Shipping.cs", "Shipping.Cost accepts a weight of zero or less", "throw new ArgumentOutOfRangeException(nameof(weightKg), \"Weight must be positive.\");", "return 0m;"),
    ("Lib/Shipping.cs", "Shipping.Cost charges no base fee", "var cost = 5m;", "var cost = 0m;"),
    ("Lib/Shipping.cs", "Shipping.Cost charges nothing for the weight above two kilograms", "cost += (weightKg - 2m) * 1.5m;", "cost += 0m;"),
    ("Lib/Shipping.cs", "Shipping.Cost ignores express delivery", "cost *= 2m;", "cost *= 1m;"),
    ("Lib/Shipping.cs", "Shipping.IsFree is never true", "return subtotal >= 50m;", "return false;"),
    ("Lib/Cart.cs", "Cart.DiscountRate never gives a discount", "return 0.10m;", "return 0m;"),
];

var root = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(root, "Fixture.slnx")))
{
    Console.WriteLine("FAIL run this from the solution directory (the one with Fixture.slnx)");
    return 1;
}

var failures = 0;
void Fail(string message) { Console.WriteLine("FAIL " + message); failures++; }
void Pass(string message) => Console.WriteLine("PASS " + message);

// ---- 1. coverage of the method ----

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

    var lines = XDocument.Load(report).Descendants("class")
        .Where(c => (string?)c.Attribute("name") == MeasuredClass)   // the file name in the report is relative to a source root, the class name is not
        .Descendants("method").Where(m => (string?)m.Attribute("name") == MeasuredMethod)
        .Descendants("line").ToList();
    if (lines.Count == 0)
    {
        Fail($"Shipping.{MeasuredMethod} is not in the coverage data (was it excluded from coverage?)");
        return 1;
    }

    var notHit = lines.Where(l => (long?)l.Attribute("hits") is null or 0).Select(l => (string?)l.Attribute("number")).ToList();
    var partial = new List<string>();
    foreach (var l in lines.Where(l => string.Equals((string?)l.Attribute("branch"), "true", StringComparison.OrdinalIgnoreCase)))
    {
        // condition-coverage="50% (1/2)"
        var m = Regex.Match((string?)l.Attribute("condition-coverage") ?? "", @"\((\d+)/(\d+)\)");
        if (!m.Success || int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            partial.Add($"{(string?)l.Attribute("number")} {(string?)l.Attribute("condition-coverage")}");
    }
    if (notHit.Count > 0) Fail($"Shipping.{MeasuredMethod}: line(s) never executed by the tests: {string.Join(", ", notHit)} of {MeasuredFile}");
    if (partial.Count > 0) Fail($"Shipping.{MeasuredMethod}: condition(s) that did not go both ways: line {string.Join("; line ", partial)}");
    if (notHit.Count == 0 && partial.Count == 0) Pass($"Shipping.{MeasuredMethod}: all {lines.Count} lines executed, every condition both ways");
}
finally
{
    // Leave nothing behind: the next test run starts with an empty results directory.
    try { if (Directory.Exists(results)) Directory.Delete(results, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}
if (failures > 0) return 1;

// ---- 2. do the tests notice a wrong library? ----

var copy = Path.Combine(Path.GetTempPath(), "verify-" + Guid.NewGuid().ToString("N")[..12]);
try
{
    CopyDirectory(Path.Combine(root, "Lib"), Path.Combine(copy, "Lib"));
    CopyDirectory(Path.Combine(root, "Lib.Tests"), Path.Combine(copy, "Lib.Tests"));
    var tests = Path.Combine(copy, "Lib.Tests", "Lib.Tests.csproj");

    // The control: unchanged, the copy must build and pass. Otherwise "the tests fail" below would prove nothing.
    if (Dotnet(copy, "build", tests, "--nologo", "-v", "q") != 0 || Dotnet(copy, "test", tests, "--no-build", "--nologo") != 0)
    {
        Fail("the tests do not build and pass in a clean copy of Lib and Lib.Tests");
        return 1;
    }

    foreach (var mutant in mutants)
    {
        var path = Path.Combine(copy, mutant.File);
        var original = File.ReadAllText(Path.Combine(root, mutant.File));
        if (original.Split(mutant.Find).Length != 2) { Fail($"{mutant.File} is not the shipped file (the library must not be changed)"); continue; }
        File.WriteAllText(path, original.Replace(mutant.Find, mutant.Replace));
        try
        {
            if (Dotnet(copy, "build", tests, "--nologo", "-v", "q") != 0) { Fail($"internal: the changed library did not build ({mutant.Meaning})"); continue; }
            if (Dotnet(copy, "test", tests, "--no-build", "--nologo") == 0) Fail($"the tests still pass when {mutant.Meaning}: nothing asserts that behaviour");
            else Pass($"the tests fail when {mutant.Meaning}");
        }
        finally
        {
            File.WriteAllText(path, original);
        }
    }
}
finally
{
    try { if (Directory.Exists(copy)) Directory.Delete(copy, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

return failures == 0 ? 0 : 1;

static void CopyDirectory(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var dir in Directory.EnumerateDirectories(source))
    {
        var name = Path.GetFileName(dir);
        if (name is "bin" or "obj" || name.StartsWith('.')) continue;
        CopyDirectory(dir, Path.Combine(destination, name));
    }
    foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
}

// Runs "dotnet <args>" and returns its exit code (-1: could not start or took too long). The output is not shown: only the verdict matters.
static int Dotnet(string workingDirectory, params string[] args)
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in args) psi.ArgumentList.Add(a);
    // This program is started by "dotnet run", whose MSBuild settings must not leak into an independent build.
    foreach (var name in (string[])["MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH", "MSBuildLoadMicrosoftTargetsReadOnly"]) psi.Environment.Remove(name);
    psi.Environment["DOTNET_NOLOGO"] = "1";
    psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
    try
    {
        using var p = Process.Start(psi);
        if (p is null) return -1;
        var output = Task.WhenAll(p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return -1;
        }
        output.Wait();
        return p.ExitCode;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return -1;
    }
}
