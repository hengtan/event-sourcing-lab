using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lab.AgentTools;

public static class AuditOutcome
{
    public const string Ok = "ok";
    public const string Denied = "denied";
    public const string Error = "error";
}

public sealed record AuditRecord(string Agent, string? Tenant, string Method, string? Tool, string? Arguments, string Outcome, string? Detail);

public sealed record AuditEntry(
    long Seq, DateTimeOffset At, string Agent, string? Tenant, string Method, string? Tool, string? Arguments, string Outcome, string? Detail, string PrevHash, string Hash);

public interface IAuditLog
{
    Task AppendAsync(AuditRecord record, CancellationToken ct);

    Task<IReadOnlyList<AuditEntry>> ReadAsync(CancellationToken ct);

    Task<bool> VerifyAsync(CancellationToken ct);
}

public sealed class HashChainedAuditLog : IAuditLog
{
    public const string Genesis = "genesis";

    private readonly object _gate = new();
    private readonly List<AuditEntry> _entries = [];
    private readonly TimeProvider _time;
    private readonly string? _path;

    public HashChainedAuditLog(TimeProvider time, string? path = null)
    {
        _time = time;
        _path = path;
        if (path is not null && File.Exists(path))
        {
            foreach (var line in File.ReadLines(path).Where(l => l.Length > 0))
            {
                _entries.Add(JsonSerializer.Deserialize<AuditEntry>(line)!);
            }
        }
    }

    public Task AppendAsync(AuditRecord record, CancellationToken ct)
    {
        lock (_gate)
        {
            var previous = _entries.Count == 0 ? Genesis : _entries[^1].Hash;
            var seq = _entries.Count + 1L;
            var at = _time.GetUtcNow();
            var entry = new AuditEntry(seq, at, record.Agent, record.Tenant, record.Method, record.Tool, record.Arguments, record.Outcome, record.Detail, previous, string.Empty);
            entry = entry with { Hash = HashOf(entry) };
            if (_path is not null)
            {
                File.AppendAllText(_path, JsonSerializer.Serialize(entry) + "\n");
            }

            _entries.Add(entry);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> ReadAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AuditEntry>>([.. _entries]);
        }
    }

    public Task<bool> VerifyAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(Verify(_entries));
        }
    }

    public static bool Verify(IReadOnlyList<AuditEntry> entries)
    {
        var previous = Genesis;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Seq != i + 1 || entry.PrevHash != previous || entry.Hash != HashOf(entry))
            {
                return false;
            }

            previous = entry.Hash;
        }

        return true;
    }

    private static string HashOf(AuditEntry e)
    {
        var text = string.Join('\u001f', e.Seq, e.At.ToUnixTimeMilliseconds(), e.Agent, e.Tenant, e.Method, e.Tool, e.Arguments, e.Outcome, e.Detail, e.PrevHash);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
