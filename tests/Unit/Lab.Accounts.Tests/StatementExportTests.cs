using System.Text;
using Lab.Accounts.Application;
using Lab.InMemory;
using Lab.SharedKernel;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lab.Accounts.Tests;

public class StatementCsvTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private static AccountReadModel Model(string currency, params StatementLine[] lines) =>
        new(Guid.Parse("018f3c1e-6b3c-7d4e-8f50-1b2c3d4e5f60").ToString(), Guid.NewGuid(), currency, lines.Sum(l => l.Amount), lines.Length - 1, lines);

    private static StatementLine Line(string kind, decimal amount, int day, string? reference = null, string? merchant = null, long? revision = null) =>
        new(kind, amount, T0.AddDays(day), reference, merchant, null, null, null, revision);

    private static string[] Rows(StatementCsvFile file) =>
        Encoding.UTF8.GetString(file.Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Amounts_and_running_balance_carry_exactly_the_currency_exponent()
    {
        var model = Model("BRL",
            Line("account-opened", 0m, 0, revision: 0),
            Line("deposit", 100m, 1, "salary", revision: 1),
            Line("card-purchase", -25.5m, 2, null, "Bakery", revision: 2),
            Line("withdrawal", -0.05m, 3, revision: 3));

        var file = StatementCsv.Build(model, T0, T0.AddDays(10));

        file.Rows.ShouldBe(4);
        var rows = Rows(file);
        rows[0].ShouldBe("occurred_at,entry_id,kind,event_type,reference,merchant,counterparty_account_id,amount,balance_after,currency");
        rows[2].ShouldBe("2026-11-02T12:00:00.000Z,018f3c1e-6b3c-7d4e-8f50-1b2c3d4e5f60:0000000001,deposit,,salary,,,100.00,100.00,BRL");
        rows[3].ShouldEndWith(",Bakery,,-25.50,74.50,BRL");
        rows[4].ShouldEndWith(",-0.05,74.45,BRL");
    }

    [Fact]
    public void A_currency_without_decimals_and_one_with_three_keep_their_own_exponent()
    {
        Rows(StatementCsv.Build(Model("JPY", Line("deposit", 1500m, 0)), T0, T0.AddDays(1)))[1].ShouldEndWith(",1500,1500,JPY");
        Rows(StatementCsv.Build(Model("KWD", Line("deposit", 1.5m, 0)), T0, T0.AddDays(1)))[1].ShouldEndWith(",1.500,1.500,KWD");
    }

    [Fact]
    public void Only_lines_in_the_half_open_range_are_written_but_the_balance_counts_every_earlier_line()
    {
        var model = Model("BRL", Line("deposit", 10m, 0), Line("deposit", 20m, 1), Line("deposit", 30m, 2), Line("deposit", 40m, 3));

        var file = StatementCsv.Build(model, T0.AddDays(1), T0.AddDays(3));

        file.Rows.ShouldBe(2);
        var rows = Rows(file);
        rows.Length.ShouldBe(3);
        rows[1].ShouldEndWith(",20.00,30.00,BRL");
        rows[2].ShouldEndWith(",30.00,60.00,BRL");
    }

    [Fact]
    public void An_amount_finer_than_the_currency_allows_is_refused_instead_of_rounded()
    {
        Should.Throw<InvalidOperationException>(() => StatementCsv.Build(Model("BRL", Line("deposit", 0.001m, 0)), T0, T0.AddDays(1)));
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+5551234", "'+5551234")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("\tcmd", "'\tcmd")]
    [InlineData("＝1+1", "'＝1+1")]
    [InlineData("=HYPERLINK(\"http://x\",\"y\")", "\"'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")\"")]
    [InlineData("\r=1", "\"'\r=1\"")]
    [InlineData("rent, march", "\"rent, march\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    [InlineData("salary 2026", "salary 2026")]
    [InlineData("a=1", "a=1")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_text_cell_is_neutralised_against_formulas_and_quoted_by_RFC_4180(string? value, string expected)
    {
        StatementCsv.Cell(value).ShouldBe(expected);
    }

    [Fact]
    public void Caller_text_in_reference_and_merchant_is_escaped_while_negative_amounts_stay_numbers()
    {
        var model = Model("BRL", Line("card-purchase", -12.5m, 0, "=cmd|' /C calc'!A0", "@evil,shop"));

        var row = Rows(StatementCsv.Build(model, T0, T0.AddDays(1)))[1];

        row.ShouldContain(",'=cmd|' /C calc'!A0,\"'@evil,shop\",,-12.50,-12.50,BRL");
    }
}

public class StatementExportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset At { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class FakeObjects : IExportObjectStore
    {
        public Dictionary<string, byte[]> Objects { get; } = [];

        public int FailPuts { get; set; }

        public int Puts { get; private set; }

        public bool Available => true;

        public Task PrepareAsync(int retentionDays, CancellationToken ct) => Task.CompletedTask;

        public Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct)
        {
            Puts++;
            if (FailPuts-- > 0)
            {
                throw new IOException("object store down");
            }

            Objects[key] = content;
            return Task.CompletedTask;
        }

        public Uri PresignGet(string key, string fileName, TimeSpan ttl) => new($"http://objects.test/{key}?ttl={(int)ttl.TotalSeconds}");
    }

    private sealed class Harness
    {
        public Clock Clock { get; } = new(Now);

        public InMemoryStatementExportStore Store { get; } = new();

        public InMemoryReadModelStore<AccountReadModel> Statements { get; } = new();

        public FakeObjects Objects { get; } = new();

        public StatementExportOptions Options { get; init; } = StatementExportOptions.Default;

        public Guid AccountId { get; } = Guid.NewGuid();

        public Guid HolderId { get; } = Guid.NewGuid();

        public StatementExports Exports =>
            new(Store, new FreshReads(Statements, new InProcessAccountChangeNotifier(), ReadYourWritesOptions.Default with { MaxWait = TimeSpan.FromMilliseconds(10) }, TimeProvider.System), Objects, Options, Clock);

        public StatementExportProcessor Processor => new(Store, Statements, Objects, Options, Clock, NullLogger<StatementExportProcessor>.Instance);

        public Task SeedAsync(int deposits, long? version = null)
        {
            var lines = Enumerable.Range(0, deposits)
                .Select(i => new StatementLine("deposit", 10m, Now.AddDays(-10).AddHours(i), $"ref-{i}", Revision: i)).ToArray();
            var model = new AccountReadModel(AccountId.ToString(), HolderId, "BRL", 10m * deposits, version ?? deposits - 1, lines, "tenant-a");
            return Statements.ApplyAsync("test", 0, model.Id, _ => model, CancellationToken.None);
        }

        public StatementExportRequest Request(string key, string? format = "csv", int days = 30, long version = 0) =>
            new(AccountId, "tenant-a", HolderId, version, key, Now.AddDays(-days), Now.AddDays(1), format);
    }

    [Fact]
    public async Task A_requested_export_is_built_once_and_then_answers_a_short_lived_url()
    {
        var h = new Harness();
        await h.SeedAsync(3);

        var job = (await h.Exports.RequestAsync(h.Request("k1", version: 2), CancellationToken.None)).Value;
        job.Status.ShouldBe(StatementExportStatus.Pending);
        job.To.ShouldBe(Now, "a range ending in the future is cut at the moment of the request, so a retry writes the same lines");

        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Completed);
        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Idle);

        var view = (await h.Exports.GetAsync(job.Id, CancellationToken.None))!;
        view.Status.ShouldBe(StatementExportStatus.Ready);
        view.Job.Rows.ShouldBe(3);
        view.DownloadUrl!.Query.ShouldContain("ttl=300");
        view.DownloadExpiresAt.ShouldBe(Now.AddMinutes(5));
        view.ExpiresAt.ShouldBe(Now.AddDays(7));
        h.Objects.Objects.Keys.Single().ShouldBe($"statement-exports/tenant-a/{h.AccountId}/{job.Id}.csv");
    }

    [Fact]
    public async Task The_same_key_returns_the_same_job_and_a_different_body_under_it_is_a_conflict()
    {
        var h = new Harness();
        await h.SeedAsync(1);

        var first = (await h.Exports.RequestAsync(h.Request("k1"), CancellationToken.None)).Value;
        var again = (await h.Exports.RequestAsync(h.Request("k1"), CancellationToken.None)).Value;
        var other = await h.Exports.RequestAsync(h.Request("k1", days: 5), CancellationToken.None);

        again.Id.ShouldBe(first.Id);
        other.Error.Code.ShouldBe("export.idempotency_key_reused");
        other.Error.Type.ShouldBe(ErrorType.Conflict);
    }

    [Fact]
    public async Task Bad_requests_are_refused_before_any_job_exists()
    {
        var h = new Harness { Options = StatementExportOptions.Default with { MaxRows = 2 } };
        await h.SeedAsync(3);

        (await h.Exports.RequestAsync(h.Request("a", format: "pdf"), CancellationToken.None)).Error.Code.ShouldBe("export.unsupported_format");
        (await h.Exports.RequestAsync(h.Request("b") with { To = Now.AddDays(-40) }, CancellationToken.None)).Error.Code.ShouldBe("export.invalid_range");
        (await h.Exports.RequestAsync(h.Request("c", days: 400), CancellationToken.None)).Error.Code.ShouldBe("export.range_too_long");
        var tooMany = await h.Exports.RequestAsync(h.Request("d"), CancellationToken.None);
        tooMany.Error.Code.ShouldBe("export.too_many_rows");
        tooMany.Error.Type.ShouldBe(ErrorType.BusinessRule);
        tooMany.Error.Message.ShouldContain("at most 2");
        (await h.Store.ClaimAsync(Now, TimeSpan.FromMinutes(1), 5, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Without_an_object_store_exports_are_unavailable()
    {
        var h = new Harness();
        var exports = new StatementExports(
            h.Store, new FreshReads(h.Statements, new InProcessAccountChangeNotifier(), ReadYourWritesOptions.Default, TimeProvider.System),
            new UnavailableExportObjectStore(), h.Options, h.Clock);

        (await exports.RequestAsync(h.Request("k"), CancellationToken.None)).Error.Type.ShouldBe(ErrorType.Unavailable);
    }

    [Fact]
    public async Task A_worker_that_dies_mid_job_leaves_a_lease_the_next_worker_takes_over_after_it_expires()
    {
        var h = new Harness();
        await h.SeedAsync(2);
        var job = (await h.Exports.RequestAsync(h.Request("k"), CancellationToken.None)).Value;

        var crashed = await h.Store.ClaimAsync(h.Clock.At, h.Options.Lease, h.Options.MaxAttempts, CancellationToken.None);
        crashed!.Attempts.ShouldBe(1);
        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Idle, "the lease of the dead worker is still valid");

        h.Clock.At += h.Options.Lease + TimeSpan.FromSeconds(1);
        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Completed);

        var done = (await h.Store.GetAsync(job.Id, CancellationToken.None))!;
        done.Status.ShouldBe(StatementExportStatus.Ready);
        done.Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task A_projection_behind_the_account_releases_the_job_without_spending_an_attempt()
    {
        var h = new Harness();
        await h.SeedAsync(2, version: 1);
        var job = (await h.Exports.RequestAsync(h.Request("k", version: 5), CancellationToken.None)).Value;

        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Released);
        var waiting = (await h.Store.GetAsync(job.Id, CancellationToken.None))!;
        waiting.Status.ShouldBe(StatementExportStatus.Pending);
        waiting.Attempts.ShouldBe(0);

        h.Clock.At += h.Options.ProjectionWait + TimeSpan.FromSeconds(1);
        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Failed);
        (await h.Store.GetAsync(job.Id, CancellationToken.None))!.ErrorCode.ShouldBe("export.projection_behind");
    }

    [Fact]
    public async Task A_failing_object_store_is_retried_and_the_job_fails_for_good_after_the_last_attempt()
    {
        var h = new Harness { Options = StatementExportOptions.Default with { MaxAttempts = 2 } };
        await h.SeedAsync(1);
        h.Objects.FailPuts = 10;
        var job = (await h.Exports.RequestAsync(h.Request("k"), CancellationToken.None)).Value;

        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Released);
        h.Clock.At += TimeSpan.FromMinutes(1);
        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Failed);

        var failed = (await h.Exports.GetAsync(job.Id, CancellationToken.None))!;
        failed.Status.ShouldBe(StatementExportStatus.Failed);
        failed.Job.ErrorCode.ShouldBe("export.gave_up");
        h.Objects.Puts.ShouldBe(2);
    }

    [Fact]
    public async Task The_worker_refuses_a_file_over_the_byte_limit_with_a_clear_code()
    {
        var h = new Harness { Options = StatementExportOptions.Default with { MaxBytes = 200 } };
        await h.SeedAsync(5);
        var job = (await h.Exports.RequestAsync(h.Request("k"), CancellationToken.None)).Value;

        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Failed);

        var failed = (await h.Store.GetAsync(job.Id, CancellationToken.None))!;
        failed.ErrorCode.ShouldBe("export.too_large");
        h.Objects.Objects.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_worker_counts_again_and_fails_a_job_whose_range_grew_past_the_row_limit()
    {
        var h = new Harness { Options = StatementExportOptions.Default with { MaxRows = 3 } };
        await h.SeedAsync(2);
        var job = (await h.Exports.RequestAsync(h.Request("k", version: 1), CancellationToken.None)).Value;
        await h.SeedAsync(5);

        (await h.Processor.RunOnceAsync(CancellationToken.None)).ShouldBe(ExportOutcome.Failed);

        (await h.Store.GetAsync(job.Id, CancellationToken.None))!.ErrorCode.ShouldBe("export.too_many_rows");
        h.Objects.Objects.ShouldBeEmpty();
    }

    [Fact]
    public async Task After_the_retention_the_export_reads_as_expired_and_hands_out_no_url()
    {
        var h = new Harness();
        await h.SeedAsync(1);
        var job = (await h.Exports.RequestAsync(h.Request("k"), CancellationToken.None)).Value;
        await h.Processor.RunOnceAsync(CancellationToken.None);

        h.Clock.At = Now.AddDays(7).AddMinutes(-2);
        var late = (await h.Exports.GetAsync(job.Id, CancellationToken.None))!;
        late.DownloadExpiresAt.ShouldBe(Now.AddDays(7), "a URL never outlives the object");

        h.Clock.At = Now.AddDays(7);
        var gone = (await h.Exports.GetAsync(job.Id, CancellationToken.None))!;
        gone.Status.ShouldBe(StatementExportStatus.Expired);
        gone.DownloadUrl.ShouldBeNull();
    }
}
