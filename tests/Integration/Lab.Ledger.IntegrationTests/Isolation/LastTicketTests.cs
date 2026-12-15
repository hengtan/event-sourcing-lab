using System.Data;
using Lab.TestSupport;
using Npgsql;

namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// The last ticket sold twice: two buyers both see one seat left, both pay, both get a ticket. It is a check-then-act race that breaks
/// Consistency (one seat, two owners). The strongest fixes move the rule into the database, where a CHECK or a UNIQUE constraint refuses
/// the second sale no matter how the application interleaves.
/// </summary>
[Collection(IsolationRaces.Name)]
public sealed class LastTicketTests : SchemaTest
{
    public enum Strategy
    {
        CheckConstraint,
        UniqueSeat,
        SelectForUpdate,
        SerializableWithRetry,
    }

    protected override string Prefix => "iso_seat";

    protected override string Tables => """
        CREATE TABLE show (id int PRIMARY KEY, seats_left int NOT NULL, CONSTRAINT seats_never_negative CHECK (seats_left >= 0));
        CREATE TABLE ticket (id serial PRIMARY KEY, show_id int NOT NULL, seat int NOT NULL, buyer text NOT NULL, price_minor bigint NOT NULL);
        CREATE TABLE numbered_ticket (show_id int NOT NULL, seat int NOT NULL, buyer text NOT NULL, CONSTRAINT one_owner_per_seat UNIQUE (show_id, seat));
        INSERT INTO show VALUES (1, 1);
        """;

    private const string SeatsLeft = "SELECT seats_left FROM show WHERE id = 1";

    private Task<long> Tickets(string table = "ticket") => Db.ScalarAsync<long>($"SELECT COUNT(*) FROM {table} WHERE show_id = 1");

    private static async Task<bool> NaiveBuy(Tx tx, string buyer, string seatsLeftQuery = SeatsLeft)
    {
        var left = await tx.ScalarAsync<int>(seatsLeftQuery);
        if (left <= 0)
        {
            return false;
        }

        await tx.ExecuteAsync("UPDATE show SET seats_left = $1 WHERE id = 1", left - 1);
        await tx.ExecuteAsync("INSERT INTO ticket (show_id, seat, buyer, price_minor) VALUES (1, $1, $2, 45_00)", left, buyer);
        return true;
    }

    private static async Task<bool> ConstrainedBuy(Tx tx, string buyer)
    {
        await tx.ExecuteAsync("UPDATE show SET seats_left = seats_left - 1 WHERE id = 1");
        await tx.ExecuteAsync("INSERT INTO ticket (show_id, seat, buyer, price_minor) VALUES (1, 0, $1, 45_00)", buyer);
        return true;
    }

    private static async Task<bool> NumberedBuy(Tx tx, string buyer, int seat)
    {
        await tx.ExecuteAsync("INSERT INTO numbered_ticket (show_id, seat, buyer) VALUES (1, $1, $2)", seat, buyer);
        return true;
    }

    [RequiresInfraFact(5432)]
    public async Task Under_read_committed_check_then_act_sells_the_last_seat_twice()
    {
        await using var ana = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);
        await using var bia = await Tx.BeginAsync(Db.Data, IsolationLevel.ReadCommitted);

        (await ana.ScalarAsync<int>(SeatsLeft)).ShouldBe(1);
        (await bia.ScalarAsync<int>(SeatsLeft)).ShouldBe(1);
        await ana.ExecuteAsync("UPDATE show SET seats_left = 0 WHERE id = 1");
        await ana.ExecuteAsync("INSERT INTO ticket (show_id, seat, buyer, price_minor) VALUES (1, 1, 'ana', 45_00)");
        await ana.CommitAsync();
        await bia.ExecuteAsync("UPDATE show SET seats_left = 0 WHERE id = 1");
        await bia.ExecuteAsync("INSERT INTO ticket (show_id, seat, buyer, price_minor) VALUES (1, 1, 'bia', 45_00)");
        await bia.CommitAsync();

        (await Tickets()).ShouldBe(2, "one seat, two paid tickets");
        (await Db.ScalarAsync<int>(SeatsLeft)).ShouldBe(0, "and the counter looks perfectly healthy, which is why nobody notices");
    }

    [RequiresInfraFact(5432)]
    public async Task A_check_constraint_with_a_relative_decrement_refuses_the_second_buyer_with_23514()
    {
        await using var ana = await Tx.BeginAsync(Db.Data);
        await using var bia = await Tx.BeginAsync(Db.Data);

        await ConstrainedBuy(ana, "ana");
        var biaBuy = ConstrainedBuy(bia, "bia");
        await ShouldStayBlockedAsync(biaBuy);
        await ana.CommitAsync();

        var refused = await Should.ThrowAsync<PostgresException>(biaBuy);
        refused.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        refused.ConstraintName.ShouldBe("seats_never_negative");
        (await Tickets()).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task A_unique_seat_refuses_the_second_buyer_with_23505_once_the_first_commits()
    {
        await using var ana = await Tx.BeginAsync(Db.Data);
        await using var bia = await Tx.BeginAsync(Db.Data);

        await NumberedBuy(ana, "ana", 1);
        var biaBuy = NumberedBuy(bia, "bia", 1);
        await ShouldStayBlockedAsync(biaBuy);
        await ana.CommitAsync();

        var refused = await Should.ThrowAsync<PostgresException>(biaBuy);
        refused.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        refused.ConstraintName.ShouldBe("one_owner_per_seat");
        (await Tickets("numbered_ticket")).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Select_for_update_makes_the_second_buyer_wait_and_then_see_no_seat()
    {
        const string LockedSeatsLeft = SeatsLeft + " FOR UPDATE";
        await using var ana = await Tx.BeginAsync(Db.Data);
        await using var bia = await Tx.BeginAsync(Db.Data);

        (await NaiveBuy(ana, "ana", LockedSeatsLeft)).ShouldBeTrue();
        var biaBuy = NaiveBuy(bia, "bia", LockedSeatsLeft);
        await ShouldStayBlockedAsync(biaBuy);
        await ana.CommitAsync();

        (await biaBuy).ShouldBeFalse();
        await bia.CommitAsync();
        (await Tickets()).ShouldBe(1);
    }

    [RequiresInfraFact(5432)]
    public async Task Serializable_aborts_the_second_buyer_with_40001()
    {
        await using var ana = await Tx.BeginAsync(Db.Data, IsolationLevel.Serializable);
        await using var bia = await Tx.BeginAsync(Db.Data, IsolationLevel.Serializable);

        (await ana.ScalarAsync<int>(SeatsLeft)).ShouldBe(1);
        (await bia.ScalarAsync<int>(SeatsLeft)).ShouldBe(1);
        await ana.ExecuteAsync("UPDATE show SET seats_left = 0 WHERE id = 1");
        await ana.CommitAsync();

        var refused = await Should.ThrowAsync<PostgresException>(() => bia.ExecuteAsync("UPDATE show SET seats_left = 0 WHERE id = 1"));
        refused.SqlState.ShouldBe(PostgresErrorCodes.SerializationFailure);
    }

    [RequiresPostgresTheory]
    [InlineData(Strategy.CheckConstraint)]
    [InlineData(Strategy.UniqueSeat)]
    [InlineData(Strategy.SelectForUpdate)]
    [InlineData(Strategy.SerializableWithRetry)]
    public async Task Forty_buyers_racing_for_five_seats_get_exactly_five_tickets(Strategy strategy)
    {
        const int Seats = 5;
        await Db.ExecuteAsync($"UPDATE show SET seats_left = {Seats} WHERE id = 1");

        var sold = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Buy(strategy, $"buyer-{i}", i % Seats + 1)));

        sold.Count(s => s).ShouldBe(Seats);
        if (strategy == Strategy.UniqueSeat)
        {
            (await Tickets("numbered_ticket")).ShouldBe(Seats);
            (await Db.ScalarAsync<long>("SELECT COUNT(DISTINCT seat) FROM numbered_ticket WHERE show_id = 1")).ShouldBe(Seats);
            return;
        }

        (await Tickets()).ShouldBe(Seats);
        (await Db.ScalarAsync<int>(SeatsLeft)).ShouldBe(0);
    }

    private async Task<bool> Buy(Strategy strategy, string buyer, int seat)
    {
        if (strategy == Strategy.SerializableWithRetry)
        {
            return (await SerializableRetry.RunAsync(Db.Data, tx => NaiveBuy(tx, buyer))).Value;
        }

        await using var tx = await Tx.BeginAsync(Db.Data);
        try
        {
            var bought = strategy switch
            {
                Strategy.CheckConstraint => await ConstrainedBuy(tx, buyer),
                Strategy.UniqueSeat => await NumberedBuy(tx, buyer, seat),
                _ => await NaiveBuy(tx, buyer, SeatsLeft + " FOR UPDATE"),
            };
            await tx.CommitAsync();
            return bought;
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }
}
