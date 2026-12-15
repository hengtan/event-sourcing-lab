using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lab.Tenancy;

/// <summary>
/// A consistent hash ring of shard names. Each shard owns <see cref="VirtualNodes"/> points on a 64-bit circle, and a key belongs to the
/// first point at or after its own hash, wrapping around. Adding a shard therefore takes keys only from the arcs its new points land on,
/// and removing one hands only its own keys to the next points. The hash is SHA-256, never <see cref="string.GetHashCode()"/>, so every
/// process and every restart places a key on the same shard.
/// </summary>
public sealed partial class ConsistentHashRing
{
    public const int DefaultVirtualNodes = 160;

    private readonly ulong[] _points;
    private readonly string[] _owners;

    public ConsistentHashRing(IEnumerable<string> shards, int virtualNodes = DefaultVirtualNodes)
    {
        ArgumentNullException.ThrowIfNull(shards);
        if (virtualNodes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(virtualNodes), virtualNodes, "A shard needs at least one point on the ring.");
        }

        var names = shards.ToList();
        if (names.Count == 0)
        {
            throw new ArgumentException("A ring needs at least one shard.", nameof(shards));
        }

        foreach (var name in names)
        {
            if (!ShardName().IsMatch(name))
            {
                throw new ArgumentException($"'{name}' is not a valid shard name: use lower case letters, digits and dashes.", nameof(shards));
            }
        }

        if (names.GroupBy(n => n, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new ArgumentException($"Shard '{twice.Key}' appears twice on the ring.", nameof(shards));
        }

        Shards = names.Order(StringComparer.Ordinal).ToList();
        VirtualNodes = virtualNodes;

        var points = new List<(ulong Point, string Owner)>(Shards.Count * virtualNodes);
        foreach (var shard in Shards)
        {
            for (var i = 0; i < virtualNodes; i++)
            {
                points.Add((Hash($"{shard}#{i}"), shard));
            }
        }

        points.Sort((a, b) => a.Point != b.Point ? a.Point.CompareTo(b.Point) : string.CompareOrdinal(a.Owner, b.Owner));
        _points = points.Select(p => p.Point).ToArray();
        _owners = points.Select(p => p.Owner).ToArray();
    }

    public IReadOnlyList<string> Shards { get; }

    public int VirtualNodes { get; }

    public string ShardFor(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var hash = Hash(key.ToLowerInvariant());
        var index = Array.BinarySearch(_points, hash);
        if (index < 0)
        {
            index = ~index;
        }

        return _owners[index == _points.Length ? 0 : index];
    }

    public ConsistentHashRing With(string shard) => new([.. Shards, shard], VirtualNodes);

    public ConsistentHashRing Without(string shard) =>
        Shards.Contains(shard, StringComparer.Ordinal)
            ? new ConsistentHashRing(Shards.Where(s => s != shard), VirtualNodes)
            : throw new ArgumentException($"Shard '{shard}' is not on the ring.", nameof(shard));

    /// <summary>The first eight bytes of SHA-256 over the UTF-8 text, read big endian.</summary>
    public static ulong Hash(string value) => BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex ShardName();
}
