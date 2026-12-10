namespace Lab.CardNetwork;

public sealed class CardNetworkSimulator(int seed = 7)
{
    private readonly Random _random = new(seed);
    private int _sequence;

    public string NextRef() => $"net-{++_sequence:D6}";

    public NetworkAuthorization Authorize(string cardToken, long amountMinor, string currency, string merchant) =>
        new(NextRef(), cardToken, amountMinor, currency, merchant);

    public static NetworkClearing Clear(NetworkAuthorization authorization, long? amountMinor = null, string? clearingId = null) =>
        new(clearingId ?? $"clr-{authorization.NetworkRef}", authorization.NetworkRef, amountMinor ?? authorization.AmountMinor, authorization.Currency);

    public static NetworkSettlementBatch Settle(string batchId, IEnumerable<NetworkClearing> clearings, long? declaredTotal = null)
    {
        var lines = clearings.Select(c => new SettlementLine(c.NetworkRef, c.AmountMinor)).ToList();
        return new NetworkSettlementBatch(batchId, lines, declaredTotal ?? lines.Sum(l => l.AmountMinor));
    }

    public IReadOnlyList<T> Shuffle<T>(IEnumerable<T> messages)
    {
        var list = messages.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        return list;
    }

    public IReadOnlyList<T> WithDuplicates<T>(IEnumerable<T> messages, double rate)
    {
        var result = new List<T>();
        foreach (var message in messages)
        {
            result.Add(message);
            if (_random.NextDouble() < rate)
            {
                result.Add(message);
            }
        }

        return result;
    }
}
