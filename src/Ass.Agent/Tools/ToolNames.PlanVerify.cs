namespace Ass.Agent.Tools;

public static partial class ToolNames
{
    public const string PlanVerify = "plan_verify";

    // Property (not a field) so that the initialization order across partial files does not matter.
    public static IReadOnlyList<string> PlanVerifyAll => [PlanVerify];
    internal static IReadOnlyList<string> PlanVerifyApproval => [];
}
