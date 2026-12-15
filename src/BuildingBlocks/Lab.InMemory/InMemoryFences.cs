using System.Collections.Concurrent;
using Lab.Projections;

namespace Lab.InMemory;

/// <summary>The highest fencing token each checkpoint has seen. A write under an older token is refused; a write without one is let through.</summary>
public sealed class InMemoryFences
{
    private readonly ConcurrentDictionary<string, long> _fences = new();

    public long Of(string checkpoint) => _fences.GetValueOrDefault(checkpoint);

    public void Claim(string checkpoint)
    {
        if (ProjectionFence.Current is not { } token)
        {
            return;
        }

        var stored = _fences.AddOrUpdate(checkpoint, token, (_, current) => Math.Max(current, token));
        if (stored > token)
        {
            throw new FencedWriteRejectedException(checkpoint, token);
        }
    }
}
