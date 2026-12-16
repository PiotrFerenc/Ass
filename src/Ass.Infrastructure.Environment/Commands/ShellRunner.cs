using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment;

/// <summary>SEC-3. Runs a command in a shell confined to the workspace with timeout, output cap and process-tree kill.</summary>
internal sealed class ShellRunner : IShellRunner
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StreamDrainGrace = TimeSpan.FromSeconds(2);
    private static readonly string[] SecretSuffixes = ["_API_KEY", "_APIKEY", "_TOKEN", "_SECRET", "_PASSWORD", "_PASSWD", "_SECRET_ACCESS_KEY", "_ACCESS_KEY", "_PRIVATE_KEY", "_CONNECTION_STRING"];
    private const string SetsidPath = "/usr/bin/setsid";

    private readonly IWorkspaceRoot _root;

    public ShellRunner(IWorkspaceRoot root) => _root = root;

    internal static bool IsSecretVariable(string name)
    {
        var n = name.ToUpperInvariant();
        return n.StartsWith("ASS_") || n == "ASS" || SecretSuffixes.Any(n.EndsWith);
    }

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
        var useSetsid = OperatingSystem.IsLinux() && File.Exists(SetsidPath);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/s"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(request.Command);
        }
        else
        {
            var bash = File.Exists("/bin/bash") ? "/bin/bash" : File.Exists("/usr/bin/bash") ? "/usr/bin/bash" : "/bin/sh";
            if (useSetsid) { psi.FileName = SetsidPath; psi.ArgumentList.Add(bash); }
            else psi.FileName = bash;
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(request.Command);
        }
        psi.Environment.Clear();
        foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            if (!IsSecretVariable(key)) psi.Environment[key] = (string?)e.Value;
        }

        var buffer = new CappedBuffer(cap);
        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try { process.Start(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Result<ShellResult>.Fail("shell.start_failed", ex.Message);
        }

        try { process.StandardInput.Close(); } catch (IOException) { }
        var pumps = new[] { Pump(process.StandardOutput, buffer), Pump(process.StandardError, buffer) };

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
        KillTree(process, useSetsid);
        try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(StreamDrainGrace); } catch (TimeoutException) { }
        try { await Task.WhenAll(pumps).WaitAsync(StreamDrainGrace); } catch (TimeoutException) { }

        if (canceled) throw new OperationCanceledException(ct);
        sw.Stop();
        var exit = process.HasExited ? process.ExitCode : -1;
        return new ShellResult(timedOut ? -1 : exit, buffer.ToString(), timedOut, buffer.Truncated, sw.Elapsed);
    }

    private static async Task Pump(StreamReader reader, CappedBuffer buffer)
    {
        var chars = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(chars)) > 0) buffer.Append(chars.AsSpan(0, n));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static void KillTree(Process process, bool processGroup)
    {
        if (processGroup)
        {
            try { Native.kill(-process.Id, 9); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static class Native
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int kill(int pid, int sig);
    }

    /// <summary>Thread-safe UTF-8 byte-capped buffer. Keeps the head, drops the rest and records truncation.</summary>
    private sealed class CappedBuffer(int maxBytes)
    {
        private readonly StringBuilder _sb = new();
        private readonly object _gate = new();
        private int _bytes;
        public bool Truncated { get; private set; }

        public void Append(ReadOnlySpan<char> chars)
        {
            lock (_gate)
            {
                if (Truncated) return;
                var remaining = maxBytes - _bytes;
                var size = Encoding.UTF8.GetByteCount(chars);
                if (size <= remaining) { _sb.Append(chars); _bytes += size; return; }
                var i = 0;
                foreach (var rune in chars.EnumerateRunes())
                {
                    var rs = rune.Utf8SequenceLength;
                    if (rs > remaining) break;
                    remaining -= rs; _bytes += rs; i += rune.Utf16SequenceLength;
                }
                _sb.Append(chars[..i]);
                Truncated = true;
            }
        }

        public override string ToString() { lock (_gate) return _sb.ToString(); }
    }
}
