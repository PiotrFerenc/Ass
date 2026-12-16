namespace Ass.Application.Common;

internal sealed class TurnContext : ITurnContext
{
    private readonly object _gate = new();
    private string _turnId = NewId();
    private bool _checkpointTaken;

    public string TurnId { get { lock (_gate) return _turnId; } }
    public bool CheckpointTaken { get { lock (_gate) return _checkpointTaken; } }
    public void MarkCheckpointTaken() { lock (_gate) _checkpointTaken = true; }
    public void BeginTurn() { lock (_gate) { _turnId = NewId(); _checkpointTaken = false; } }
    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}
