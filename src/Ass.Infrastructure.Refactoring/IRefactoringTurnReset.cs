namespace Ass.Infrastructure.Refactoring;

/// <summary>
/// Lifetime hooks of the pending refactoring previews. The name is historical: previews used to be dropped at every turn boundary,
/// which made "show a preview, the user says yes in the next turn" impossible. They now live until they are applied, evicted by the
/// size bound or expired (30 minutes), and the apply step refuses a preview whose files changed after it was made (FR-R5).
/// </summary>
public interface IRefactoringTurnReset
{
    /// <summary>Called at the start of a turn. Drops expired previews only; pending ones stay applicable.</summary>
    void Reset();

    /// <summary>Drops every pending preview, for a new or cleared session. The default does nothing so that existing implementations keep compiling.</summary>
    void Clear() { }
}
