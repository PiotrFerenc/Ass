using Shop.Application;
using Shop.Domain;

namespace Shop.Infrastructure.Notifications;

/// <summary>Keeps the messages in memory instead of sending them.</summary>
public sealed class RecordingNotifier : INotifier
{
    private readonly List<string> _messages = [];

    public IReadOnlyList<string> Messages => _messages;

    public void OrderPlaced(Order order) => _messages.Add(MessageFormatter.OrderConfirmation(order));
}
