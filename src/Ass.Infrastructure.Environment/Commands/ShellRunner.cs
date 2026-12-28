using System.Diagnostics;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>SEC-3. Runs a command in a shell confined to the workspace with timeout, output cap and process-tree kill.</summary>
internal sealed class ShellRunner : IShellRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StreamDrainGrace = TimeSpan.FromSeconds(2);
    /// <summary>Where long outputs are saved: kept out of git like the rest of .ass/state.</summary>
    internal const string OutputDirectory = ".ass/state/output";
    internal const int KeepOutputFiles = 20;

    private readonly IWorkspaceRoot _root;

    public ShellRunner(IWorkspaceRoot root) => _root = root;

    internal static bool IsSecretVariable(string name) => ShellProcess.IsSecretVariable(name);

    public async Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Command)) return Result<ShellResult>.Fail("shell.invalid", "Command is empty.");

        var cwd = _root.RootPath;
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            var r = _root.Resolve(request.WorkingDirectory);
            if (r.IsFailure) return Result<ShellResult>.Fail(r.Error!);
            if (!Directory.Exists(r.Value)) return Result<ShellResult>.Fail("shell.invalid_cwd", $"Working directory '{request.WorkingDirectory}' does not exist.");
            cwd = r.Value;
        }

        var timeout = request.Timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        var cap = Math.Max(1024, request.MaxOutputBytes);
        using var output = new OutputCapture(cap, request.SaveOutputOver, request.SaveOutputOver is null ? null : CreateOutputFile);
        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = ShellProcess.StartInfo(request.Command, cwd) };
        try { process.Start(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Result<ShellResult>.Fail("shell.start_failed", ex.Message);
        }

        try { process.StandardInput.Close(); } catch (IOException) { }
        var pumps = new[] { ShellProcess.PumpAsync(process.StandardOutput, c => output.Append(c.Span)), ShellProcess.PumpAsync(process.StandardError, c => output.Append(c.Span)) };

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var timedOut = false;
        var canceled = false;
        try { await process.WaitForExitAsync(linked.Token); }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) canceled = true; else timedOut = true;
        }

        // Always make sure nothing from the process group survives (also background children of a finished command).
        ShellProcess.KillTree(process);
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(StreamDrainGrace); } catch (TimeoutException) { }
        try { await Task.WhenAll(pumps).WaitAsync(StreamDrainGrace); } catch (TimeoutException) { }

        if (canceled) throw new OperationCanceledException(ct);
        sw.Stop();
        var exit = process.HasExited ? process.ExitCode : -1;
        output.Dispose();   // the file is complete before anybody reads it
        return new ShellResult(timedOut ? -1 : exit, output.ToString(), timedOut, output.Truncated, sw.Elapsed)
        {
            OutputFile = output.FilePath is { } file ? OutputDirectory + "/" + Path.GetFileName(file) : null,
        };
    }

    /// <summary>A new file in <see cref="OutputDirectory"/>, or null when there can be none; the oldest files make room.</summary>
    private string? CreateOutputFile()
    {
        try
        {
            var directory = _root.Resolve(OutputDirectory);   // a linked .ass must not lead out of the workspace
            if (directory.IsFailure) return null;
            Directory.CreateDirectory(directory.Value);
            foreach (var old in Directory.GetFiles(directory.Value, "*.log").OrderDescending(StringComparer.Ordinal).Skip(KeepOutputFiles - 1))
                File.Delete(old);
            return Path.Combine(directory.Value, $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}.log");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
