using Lab.Ledger.Application;
using Lab.Ledger.Domain;
using Lab.Ledger.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Lab.Ledger.Tests;

public class BookIntegrityCheckTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 3, 0, 0, TimeSpan.Zero);

    private sealed class ScriptedBook : IBookIntegrity
    {
        public IReadOnlyList<TenantBookCheck> Tenants { get; set; } = [];

        public Task<IReadOnlyList<TenantBookCheck>> VerifyAsync(CancellationToken ct) => Task.FromResult(Tenants);
    }

    private static TenantBookCheck Tenant(string tenant, string? cell = null, BalanceDrift[]? drifts = null, UnbalancedJournal[]? unbalanced = null) =>
        new(cell, tenant, 4, 2, drifts ?? [], unbalanced ?? []);

    private static (BookIntegrityCheck Check, ScriptedBook Book, InMemoryOpsStore Ops, OpsService Service, FakeTime Time) Build()
    {
        var time = new FakeTime(T0);
        var ops = new InMemoryOpsStore();
        var service = new OpsService(ops, time);
        var book = new ScriptedBook();
        return (new BookIntegrityCheck(book, service, time), book, ops, service, time);
    }

    [Fact]
    public async Task A_clean_book_opens_nothing()
    {
        var (check, book, ops, _, _) = Build();
        book.Tenants = [Tenant("uk"), Tenant("us")];

        var report = await check.RunAsync(default);

        report.Clean.ShouldBeTrue();
        report.Opened.ShouldBe(0);
        (await ops.ListAsync("uk", null, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Every_drifted_account_and_unbalanced_journal_opens_its_own_item_with_a_four_hour_deadline()
    {
        var (check, book, ops, _, _) = Build();
        var journal = Guid.NewGuid();
        book.Tenants =
        [
            Tenant("uk", drifts: [new("uk:wallet:a:GBP", 80_00, 87_00), new("uk:wallet:b:GBP", null, 5_00)], unbalanced: [new(journal, "fund-a", 7_00, 2)]),
            Tenant("us"),
        ];

        var report = await check.RunAsync(default);

        report.Opened.ShouldBe(3);
        report.Drifts.ShouldBe(2);
        report.Unbalanced.ShouldBe(1);
        var items = (await ops.ListAsync("uk", null, default)).OrderBy(i => i.Subject, StringComparer.Ordinal).ToList();
        items.Select(i => (i.Kind, i.Subject)).ShouldBe(
        [
            (BookIntegrityKinds.UnbalancedJournal, "journal:fund-a"),
            (BookIntegrityKinds.BalanceDrift, "uk:wallet:a:GBP"),
            (BookIntegrityKinds.BalanceDrift, "uk:wallet:b:GBP"),
        ]);
        items.ShouldAllBe(i => i.DueAt == T0.AddHours(4) && i.Status == OpsStatus.Open && i.TenantId == "uk");
        items[1].Detail.ShouldStartWith("The stored balance of uk:wallet:a:GBP is 8000, but its postings add up to 8700.");
        items[2].Detail.ShouldStartWith("uk:wallet:b:GBP has postings that add up to 500, but no stored balance.");
        items[0].Detail.ShouldStartWith($"Journal fund-a ({journal:N}) has 2 lines that add up to 700 instead of zero.");
        (await ops.ListAsync("us", null, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Running_again_while_the_item_is_open_opens_nothing_and_a_clean_run_does_not_close_it()
    {
        var (check, book, ops, _, time) = Build();
        var drifted = Tenant("uk", drifts: [new("uk:wallet:a:GBP", 1, 0)]);
        book.Tenants = [drifted];
        await check.RunAsync(default);

        time.Advance(TimeSpan.FromDays(1));
        var second = await check.RunAsync(default);
        book.Tenants = [Tenant("uk")];
        time.Advance(TimeSpan.FromDays(1));
        await check.RunAsync(default);

        second.Opened.ShouldBe(0);
        var item = (await ops.ListAsync("uk", null, default)).ShouldHaveSingleItem();
        item.Status.ShouldBe(OpsStatus.Open);
        item.DueAt.ShouldBe(T0.AddHours(4));
    }

    [Fact]
    public async Task Drift_that_comes_back_after_someone_resolved_it_reopens_the_same_item()
    {
        var (check, book, ops, service, time) = Build();
        book.Tenants = [Tenant("uk", drifts: [new("uk:wallet:a:GBP", 1, 0)])];
        await check.RunAsync(default);
        var id = (await ops.ListAsync("uk", null, default)).Single().Id;
        (await service.AssignAsync("uk", id, "ana", "ana", default)).IsSuccess.ShouldBeTrue();
        (await service.ResolveAsync("uk", id, "Closed before anyone rebuilt the balance.", "ana", default)).IsSuccess.ShouldBeTrue();

        time.Advance(TimeSpan.FromDays(1));
        var report = await check.RunAsync(default);

        report.Opened.ShouldBe(1);
        var item = (await ops.ListAsync("uk", null, default)).ShouldHaveSingleItem();
        item.Id.ShouldBe(id);
        item.Status.ShouldBe(OpsStatus.InProgress);
        item.DueAt.ShouldBe(T0.AddDays(1).AddHours(4));
    }

    [Fact]
    public async Task The_same_account_drifting_in_two_cells_is_two_items()
    {
        var (check, book, ops, _, _) = Build();
        book.Tenants =
        [
            Tenant("uk", "cell-1", drifts: [new("uk:wallet:a:GBP", 1, 0)]),
            Tenant("uk", "cell-2", drifts: [new("uk:wallet:a:GBP", 2, 0)]),
        ];

        (await check.RunAsync(default)).Opened.ShouldBe(2);

        (await ops.ListAsync("uk", null, default)).Select(i => i.Subject).Order(StringComparer.Ordinal)
            .ShouldBe(["uk:wallet:a:GBP@cell-1", "uk:wallet:a:GBP@cell-2"]);
    }

    [Fact]
    public void The_difference_never_wraps_at_the_64_bit_limits()
    {
        new BalanceDrift("a", long.MinValue, long.MaxValue).Difference.ShouldBe((Int128)long.MinValue - long.MaxValue);
        new BalanceDrift("a", null, 5).Difference.ShouldBe((Int128)(-5));
    }

    [Theory]
    [InlineData(2, 700, "Journal fund-a (00000000000000000000000000000000) has 2 lines that add up to 700 instead of zero. Its lines were changed outside the service. Find the account whose line was changed, then run correct-journal as the owner: in one transaction it takes the difference back off that account into the tenant's suspense account, sets both balances to their postings and accepts this journal.")]
    [InlineData(1, -3, "Journal fund-a (00000000000000000000000000000000) has 1 line that adds up to -3 instead of zero. Its lines were changed outside the service. Find the account whose line was changed, then run correct-journal as the owner: in one transaction it takes the difference back off that account into the tenant's suspense account, sets both balances to their postings and accepts this journal.")]
    [InlineData(0, 0, "Journal fund-a (00000000000000000000000000000000) has no lines left. Its lines were deleted outside the service. Insert them back from a backup as the owner, since the book refuses changes but not additions.")]
    public void An_unbalanced_journal_reads_right_for_one_line_and_for_none(int lines, long sum, string expected) =>
        BookIntegrityCheck.Describe(new UnbalancedJournal(Guid.Empty, "fund-a", sum, lines)).ShouldBe(expected);

    [Fact]
    public void A_drift_item_says_a_correcting_journal_cannot_clear_it_and_names_the_owner_repair()
    {
        const string Repair = " The book was changed outside the service. A journal booked through the service moves the balance and the postings together, so it cannot clear this. If a journal of the same tenant is reported as not adding up to zero, close that one first with correct-journal, since repair-balances refuses to sum an edited line into money. Once you know the postings are right, run repair-balances as the owner: it rebuilds every drifted balance in the database from its postings, with the book locked while it runs.";

        BookIntegrityCheck.Describe(new BalanceDrift("uk:wallet:a:GBP", 80_00, 87_00)).ShouldBe("The stored balance of uk:wallet:a:GBP is 8000, but its postings add up to 8700." + Repair);
        BookIntegrityCheck.Describe(new BalanceDrift("uk:wallet:a:GBP", null, 5_00)).ShouldBe("uk:wallet:a:GBP has postings that add up to 500, but no stored balance." + Repair);
    }
}

public class BookIntegrityScheduleTests
{
    [Theory]
    [InlineData("2026-03-01T02:59:59Z", "03:00", "2026-03-01T03:00:00Z")]
    [InlineData("2026-03-01T03:00:00Z", "03:00", "2026-03-02T03:00:00Z")]
    [InlineData("2026-03-01T23:30:00Z", "03:00", "2026-03-02T03:00:00Z")]
    [InlineData("2026-03-01T22:30:00-05:00", "03:00", "2026-03-03T03:00:00Z")]
    [InlineData("2026-12-31T23:59:00Z", "00:00", "2027-01-01T00:00:00Z")]
    public void The_check_runs_next_at_the_configured_utc_time(string now, string at, string expected) =>
        BookIntegrityWorker.NextRun(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture), TimeOnly.Parse(at, System.Globalization.CultureInfo.InvariantCulture))
            .ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void The_time_of_day_defaults_to_three_in_the_morning_and_a_bad_value_stops_startup()
    {
        BookIntegrityWorker.ReadDailyAtUtc(Config()).ShouldBe(new TimeOnly(3, 0));
        BookIntegrityWorker.ReadDailyAtUtc(Config(("Ledger:Integrity:DailyAtUtc", "22:15"))).ShouldBe(new TimeOnly(22, 15));

        Should.Throw<InvalidOperationException>(() => BookIntegrityWorker.ReadDailyAtUtc(Config(("Ledger:Integrity:DailyAtUtc", "3am"))))
            .Message.ShouldContain("HH:mm");
    }

    internal static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();
}

public class LedgerCommandTests
{
    private const string Owner = "Host=postgres;Username=lab;Password=lab;Database=ledger";
    private const string App = "Host=postgres;Username=ledger_app;Password=app-secret;Database=ledger";

    [Fact]
    public void Migrate_accepts_an_owner_and_a_separate_service_role_on_the_same_database() =>
        LedgerMigrateCommand.Refusal(BookIntegrityScheduleTests.Config(("Postgres:MigrationConnectionString", Owner), ("Postgres:ConnectionString", App))).ShouldBeNull();

    [Theory]
    [InlineData(null, App, "set Postgres:MigrationConnectionString")]
    [InlineData(Owner, null, "set Postgres:MigrationConnectionString")]
    [InlineData(Owner, "Host=postgres;Password=x;Database=ledger", "must name their user")]
    [InlineData(Owner, Owner, "both connect as lab")]
    [InlineData(Owner, "Host=postgres;Username=ledger_app;Password=x;Database=other", "the grants would land in the wrong database")]
    [InlineData(Owner, "Host=postgres;Username=ledger_app;Database=ledger", "has no password for ledger_app")]
    [InlineData(Owner, "Host=postgres;Username=ledger_app;Password=;Database=ledger", "has no password for ledger_app")]
    [InlineData(Owner, "Host=postgres;Username=ledger_app;Password=sen\u00e9ha;Database=ledger", "must be printable ASCII")]
    public void Migrate_refuses_a_configuration_that_would_leave_the_book_writable_or_grant_in_the_wrong_place(string? owner, string? app, string reason)
    {
        var values = new List<(string, string)>();
        if (owner is not null)
        {
            values.Add(("Postgres:MigrationConnectionString", owner));
        }

        if (app is not null)
        {
            values.Add(("Postgres:ConnectionString", app));
        }

        LedgerMigrateCommand.Refusal(BookIntegrityScheduleTests.Config([.. values])).ShouldNotBeNull().ShouldContain(reason);
    }

    [Fact]
    public void Migrate_refuses_cells_because_it_only_covers_the_single_store() =>
        LedgerMigrateCommand.Refusal(BookIntegrityScheduleTests.Config(
                ("Postgres:MigrationConnectionString", Owner), ("Postgres:ConnectionString", App),
                ("Ledger:Cells:shared:ConnectionString", App)))
            .ShouldNotBeNull().ShouldContain("Ledger:Cells");

    [Theory]
    [InlineData(new string[0], "use repair-balances")]
    [InlineData(new[] { "repair-balances", "now" }, "use repair-balances")]
    [InlineData(new[] { "accept-journal", "uk", "fund-a" }, "accept-journal <tenant> <reference> <reason>")]
    [InlineData(new[] { "correct-journal", "uk", "fund-a", "uk:wallet:a:GBP" }, "correct-journal <tenant> <reference> <account> <reason>")]
    public void A_repair_with_the_wrong_arguments_is_refused_before_it_connects(string[] args, string reason) =>
        LedgerRepairCommand.Refusal(args, BookIntegrityScheduleTests.Config(("Postgres:MigrationConnectionString", Owner))).ShouldNotBeNull().ShouldContain(reason);

    [Fact]
    public void Correct_journal_reads_every_reference_and_account_pair_before_the_reason()
    {
        var (one, why) = LedgerRepairCommand.JournalsToCorrect(["correct-journal", "uk", "fund-a", "uk:wallet:a:GBP", "Incident", "46"]);
        one.ShouldBe([new JournalToCorrect("fund-a", "uk:wallet:a:GBP")]);
        why.ShouldBe("Incident 46");
        var (journals, reason) = LedgerRepairCommand.JournalsToCorrect(
            ["correct-journal", "uk", "fund-a", "uk:wallet:a:GBP", "fund-b", "uk:wallet:a:GBP", "fund-c", "uk:clearing:bank:GBP", "Incident", "46", "uk:wallet:a:GBP"]);
        journals.ShouldBe([new("fund-a", "uk:wallet:a:GBP"), new("fund-b", "uk:wallet:a:GBP"), new("fund-c", "uk:clearing:bank:GBP")]);
        reason.ShouldBe("Incident 46 uk:wallet:a:GBP");
        LedgerRepairCommand.JournalsToCorrect(["correct-journal", "uk", "fund-a", "uk:wallet:a:GBP", "fund-b", "br:wallet:a:BRL"]).Journals.ShouldHaveSingleItem();
    }

    [Fact]
    public void A_repair_runs_only_as_the_owner_and_only_on_the_single_store()
    {
        LedgerRepairCommand.Refusal(["repair-balances"], BookIntegrityScheduleTests.Config(("Postgres:MigrationConnectionString", Owner))).ShouldBeNull();
        LedgerRepairCommand.Refusal(["accept-journal", "uk", "fund-a", "incident", "42"], BookIntegrityScheduleTests.Config(("Postgres:MigrationConnectionString", Owner))).ShouldBeNull();
        LedgerRepairCommand.Refusal(["correct-journal", "uk", "fund-a", "uk:wallet:a:GBP", "incident", "42"], BookIntegrityScheduleTests.Config(("Postgres:MigrationConnectionString", Owner))).ShouldBeNull();
        LedgerRepairCommand.Refusal(["correct-journal", "uk", "fund-a", "uk:wallet:a:GBP", "incident"], BookIntegrityScheduleTests.Config(("Postgres:ConnectionString", App)))
            .ShouldNotBeNull().ShouldContain("the service's own role may not repair the book");
        LedgerRepairCommand.Refusal(["repair-balances"], BookIntegrityScheduleTests.Config(("Postgres:ConnectionString", App)))
            .ShouldNotBeNull().ShouldContain("the service's own role may not repair the book");
        LedgerRepairCommand.Refusal(["repair-balances"], BookIntegrityScheduleTests.Config(
                ("Postgres:MigrationConnectionString", Owner), ("Postgres:ConnectionString", App), ("Ledger:Cells:shared:ConnectionString", App)))
            .ShouldNotBeNull().ShouldContain("Ledger:Cells");
    }

    [Fact]
    public void The_role_password_reaches_postgres_only_as_the_scram_verifier_postgres_itself_would_store()
    {
        var salt = Convert.FromBase64String("bGyP0ynEdMma6NrffHHSVg==");

        LedgerAppRole.ScramVerifier("pencil-Ledger-42", salt).ShouldBe(
            "SCRAM-SHA-256$4096:bGyP0ynEdMma6NrffHHSVg==$Ui0fIEy0d4C/jplhBOlUVYRFhgM94pq2yz70Tf7W0gQ=:/f1YIk+fbKxrc0oAl7rIviovnljD8NxlT63k/h0OXSQ=");
        Should.Throw<ArgumentException>(() => LedgerAppRole.ScramVerifier("sen\u00e9ha", salt));
        Should.Throw<ArgumentException>(() => LedgerAppRole.ScramVerifier(string.Empty, salt));
    }

    [Fact]
    public void The_application_role_comes_from_the_service_connection_string()
    {
        LedgerAppRole.From(App).ShouldBe(new LedgerAppRole("ledger_app", "app-secret"));
        LedgerAppRole.From("Host=postgres;Username=ledger_app;Database=ledger").Password.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => LedgerAppRole.From("Host=postgres;Database=ledger"));
    }

    [Fact]
    public async Task Verify_prints_one_line_per_tenant_and_exits_0_when_the_book_is_clean()
    {
        var output = new StringWriter();

        var exit = await LedgerVerifyCommand.PrintAsync([new(null, "uk", 4, 2, [], []), new("cell-2", "us", 0, 0, [], [])], output);

        exit.ShouldBe(0);
        Lines(output).ShouldBe(
        [
            "tenant uk: 4 accounts, 2 journals, clean",
            "tenant us in cell cell-2: 0 accounts, 0 journals, clean",
            "outcome: clean, 2 tenants, every balance matches its postings and every journal adds up to zero",
        ]);
    }

    [Fact]
    public async Task Verify_names_the_drifted_account_with_the_difference_only_and_exits_2()
    {
        var output = new StringWriter();
        var journal = Guid.Parse("8d4c1f9a-0000-4000-8000-000000000001");

        var exit = await LedgerVerifyCommand.PrintAsync(
        [
            new(null, "uk", 4, 3, [new("uk:wallet:a:GBP", 123_456, 124_156), new("uk:wallet:b:GBP", null, -250)], [new(journal, "fund-a", 7_00, 2)]),
            new(null, "us", 2, 1, [], []),
        ], output);

        exit.ShouldBe(2);
        Lines(output).ShouldBe(
        [
            "tenant uk: 4 accounts, 3 journals, DRIFT",
            "  account uk:wallet:a:GBP: the stored balance is off by -700 from the sum of its postings",
            "  account uk:wallet:b:GBP: no balance row, so the book is off by +250 from the sum of its postings",
            "  journal fund-a (8d4c1f9a000040008000000000000001): 2 lines that add up to +700 instead of zero",
            "tenant us: 2 accounts, 1 journal, clean",
            "outcome: drift, 2 accounts whose balance does not match their postings and 1 journal that does not add up to zero",
        ]);
        output.ToString().ShouldNotContain("123456");
        output.ToString().ShouldNotContain("124156");
    }

    [Fact]
    public async Task Verify_exits_2_for_a_journal_that_no_longer_adds_up_even_when_every_balance_matches_its_postings()
    {
        var output = new StringWriter();

        var exit = await LedgerVerifyCommand.PrintAsync([new(null, "uk", 2, 1, [], [new(Guid.Empty, "fund-a", -3, 2)])], output);

        exit.ShouldBe(2);
        Lines(output)[0].ShouldBe("tenant uk: 2 accounts, 1 journal, DRIFT");
        Lines(output)[^1].ShouldStartWith("outcome: drift, 0 accounts");
    }

    [Fact]
    public async Task Verify_counts_one_tenant_account_journal_and_line_in_the_singular()
    {
        var clean = new StringWriter();
        (await LedgerVerifyCommand.PrintAsync([new(null, "uk", 1, 1, [], [])], clean)).ShouldBe(0);
        Lines(clean).ShouldBe(
        [
            "tenant uk: 1 account, 1 journal, clean",
            "outcome: clean, 1 tenant, every balance matches its postings and every journal adds up to zero",
        ]);

        var drift = new StringWriter();
        (await LedgerVerifyCommand.PrintAsync(
            [new(null, "uk", 1, 2, [new("uk:wallet:a:GBP", 100, 150)], [new(Guid.Empty, "solo", 5, 1), new(Guid.Empty, "stripped", 0, 0)])], drift)).ShouldBe(2);
        Lines(drift).ShouldBe(
        [
            "tenant uk: 1 account, 2 journals, DRIFT",
            "  account uk:wallet:a:GBP: the stored balance is off by -50 from the sum of its postings",
            "  journal solo (00000000000000000000000000000000): 1 line that adds up to +5 instead of zero",
            "  journal stripped (00000000000000000000000000000000): no lines left",
            "outcome: drift, 1 account whose balance does not match its postings and 2 journals that do not add up to zero",
        ]);
    }

    [Fact]
    public async Task Verify_without_a_database_says_so_and_exits_1()
    {
        var output = new StringWriter();

        (await LedgerVerifyCommand.RunAsync(BookIntegrityScheduleTests.Config(), output, default)).ShouldBe(1);

        output.ToString().ShouldContain("Postgres:ConnectionString is not set");
    }

    private static string[] Lines(StringWriter output) =>
        output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
