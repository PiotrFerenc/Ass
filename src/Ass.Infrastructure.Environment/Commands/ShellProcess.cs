using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Ass.Infrastructure.Environment;

/// <summary>How a shell command becomes a process: which shell, in its own process group, without the secrets of our environment.</summary>
internal static class ShellProcess
{
    private const string SetsidPath = "/usr/bin/setsid";
    private static readonly string[] SecretSuffixes = ["_API_KEY", "_APIKEY", "_TOKEN", "_SECRET", "_PASSWORD", "_PASSWD", "_SECRET_ACCESS_KEY", "_ACCESS_KEY", "_PRIVATE_KEY", "_CONNECTION_STRING"];

    /// <summary>True when commands get a process group of their own, so that background children can be ended with them.</summary>
    private static readonly bool OwnGroup = OperatingSystem.IsLinux() && File.Exists(SetsidPath);

    public static bool IsSecretVariable(string name)
    {
        var n = name.ToUpperInvariant();
        return n.StartsWith("ASS_") || n == "ASS" || SecretSuffixes.Any(n.EndsWith);
    }

    public static ProcessStartInfo StartInfo(string command, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workingDirectory,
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
            psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/s"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(command);
        }
        else
        {
            var bash = File.Exists("/bin/bash") ? "/bin/bash" : File.Exists("/usr/bin/bash") ? "/usr/bin/bash" : "/bin/sh";
            if (OwnGroup) { psi.FileName = SetsidPath; psi.ArgumentList.Add(bash); }
            else psi.FileName = bash;
            // Both streams go to one pipe: read from two, a late error could end up in front of output written before it.
            // The command is an argument of its own, so nothing in it can change what the wrapper does.
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("exec \"$0\" -c \"$1\" 2>&1");
            psi.ArgumentList.Add(bash); psi.ArgumentList.Add(command);
        }
        psi.Environment.Clear();
        foreach (System.Collections.DictionaryEntry e in System.Environment.GetEnvironmentVariables())
        {
            var key = (string)e.Key;
            if (!IsSecretVariable(key)) psi.Environment[key] = (string?)e.Value;
        }
        return psi;
    }

    /// <summary>Asks the process group to end (SIGTERM). Does nothing where there is no group.</summary>
    public static void Terminate(Process process) => Signal(process, 15);

    /// <summary>Ends the process and everything it started.</summary>
    public static void KillTree(Process process)
    {
        Signal(process, 9);
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static void Signal(Process process, int signal)
    {
        if (!OwnGroup) return;
        try { _ = kill(-process.Id, signal); } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public static async Task PumpAsync(StreamReader reader, Action<ReadOnlyMemory<char>> append)
    {
        var chars = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(chars).ConfigureAwait(false)) > 0) append(chars.AsMemory(0, n));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
