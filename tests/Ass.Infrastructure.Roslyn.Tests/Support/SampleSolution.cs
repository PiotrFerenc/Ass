using System.Diagnostics;

namespace Ass.Infrastructure.Roslyn.Tests.Support;

/// <summary>Generates a tiny real solution (lib + app) in a temp dir and restores it.</summary>
internal sealed class SampleSolution : IDisposable
{
    public string Root { get; }
    public string Lib => Path.Combine(Root, "Lib");
    public string App => Path.Combine(Root, "App");

    public SampleSolution(bool restore = true)
    {
        Root = Path.Combine(Path.GetTempPath(), "ass-roslyn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Lib);
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(Root, "Sample.slnx"),
            "<Solution>\n  <Project Path=\"Lib/Lib.csproj\" />\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
        File.WriteAllText(Path.Combine(Lib, "Lib.csproj"), Csproj(""));
        File.WriteAllText(Path.Combine(App, "App.csproj"), Csproj("<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>"));
        File.WriteAllText(Path.Combine(Lib, "Shapes.cs"), """
            namespace Lib;

            public interface IShape
            {
                double Area();
            }

            public abstract class ShapeBase : IShape
            {
                public string Name { get; set; } = "";
                public abstract double Area();
            }

            public class Circle : ShapeBase
            {
                private readonly double _r;
                public Circle(double r) { _r = r; }
                public override double Area() => 3.14 * _r * _r;
            }
            """);
        File.WriteAllText(Path.Combine(App, "Program.cs"), """
            using Lib;

            namespace App;

            public static class Program
            {
                public static double Run()
                {
                    IShape s = new Circle(2);
                    return s.Area();
                }
            }
            """);
        if (restore) { Restore(); }
    }

    private static string Csproj(string extra) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
          {extra}
        </Project>
        """;

    public void Restore()
    {
        // No node reuse: a reusable MSBuild node outlives "dotnet restore" and keeps its stdout/stderr pipes open, so
        // reading them to the end would block for as long as that node lives (minutes), i.e. hang the test run.
        var psi = new ProcessStartInfo("dotnet", "restore Sample.slnx -nodeReuse:false") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        using var p = Process.Start(psi)!;
        // Read both streams concurrently (a full stderr pipe would block the child) and never wait forever (no network = restore hangs).
        // Line by line: what was printed is kept even when something else holds the pipes open after the process has ended.
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        async Task Drain(StreamReader reader) { while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) { lines.Enqueue(line); } }
        var stdout = Drain(p.StandardOutput);
        var stderr = Drain(p.StandardError);
        if (!p.WaitForExit(TimeSpan.FromMinutes(3)))
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new TimeoutException("dotnet restore did not finish within 3 minutes.");
        }
        // The process is gone; if something else still holds the pipes, do not wait for it.
        var drained = Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(10));
        if (p.ExitCode != 0)
        {
            var sdk = string.Join(", ", Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).Order());
            throw new InvalidOperationException($"restore failed (exit {p.ExitCode}, output complete: {drained}, MSBuild variables: {sdk}): {string.Join('\n', lines)}");
        }
    }

    public string Path_(string rel) => Path.Combine(Root, rel);

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { }
    }
}
