using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Lab.Identity;

/// <summary>Counts failed logins for e-mails that have no account, so a locked unknown address answers exactly like a locked real one.</summary>
public sealed class UnknownLoginTracker(TimeProvider time, int maxFailures, TimeSpan lockFor, int capacity = 50_000)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public bool IsLocked(string email) =>
        _entries.TryGetValue(KeyOf(email), out var entry) && entry.LockedUntil is { } until && until > time.GetUtcNow();

    public void RecordFailure(string email)
    {
        var now = time.GetUtcNow();
        if (_entries.Count >= capacity)
        {
            Purge(now);
        }

        var key = KeyOf(email);
        if (_entries.Count >= capacity && !_entries.ContainsKey(key))
        {
            return;
        }

        _entries.AddOrUpdate(
            key,
            _ => Next(new Entry(0, null), now),
            (_, current) => current.LockedUntil is { } until && until <= now ? Next(new Entry(0, null), now) : Next(current, now));
    }

    public int Purge(DateTimeOffset now)
    {
        var removed = 0;
        foreach (var (key, entry) in _entries)
        {
            if (entry.LockedUntil is { } until && until <= now && _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)))
            {
                removed++;
            }
        }

        return removed;
    }

    private Entry Next(Entry current, DateTimeOffset now)
    {
        var failures = current.Failures + 1;
        return failures >= maxFailures ? new Entry(0, now + lockFor) : new Entry(failures, current.LockedUntil);
    }

    private static string KeyOf(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Length > 512 ? email[..512] : email)));

    private sealed record Entry(int Failures, DateTimeOffset? LockedUntil);
}
