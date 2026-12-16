namespace Ass.Infrastructure.Git;

/// <summary>Configuration of the git infrastructure. WorkingDirectory is the repository root.</summary>
public sealed class GitOptions
{
    public string WorkingDirectory { get; set; } = string.Empty;
}
