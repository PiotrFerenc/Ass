namespace Ass.Agent.Tools;

/// <summary>Delegate group: the tool that hands one task to a short-lived sub-agent. Part of <see cref="ToolNames"/>.</summary>
public static partial class ToolNames
{
    public const string Delegate = "delegate";

    public static IReadOnlyList<string> DelegateAll => [Delegate];
}
