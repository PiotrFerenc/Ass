namespace Ass.Infrastructure.Git;

/// <summary>Configuration of the git infrastructure. WorkingDirectory is the repository root.</summary>
public sealed class GitOptions
{
    public const int DefaultCheckpointRetention = 200;

    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>
    /// How long one git process may run before it is killed (a hung git would otherwise hold the git gate and block every checkpoint).
    /// Generous on purpose: a first "git add" of a large tree or a slow commit hook is legitimate. Zero, negative or infinite disables the limit.
    /// </summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Most characters of standard output kept from one git process; a process that writes more is stopped and the call fails.</summary>
    public int MaxOutputChars { get; set; } = 64 * 1024 * 1024;

    /// <summary>How many of the newest checkpoints are kept; older refs are deleted when a new checkpoint is created. Zero or negative keeps all.</summary>
    public int CheckpointRetention { get; set; } = DefaultCheckpointRetention;
}
