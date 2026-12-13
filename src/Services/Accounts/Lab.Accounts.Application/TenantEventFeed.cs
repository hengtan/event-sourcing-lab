using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Projections;
using Lab.SharedKernel;

namespace Lab.Accounts.Application;

/// <summary>One integration event in a tenant's feed. <see cref="Payload"/> is the exact envelope the broker carries.</summary>
public sealed record FeedEntry(string Id, string TenantId, long Position, string Payload)
{
    public static string IdFor(string tenantId, long position) =>
        $"{tenantId}:{position.ToString("D19", CultureInfo.InvariantCulture)}";
}

/// <summary>Which tenant an account belongs to. Only AccountOpened carries the tenant, so the feed keeps this map itself.</summary>
public sealed record FeedAccount(string Id, string TenantId);

public interface ITenantEventFeedStore
{
    Task<string?> TenantOfAsync(string accountId, CancellationToken ct);

    /// <summary>Atomic: the account mapping, the feed entry and the checkpoint commit together, or none does. Applying the same position twice changes nothing.</summary>
    Task AppendAsync(string projection, long position, FeedAccount? opened, FeedEntry? entry, CancellationToken ct);

    /// <summary>The tenant's entries after the position, ascending, at most <paramref name="take"/> of them.</summary>
    Task<IReadOnlyList<FeedEntry>> ReadAsync(string tenantId, long? afterPosition, int take, CancellationToken ct);

    Task<long?> GetCheckpointAsync(string projection, CancellationToken ct);

    Task ResetAsync(string projection, CancellationToken ct);
}

public sealed class InMemoryTenantEventFeedStore : ITenantEventFeedStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _accounts = [];
    private readonly Dictionary<string, SortedDictionary<long, FeedEntry>> _feeds = [];
    private readonly Dictionary<string, long> _checkpoints = [];

    public Task<string?> TenantOfAsync(string accountId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_accounts.GetValueOrDefault(accountId));
        }
    }

    public Task AppendAsync(string projection, long position, FeedAccount? opened, FeedEntry? entry, CancellationToken ct)
    {
        lock (_gate)
        {
            if (opened is not null)
            {
                _accounts[opened.Id] = opened.TenantId;
            }

            if (entry is not null)
            {
                if (!_feeds.TryGetValue(entry.TenantId, out var feed))
                {
                    _feeds[entry.TenantId] = feed = [];
                }

                feed[entry.Position] = entry;
            }

            _checkpoints[projection] = position;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FeedEntry>> ReadAsync(string tenantId, long? afterPosition, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<FeedEntry> page = _feeds.TryGetValue(tenantId, out var feed)
                ? [.. feed.Values.Where(e => afterPosition is null || e.Position > afterPosition.Value).Take(take)]
                : [];
            return Task.FromResult(page);
        }
    }

    public Task<long?> GetCheckpointAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<long?>(_checkpoints.TryGetValue(projection, out var p) ? p : null);
        }
    }

    public Task ResetAsync(string projection, CancellationToken ct)
    {
        lock (_gate)
        {
            _accounts.Clear();
            _feeds.Clear();
            _checkpoints.Remove(projection);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Copies every integration event into the feed of the tenant that owns the account, keyed by the category position.
/// The position never changes for an event, so a replay or a rebuild writes the same entries again instead of new ones.
/// </summary>
public sealed class TenantEventFeedProjection(ITenantEventFeedStore store) : IProjection
{
    public const string ProjectionName = "accounts-tenant-feed";

    public string Name => ProjectionName;

    public Task<long?> GetCheckpointAsync(CancellationToken ct) => store.GetCheckpointAsync(Name, ct);

    public async Task ApplyAsync(SubscribedEvent e, CancellationToken ct)
    {
        var accountId = AccountKeys.IdOf(e.Stream);
        var opened = e.Data is AccountOpened o ? new FeedAccount(accountId, TenantEventFeed.Normalize(o.TenantId)) : null;
        var tenant = opened?.TenantId ?? await store.TenantOfAsync(accountId, ct)
            ?? throw new InvalidOperationException($"Event {e.Data.GetType().Name} arrived before AccountOpened on {e.Stream}.");

        var entry = AccountIntegrationMapper.Map(e) is { } message
            ? new FeedEntry(FeedEntry.IdFor(tenant, e.Position), tenant, e.Position, message.Payload)
            : null;
        await store.AppendAsync(Name, e.Position, opened, entry, ct);
    }

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(Name, ct);
}

/// <summary>
/// The cursor is opaque to the caller: a version, a short hash of the tenant and the last position it saw, in base64url.
/// The hash lets the feed refuse a cursor minted for another tenant without writing the tenant id into it.
/// </summary>
public static class FeedCursor
{
    private const string Version = "f1";

    public static string Encode(string tenantId, long position) =>
        Base64UrlEncode($"{Version}.{TenantTag(tenantId)}.{position.ToString(CultureInfo.InvariantCulture)}");

    public static Result<long> Decode(string cursor, string tenantId)
    {
        var parts = TryDecode(cursor)?.Split('.');
        if (parts is not [Version, var tag, var raw]
            || !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var position))
        {
            return TenantEventFeed.InvalidCursor;
        }

        return string.Equals(tag, TenantTag(tenantId), StringComparison.Ordinal) ? position : TenantEventFeed.InvalidCursor;
    }

    private static string TenantTag(string tenantId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(TenantEventFeed.Normalize(tenantId))))[..16];

    private static string Base64UrlEncode(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? TryDecode(string cursor)
    {
        if (cursor.Length is 0 or > 128 || cursor.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            return null;
        }

        var padded = cursor.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - (padded.Length % 4)) % 4);
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed record FeedItem(string Cursor, string Payload);

public sealed record FeedPage(IReadOnlyList<FeedItem> Items, string? Next, bool HasMore);

/// <summary>Reads a tenant's feed one page at a time. Delivery is at least once: a caller that resumes from an older cursor sees those events again, with the same ids.</summary>
public sealed class TenantEventFeed(ITenantEventFeedStore store)
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    public static readonly Error InvalidCursor = Error.Validation("events.invalid_cursor", "The cursor is malformed or was not issued to this tenant.");

    public static readonly Error InvalidLimit = Error.Validation("events.invalid_limit", $"limit must be between 1 and {MaxLimit}.");

    public static string Normalize(string tenantId) => tenantId.ToLowerInvariant();

    public async Task<Result<FeedPage>> ReadAsync(string tenantId, string? after, int? limit, CancellationToken ct)
    {
        var tenant = Normalize(tenantId);
        var take = limit ?? DefaultLimit;
        if (take is < 1 or > MaxLimit)
        {
            return InvalidLimit;
        }

        long? position = null;
        if (after is not null)
        {
            var decoded = FeedCursor.Decode(after, tenant);
            if (decoded.IsFailure)
            {
                return decoded.Error;
            }

            position = decoded.Value;
        }

        var entries = await store.ReadAsync(tenant, position, take + 1, ct);
        var page = entries.Take(take).Select(e => new FeedItem(FeedCursor.Encode(tenant, e.Position), e.Payload)).ToList();
        var next = page.Count > 0 ? page[^1].Cursor : after;
        return new FeedPage(page, next, entries.Count > take);
    }
}
