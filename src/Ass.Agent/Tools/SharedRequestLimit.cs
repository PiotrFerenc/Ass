using System.ClientModel;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>
/// The model requests of sub-agents that run side by side. Nothing is limited until the endpoint refuses a request because of the others in
/// flight (429, or 402 from endpoints that reserve credit for running requests). From then on fewer are sent at a time, and the refused one
/// is sent again when another has finished. A request that was refused although it was alone fails: waiting would not help it, and the HTTP
/// client has already retried what is transient.
/// </summary>
internal sealed class SharedRequestLimit
{
    private sealed class Ticket { public bool HadCompany; }

    private readonly object _lock = new();
    private readonly HashSet<Ticket> _active = [];
    private int _limit = int.MaxValue;
    private TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The client all sub-agents of one call share.</summary>
    public IChatClient Wrap(IChatClient inner) => new Client(inner, this);

    internal static bool IsRefusal(Exception ex) => ex is ClientResultException { Status: 402 or 429 };

    private async Task<Ticket> EnterAsync(CancellationToken ct)
    {
        while (true)
        {
            Task left;
            lock (_lock)
            {
                if (_active.Count < _limit)
                {
                    var ticket = new Ticket { HadCompany = _active.Count > 0 };
                    foreach (var other in _active) other.HadCompany = true;
                    _active.Add(ticket);
                    return ticket;
                }
                left = _left.Task;
            }
            await left.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void Leave(Ticket ticket)
    {
        lock (_lock)
        {
            _active.Remove(ticket);
            _left.TrySetResult();
            _left = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>False when the request had the endpoint to itself. Ends: every refusal lowers the limit, and at 1 all requests are alone.</summary>
    private bool TryAgain(Ticket ticket)
    {
        lock (_lock)
        {
            if (!ticket.HadCompany) return false;
            _limit = Math.Max(1, Math.Min(_limit, _active.Count) - 1);
            return true;
        }
    }

    private sealed class Client(IChatClient inner, SharedRequestLimit limit) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
            while (true)
            {
                var ticket = await limit.EnterAsync(cancellationToken).ConfigureAwait(false);
                try { return await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (IsRefusal(ex) && limit.TryAgain(ticket)) { }
                finally { limit.Leave(ticket); }
            }
        }

        protected override void Dispose(bool disposing) { /* the inner client belongs to the main agent */ }
    }
}
