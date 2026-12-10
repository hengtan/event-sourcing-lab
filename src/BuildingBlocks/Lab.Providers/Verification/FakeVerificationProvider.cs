using Lab.Banking;

namespace Lab.Providers.Verification;

/// <summary>
/// A verification provider that decides by the last digits of the document, so a test chooses the outcome by choosing the document:
/// 000 is rejected, 111 needs more information, 222 stays pending until <see cref="Decide"/>, 333 needs the beneficial owners (business only), anything else is approved.
/// It also fails on demand, the way a real provider has bad minutes.
/// </summary>
public sealed class FakeVerificationProvider(TimeProvider time) : IVerificationProvider
{
    private readonly object _gate = new();
    private readonly Dictionary<string, VerificationCase> _cases = new(StringComparer.Ordinal);
    private readonly List<VerificationEvent> _events = [];
    private int _failNext;
    private int _sequence;

    public IReadOnlyList<VerificationEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    public int CasesCreated
    {
        get
        {
            lock (_gate)
            {
                return _cases.Count;
            }
        }
    }

    /// <summary>The next <paramref name="count"/> calls throw <see cref="ProviderUnavailableException"/>.</summary>
    public void FailNext(int count)
    {
        lock (_gate)
        {
            _failNext = count;
        }
    }

    public Task<VerificationCase> StartAsync(VerificationRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            MaybeFail();
            if (_cases.TryGetValue(request.Reference, out var existing))
            {
                return Task.FromResult(existing);
            }

            var (status, reason) = Rule(request);
            var created = new VerificationCase($"case_{++_sequence:D4}", request.Reference, status, reason);
            _cases[request.Reference] = created;
            _events.Add(new VerificationEvent($"evt_{_sequence:D4}_{status}", request.Reference, status, reason, time.GetUtcNow()));
            return Task.FromResult(created);
        }
    }

    public Task<VerificationCase?> GetAsync(string reference, CancellationToken ct)
    {
        lock (_gate)
        {
            MaybeFail();
            return Task.FromResult(_cases.TryGetValue(reference, out var found) ? found : null);
        }
    }

    /// <summary>A reviewer finished a pending case. The provider emits the event it would have sent by webhook.</summary>
    public VerificationEvent Decide(string reference, VerificationStatus status, string? reason = null)
    {
        lock (_gate)
        {
            var current = _cases[reference];
            _cases[reference] = current with { Status = status, Reason = reason };
            var emitted = new VerificationEvent($"evt_{++_sequence:D4}_{status}", reference, status, reason, time.GetUtcNow());
            _events.Add(emitted);
            return emitted;
        }
    }

    private void MaybeFail()
    {
        if (_failNext > 0)
        {
            _failNext--;
            throw new ProviderUnavailableException("The verification provider is not answering.");
        }
    }

    private static (VerificationStatus Status, string? Reason) Rule(VerificationRequest request)
    {
        var tail = request.DocumentNumber.Length >= 3 ? request.DocumentNumber[^3..] : request.DocumentNumber;
        return tail switch
        {
            "000" => (VerificationStatus.Rejected, "document_mismatch"),
            "111" => (VerificationStatus.NeedsInfo, "proof_of_address"),
            "222" => (VerificationStatus.Pending, null),
            "333" when request.Subject == SubjectKind.Business => (VerificationStatus.NeedsInfo, "beneficial_owners"),
            _ => (VerificationStatus.Approved, null),
        };
    }
}
