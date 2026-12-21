namespace Shop.Application;

public sealed record Receipt(string OrderId, decimal Total, int LoyaltyPoints);
