namespace Ass.Agent.Tools;

/// <summary>Delegate group: the tools that hand one task, or several side by side, to short-lived read-only sub-agents. Part of <see cref="ToolNames"/>.</summary>
public static partial class ToolNames
{
    public const string Delegate = "delegate", DelegateTasks = "delegate_tasks";

    public static IReadOnlyList<string> DelegateAll => [Delegate, DelegateTasks];
}
