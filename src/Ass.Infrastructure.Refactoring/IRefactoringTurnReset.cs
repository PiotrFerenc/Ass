namespace Ass.Infrastructure.Refactoring;

/// <summary>Turn-boundary hook: clears pending refactoring previews so stale previews cannot be applied in a later turn.</summary>
public interface IRefactoringTurnReset
{
    void Reset();
}
