namespace Ass.Agent.Tools;

/// <summary>Delegate group: the tools that hand one task, or several side by side, to short-lived read-only sub-agents. Part of <see cref="ToolNames"/>.</summary>
public static partial class ToolNames
{
    public const string Delegate = "delegate", DelegateTasks = "delegate_tasks";
    public const string DelegateEdits = "delegate_edits", ApplyDelegatedEdits = "apply_delegated_edits";

    public static IReadOnlyList<string> DelegateAll => [Delegate, DelegateTasks, DelegateEdits, ApplyDelegatedEdits];

    /// <summary>Starting edit agents runs code nobody has seen (builds and tests of their changes); applying changes the workspace.</summary>
    public static IReadOnlyList<string> DelegateApproval => [DelegateEdits, ApplyDelegatedEdits];
}
