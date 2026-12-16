namespace Ass.Application.Common;

/// <summary>State of the current agent turn. The agent calls <see cref="BeginTurn"/> at the start of each turn.</summary>
public interface ITurnContext
{
    string TurnId { get; }
    bool CheckpointTaken { get; }
    void MarkCheckpointTaken();
    /// <summary>Starts a new turn: new id, checkpoint flag reset.</summary>
    void BeginTurn();
}
