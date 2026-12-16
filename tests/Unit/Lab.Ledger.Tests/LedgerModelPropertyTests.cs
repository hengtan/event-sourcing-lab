using System.Diagnostics;
using System.Globalization;
using System.Text;
using CsCheck;
using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Tests.Model;
using Lab.SharedKernel;
using Xunit.Abstractions;

namespace Lab.Ledger.Tests;

/// <summary>A fact that is skipped, not passed, when the Postgres the model test runs against does not answer. LAB_MODEL_POSTGRES points it elsewhere.</summary>
public sealed class RequiresPostgresFactAttribute : FactAttribute
{
    public RequiresPostgresFactAttribute()
    {
        if (!LedgerWorld.PostgresAvailable)
        {
            Skip = $"Infrastructure not running: the Postgres at {LedgerWorld.PostgresVariable} (default localhost:5432) refused the connection (run `make up-infra`).";
        }
    }
}

/// <summary>
/// How long a property run lasts. The short profile runs on every push with a fixed number of sequences. The long one, which the nightly job
/// picks with LAB_MODEL_PROFILE=long, runs for LAB_MODEL_SECONDS on each book. Every sequence draws its own random seed either way; a failure
/// prints the seed of the smallest counterexample, and CsCheck_Seed replays it. CsCheck_Iter and CsCheck_Time override both profiles.
/// </summary>
public sealed record ModelProfile(string Name, long Iterations, int Seconds, int Threads)
{
    public const string ProfileVariable = "LAB_MODEL_PROFILE";
    public const string SecondsVariable = "LAB_MODEL_SECONDS";
    public const string ReportVariable = "LAB_MODEL_REPORT";

    public static ModelProfile For(BookKind book)
    {
        var threads = book == BookKind.Postgres ? Math.Min(Environment.ProcessorCount, 4) : -1;
        var overridden = Environment.GetEnvironmentVariable("CsCheck_Iter") is { Length: > 0 } || Environment.GetEnvironmentVariable("CsCheck_Time") is { Length: > 0 };
        if (overridden)
        {
            return new ModelProfile("override", -1, -1, threads);
        }

        if (string.Equals(Environment.GetEnvironmentVariable(ProfileVariable), "long", StringComparison.OrdinalIgnoreCase))
        {
            var seconds = int.TryParse(Environment.GetEnvironmentVariable(SecondsVariable), CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 600;
            return new ModelProfile("long", -1, seconds, threads);
        }

        return EveryPush(book);
    }

    /// <summary>The profile of every push: a fixed number of sequences, so the run takes about the same time each push.</summary>
    public static ModelProfile EveryPush(BookKind book) =>
        new("short", book == BookKind.Postgres ? 120 : 300, -1, book == BookKind.Postgres ? Math.Min(Environment.ProcessorCount, 4) : -1);
}

/// <summary>
/// The Ledger against a reference model, with CsCheck generating the sequences and shrinking any failure to the smallest one that still
/// fails. Each sequence mixes funding, card authorizations and their full cycle, fund holds with capture, release and expiry, payouts with
/// bank events, repeated Idempotency-Keys, restarts and races, across two tenants and two currencies. The same class runs on the book in
/// memory and on the book in Postgres (see docs/LEDGER.md).
/// </summary>
public sealed class LedgerModelPropertyTests(ITestOutputHelper output)
{
    [Fact]
    public Task The_ledger_in_memory_behaves_like_the_model() => RunAsync(BookKind.Memory);

    [RequiresPostgresFact]
    public Task The_ledger_on_postgres_behaves_like_the_model() => RunAsync(BookKind.Postgres);

    /// <summary>
    /// The property must catch the bug the card close reference fixed: capture and reverse filed under two references, so a race lets both
    /// release the authorization. A book that files them that way is put in front of the store, and the property has to fail and cut the
    /// failure down to the few steps it needs: money in, an authorization, more money on the same hold account (another authorization, a
    /// fund hold or a payout in flight) so the book can pay both closes, and capture racing reverse. It is usually three or four steps; five
    /// leaves room for the greedy minimizer stopping in a local minimum on every one of its candidates.
    /// </summary>
    [Fact]
    public async Task The_property_catches_and_shrinks_the_old_card_reference_bug()
    {
        var thrown = await Should.ThrowAsync<PropertyFailedException>(() =>
            PropertyCheck.SampleAsync(BookKind.Memory, ModelProfile.EveryPush(BookKind.Memory), new RunStats(), fault: book => new SeparateCardCloseReferences(book)));

        output.WriteLine(thrown.Message);
        thrown.Message.ShouldContain("CsCheck_Seed");
        thrown.Minimal.Count.ShouldBeLessThanOrEqualTo(5);
        thrown.Minimal.OfType<RaceOp>().ShouldContain(r => r.First is CaptureCardOp && r.Second is ReverseCardOp);
    }

    /// <summary>
    /// Sequences a greedy shrinker leaves longer than they need to be, each a real failure of the old card reference bug: a removed step shifts
    /// every later slot onto another card, a race or a repeat that only set things up cannot go, and two deposits that are only enough together
    /// cannot become one. The minimizer must bring each one down to the four steps the bug needs: money in, an authorization, more money on
    /// the same hold account, and capture racing reverse.
    /// </summary>
    [Theory]
    [MemberData(nameof(Stubborn))]
    public async Task The_minimizer_cuts_a_counterexample_down_to_the_steps_the_bug_needs(string name, LedgerOp[] ops)
    {
        var minimal = await PropertyCheck.MinimizeAsync(BookKind.Memory, ops, book => new SeparateCardCloseReferences(book));

        minimal.ShouldNotBeNull($"{name} must fail with the old references");
        output.WriteLine(LedgerGen.Print(minimal.Value.Ops));
        minimal.Value.Ops.Count.ShouldBeLessThanOrEqualTo(4, name);
        minimal.Value.Ops[0].ShouldBeOfType<FundOp>(name);
        minimal.Value.Ops.Count(op => op is FundOp).ShouldBe(1, name);
        minimal.Value.Ops[^1].ShouldBe(new RaceOp(new CaptureCardOp(0, ((CaptureCardOp)((RaceOp)ops[^1]).First).Percent, false), new ReverseCardOp(0)), name);
    }

    public static TheoryData<string, LedgerOp[]> Stubborn()
    {
        var uk = new WalletRef(0, 1, 1);
        var ie = new WalletRef(1, 0, 0);
        var ieEuro = new WalletRef(1, 0, 1);
        return new TheoryData<string, LedgerOp[]>
        {
            {
                "a race that only set up the hold account",
                [
                    new FundOp(uk, 15874),
                    new RaceOp(new AuthorizeOp(uk, 4416, 1), new PlaceHoldOp(uk, 4188, 1, 60)),
                    new RaceOp(new ReleaseHoldOp(0), new ExpireOp()),
                    new PayoutOp(uk, 8932),
                    new RaceOp(new CaptureCardOp(0, 86, false), new ReverseCardOp(0)),
                ]
            },
            {
                "a refused authorization that a repeat made succeed",
                [
                    new RaceOp(new PlaceHoldOp(ie, 9103, 0, 2), new AuthorizeOp(ie, 2258, 1)),
                    new FundOp(ie, 9633),
                    new RepeatOp(1),
                    new PayoutOp(ie, 5076),
                    new RaceOp(new CaptureCardOp(0, 91, false), new ReverseCardOp(0)),
                ]
            },
            {
                "two deposits the payout needed together",
                [
                    new FundOp(ie, 6497),
                    new FundOp(ie, 11239),
                    new PayoutOp(ie, 9936),
                    new AuthorizeOp(ie, 3423, 0),
                    new RaceOp(new CaptureCardOp(0, 36, false), new ReverseCardOp(0)),
                ]
            },
            {
                "an unrelated card created before the one that races",
                [
                    new FundOp(ieEuro, 10000),
                    new FundOp(new WalletRef(0, 1, 0), 5000),
                    new AuthorizeOp(new WalletRef(0, 1, 0), 1000, 0),
                    new AuthorizeOp(ieEuro, 2000, 0),
                    new AuthorizeOp(ieEuro, 3000, 1),
                    new RaceOp(new CaptureCardOp(1, 50, false), new ReverseCardOp(1)),
                ]
            },
            {
                "unrelated steps a repeat pointed past",
                [
                    new FundOp(new WalletRef(0, 1, 1), 11831),
                    new FundOp(new WalletRef(1, 1, 0), 7842),
                    new PayoutOp(ieEuro, 3219),
                    new FundOp(new WalletRef(0, 0, 1), 14353),
                    new FundOp(new WalletRef(1, 1, 1), 6158),
                    new PayoutOp(ieEuro, 5458),
                    new AuthorizeOp(ieEuro, 944, 0),
                    new FundOp(ieEuro, 12991),
                    new RepeatOp(6),
                    new PlaceHoldOp(ieEuro, 2267, 0, 60),
                    new RaceOp(new CaptureCardOp(0, 42, false), new ReverseCardOp(0)),
                ]
            },
        };
    }

    private async Task RunAsync(BookKind book)
    {
        var profile = ModelProfile.For(book);
        var stats = new RunStats();
        var clock = Stopwatch.StartNew();
        Exception? failure = null;
        try
        {
            await PropertyCheck.SampleAsync(book, profile, stats, output.WriteLine);
        }
        catch (Exception e)
        {
            failure = e;
            throw;
        }
        finally
        {
            Report(book, profile, stats, clock.Elapsed, failure);
        }

        stats.Steps.ShouldBeGreaterThan(stats.Sequences, "the sequences ran no steps");
        var reached = stats.Kinds.Where(k => k.Value.Ok > 0).Select(k => k.Key).ToHashSet(StringComparer.Ordinal);
        string[] core = ["Fund", "Authorize", "CaptureCard", "SettleCard", "ReverseCard", "RefundCard", "PlaceHold", "CaptureHold", "ReleaseHold", "Payout", "BankEvent", "Expire", "Repeat", "Restart"];
        core.Where(kind => !reached.Contains(kind)).ShouldBeEmpty("these kinds of step never succeeded, so the run proved nothing about them");
    }

    /// <summary>Writes what the run exercised to the test output and, when LAB_MODEL_REPORT names a file, appends it there as Markdown for the job summary.</summary>
    private void Report(BookKind book, ModelProfile profile, RunStats stats, TimeSpan elapsed, Exception? failure)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"### Ledger model, {book.ToString().ToLowerInvariant()} book, {profile.Name} profile")
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"{(failure is null ? "Passed" : "FAILED")}: {stats.Sequences:N0} sequences and {stats.Steps:N0} steps in {elapsed.TotalSeconds:N0} s.")
            .AppendLine()
            .AppendLine("| Step | Succeeded | Refused |")
            .AppendLine("|---|---:|---:|");
        foreach (var (kind, (ok, refused)) in stats.Kinds)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| {kind} | {ok:N0} | {refused:N0} |");
        }

        if (failure is not null)
        {
            text.AppendLine().AppendLine("```").AppendLine(failure.Message).AppendLine("```");
        }

        output.WriteLine(text.ToString());
        if (Environment.GetEnvironmentVariable(ModelProfile.ReportVariable) is { Length: > 0 } path)
        {
            File.AppendAllText(path, text.AppendLine().ToString());
        }
    }
}

/// <summary>
/// The bug before the card close reference: a capture is filed under card:{id}:capture and a reversal under card:{id}:reverse, so the book
/// takes both. It sits between the Ledger and the store only in the test that proves the property finds it.
/// </summary>
public sealed class SeparateCardCloseReferences(IJournalStore inner) : IJournalStore
{
    public Task<Result<PostOutcome>> PostAsync(Journal journal, CancellationToken ct)
    {
        if (!journal.Reference.StartsWith("card:", StringComparison.Ordinal) || !journal.Reference.EndsWith(":close", StringComparison.Ordinal))
        {
            return inner.PostAsync(journal, ct);
        }

        var captured = journal.Postings.Any(p => p.Account.Split(':')[1] == "merchant");
        var reference = journal.Reference[..^"close".Length] + (captured ? "capture" : "reverse");
        return inner.PostAsync(journal with { Reference = reference }, ct);
    }

    public Task<long> BalanceAsync(string account, CancellationToken ct) => inner.BalanceAsync(account, ct);

    public Task<IReadOnlyList<Journal>> JournalsAsync(string account, CancellationToken ct) => inner.JournalsAsync(account, ct);

    public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string tenantId, CancellationToken ct) => inner.BalancesAsync(tenantId, ct);

    public Task<Journal?> ByReferenceAsync(string tenantId, string reference, CancellationToken ct) => inner.ByReferenceAsync(tenantId, reference, ct);
}
