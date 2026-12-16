using Lab.Banking;
using Lab.CardNetwork;
using Lab.Ledger.Application;
using Lab.Ledger.Contracts;
using Lab.Ledger.Domain;
using Lab.SharedKernel;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using LedgerServices = Lab.Ledger.Application.ServiceCollectionExtensions;

namespace Lab.Ledger.IntegrationTests;

/// <summary>
/// Every money route of the ledger that crosses a named <see cref="LedgerFaultPoint"/>, and the hold expiry worker, stopped at each point
/// against EventStoreDB and Postgres while a rival request on the same money runs in another process. A crash never comes back and the
/// same request, with the same Idempotency-Key, reaches a fresh process after the lease; a pause lets the rival finish first and then
/// resumes. Either way the caller must get the answer the request would have given had it never stopped, the same bytes on every repeat,
/// and the book and the streams must end up telling the same story: every journal explained by exactly one event, every event by exactly
/// one journal, every stored balance equal to its postings.
/// </summary>
public sealed partial class LedgerFaultPointTests
{
    /// <summary>
    /// What a case runs once its setup is in the book. The victim is what the fault stops; the rival races it on the same money from
    /// another process. <see cref="Expect"/> lists the answers each of them gives, in the order a caller sees them, and the last one
    /// stands for every repeat after it.
    /// </summary>
    private sealed record Race(
        Func<Process, Task<Answer>> Victim,
        Func<Process, Task<Answer>> Rival,
        Func<LedgerFaultPoint, Expect> Expect,
        string? Resource = null,
        string? Key = null,
        TimeSpan VictimAt = default,
        TimeSpan RestartAt = default,
        Func<LedgerFaultPoint, int>? Skip = null)
    {
        public static Race Between(Call victim, Call rival, Func<LedgerFaultPoint, Expect> expect) =>
            new(Http(victim), Http(rival), expect, victim.Resource, victim.Key);
    }

    private sealed record Expect(string[] Victim, string[] Rival);

    private static readonly LedgerFaultPoint[] WritePath = [LedgerFaultPoint.AfterJournalPost, LedgerFaultPoint.BeforeEventAppend, LedgerFaultPoint.AfterEventAppend];

    /// <summary>
    /// Past the one day term of the deposit the redemption across maturity opens, so its retry would be mature if it were decided again,
    /// and well inside the 30 days a completed key keeps its answer, so every repeat is still a replay.
    /// </summary>
    private static readonly TimeSpan AfterTheTerm = TimeSpan.FromDays(2);

    private static bool EventLanded(LedgerFaultPoint point) => point == LedgerFaultPoint.AfterEventAppend;

    /// <summary>
    /// An advance of a funded deposit appends nothing in its first step, and an opening appends its first event before it posts anything,
    /// so the stop around an event skips that first visit and lands on the step that moves money: the activation, or the lock.
    /// </summary>
    private static int AtTheSecondStep(LedgerFaultPoint point) => point == LedgerFaultPoint.AfterJournalPost ? 0 : 1;

    /// <summary>
    /// Every command, the setup it needs, the rival that competes with it for the same money and the exact answers both get at each point.
    /// Capture and reverse also leave a second authorization on the same hold account, so a close that wrongly moves money twice is not
    /// stopped by the hold running dry. One redemption, of a deposit with a one day term, starts before maturity and is retried two days later, with an advance that moves nothing
    /// as its rival, so the retry must record the early release already in the book instead of deciding again from the clock. An
    /// advance and a cancellation of a funded deposit race in both directions for the one outcome reference, and an opening races a
    /// cancellation of the deposit it is still funding. A refusal is not kept by the key: its repeat is judged against the state it finds, which is why some
    /// refusals name a different reason the second time and none of them ever turns the first answer of a winner around.
    /// </summary>
    private static readonly Dictionary<string, (LedgerFaultPoint[] Points, Func<Process, Book, Task<Race>> Arrange)> Commands = new()
    {
        ["authorizeCard"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            return Race.Between(b.Authorization(60_00), b.Authorization(60_00), _ => new(["201 Authorized"], ["422 ledger.insufficient_funds"]));
        }),
        ["captureCard"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var payment = await MustAsync(p, b.Authorization(40_00));
            await MustAsync(p, b.Authorization(40_00));
            return Race.Between(b.Capture(payment, 25_00), b.Step(payment, "reverse"), point => EventLanded(point)
                ? new(["200 Captured"], ["409 card.wrong_state"])
                : new(["200 Captured"], ["409 card.already_closed", "409 card.wrong_state"]));
        }),
        ["reverseCard"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var payment = await MustAsync(p, b.Authorization(40_00));
            await MustAsync(p, b.Authorization(40_00));
            return Race.Between(b.Step(payment, "reverse"), b.Capture(payment, 25_00), point => EventLanded(point)
                ? new(["200 Reversed"], ["409 card.wrong_state"])
                : new(["200 Reversed"], ["409 card.already_closed", "409 card.wrong_state"]));
        }),
        ["settleCard"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var payment = await MustAsync(p, b.Authorization(40_00));
            await MustAsync(p, b.Capture(payment, 25_00));
            return Race.Between(b.Step(payment, "settle", staff: true), b.Step(payment, "refund", staff: true), point => EventLanded(point)
                ? new(["200 Settled"], ["409 card.wrong_state"])
                : new(["200 Settled"], ["422 ledger.insufficient_funds", "409 card.wrong_state"]));
        }),
        ["refundCard"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var payment = await MustAsync(p, b.Authorization(40_00));
            await MustAsync(p, b.Capture(payment, 25_00));
            return Race.Between(b.Step(payment, "refund", staff: true), b.Step(payment, "settle", staff: true), point => EventLanded(point)
                ? new(["200 Refunded"], ["409 card.wrong_state"])
                : new(["200 Refunded"], ["422 ledger.insufficient_funds", "409 card.wrong_state"]));
        }),
        ["placeFundHold"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            return Race.Between(b.Placement(60_00), b.Placement(60_00), _ => new(["201 Active"], ["422 ledger.insufficient_funds"]));
        }),
        ["captureFundHold"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var hold = await MustAsync(p, b.Placement(40_00));
            return Race.Between(b.Capture(hold, 25_00), b.Step(hold, "release"), point => EventLanded(point)
                ? new(["200 Captured"], ["409 fund_hold.wrong_state"])
                : new(["200 Captured"], ["409 fund_hold.already_closed", "409 fund_hold.wrong_state"]));
        }),
        ["releaseFundHold"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var hold = await MustAsync(p, b.Placement(40_00));
            return Race.Between(b.Step(hold, "release"), b.Capture(hold, 25_00), point => EventLanded(point)
                ? new(["200 Released"], ["409 fund_hold.wrong_state"])
                : new(["200 Released"], ["409 fund_hold.already_closed", "409 fund_hold.wrong_state"]));
        }),
        ["expireFundHold"] = ([LedgerFaultPoint.ExpiryBeforeClose, .. WritePath], async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var hold = await MustAsync(p, b.Placement(40_00));
            var due = await b.DueAsync(p, hold);
            return new(
                process => ExpireAsync(process, due),
                Http(b.Capture(hold, 25_00)),
                point => point switch
                {
                    LedgerFaultPoint.ExpiryBeforeClose => new([FundHoldOutcomes.Captured], ["200 Captured"]),
                    LedgerFaultPoint.AfterEventAppend => new([FundHoldOutcomes.Expired], ["422 fund_hold.expired"]),
                    _ => new([FundHoldOutcomes.Expired], ["409 fund_hold.already_closed", "422 fund_hold.expired"]),
                },
                VictimAt: PastDue,
                RestartAt: PastDue);
        }),
        ["openDeposit"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            return Race.Between(b.Opening(1_000_00), b.Opening(1_000_00), point => point == LedgerFaultPoint.AfterJournalPost
                ? new(["201 Active"], ["422 ledger.insufficient_funds", "422 deposit.cancelled"])
                : new(["422 ledger.insufficient_funds", "422 deposit.cancelled"], ["201 Active"]));
        }),
        ["advanceDeposit"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 1);
            return Race.Between(b.Step(deposit, "advance"), b.Step(deposit, "advance"), _ => new(["200 Active"], ["200 Active"]));
        }),
        ["redeemDeposit"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await MustAsync(p, b.Opening(1_000_00));
            return Race.Between(b.Step(deposit, "redeem"), b.Step(deposit, "redeem"), point => EventLanded(point)
                ? new(["200 Redeemed"], ["409 deposit.wrong_state"])
                : new(["200 Redeemed"], ["200 Redeemed"]));
        }),
        ["redeemDepositAcrossMaturity"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await MustAsync(p, b.Opening(1_000_00, termDays: 1));
            return Race.Between(b.Step(deposit, "redeem"), b.Step(deposit, "advance"), point => EventLanded(point)
                ? new(["200 Redeemed"], ["200 Redeemed"])
                : new(["200 Redeemed"], ["200 Active"])) with { RestartAt = AfterTheTerm };
        }),
        ["cancelDeposit"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 2);
            return Race.Between(b.Step(deposit, "cancel"), b.Step(deposit, "cancel"), point => EventLanded(point)
                ? new(["200 Cancelled"], ["409 deposit.wrong_state"])
                : new(["200 Cancelled"], ["200 Cancelled"]));
        }),
        ["advanceVersusCancel"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 2);
            return Race.Between(b.Step(deposit, "advance"), b.Step(deposit, "cancel"), _ => new(["200 Active"], ["409 deposit.wrong_state"]))
                with { Skip = AtTheSecondStep };
        }),
        ["cancelVersusAdvance"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 2);
            return Race.Between(b.Step(deposit, "cancel"), b.Step(deposit, "advance"), _ => new(["200 Cancelled"], ["200 Cancelled"]));
        }),
        ["openVersusCancel"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var opening = b.Opening(1_000_00);
            return Race.Between(opening, b.Step(opening.Resource, "cancel"), _ => new(["422 deposit.cancelled"], ["200 Cancelled"]))
                with { Skip = AtTheSecondStep };
        }),
        ["cancelUnfundedDeposit"] = ([LedgerFaultPoint.BeforeEventAppend, LedgerFaultPoint.AfterEventAppend], async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 1);
            return Race.Between(b.Step(deposit, "cancel"), b.Step(deposit, "cancel"), point => EventLanded(point)
                ? new(["200 Cancelled"], ["409 deposit.wrong_state"])
                : new(["409 deposit.wrong_state"], ["200 Cancelled"]));
        }),
        ["requestPayout"] = (WritePath, async (p, b) =>
        {
            await b.FundAsync(p, 300_00);
            return Race.Between(b.PayoutRequest(200_00), b.PayoutRequest(200_00), _ => new(["201 Submitted"], ["422 ledger.insufficient_funds"]));
        }),
        ["advancePayout"] = ([LedgerFaultPoint.BeforeEventAppend, LedgerFaultPoint.AfterEventAppend], async (p, b) =>
        {
            await b.FundAsync(p, 300_00);
            b.Bank.Open = false;
            var payout = await MustAsync(p, b.PayoutRequest(200_00));
            b.Bank.Open = true;
            return Race.Between(b.Step(payout, "advance"), b.Step(payout, "advance"), _ => new(["200 Submitted"], ["200 Submitted"]));
        }),
    };

    public static TheoryData<string, LedgerFaultPoint, FaultMode> Matrix()
    {
        var data = new TheoryData<string, LedgerFaultPoint, FaultMode>();
        foreach (var (command, (points, _)) in Commands)
        {
            foreach (var point in points)
            {
                data.Add(command, point, FaultMode.Crash);
                data.Add(command, point, FaultMode.Pause);
            }
        }

        return data;
    }

    private static async Task<Answer> ExpireAsync(Process process, FundHoldDue due)
    {
        await using var scope = process.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<FundHoldExpiry>().ProcessAsync(due, default);
        return new Answer(0, null, null, [], false, outcome ?? "pending");
    }

    private static string[] Repeating(string[] answers, int count) => [.. Enumerable.Range(0, count).Select(i => answers[Math.Min(i, answers.Length - 1)])];

    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(Matrix))]
    public async Task A_money_command_stopped_at_a_fault_point_while_a_rival_runs_answers_as_if_it_never_stopped_and_moves_the_money_once(
        string command, LedgerFaultPoint point, FaultMode mode)
    {
        var book = new Book();
        await using var others = Start(book);
        var race = await Commands[command].Arrange(others, book);
        var expected = race.Expect(point);
        var victim = new List<Answer>();
        var rival = new List<Answer>();

        using var fault = new ScriptedFault(point, mode, race.Skip?.Invoke(point) ?? 0);
        var stopped = Start(book, race.VictimAt, fault);
        await using var restarted = Start(book, race.RestartAt + PastLease);
        try
        {
            var first = Task.Run(() => race.Victim(stopped));
            (await Task.WhenAny(fault.Reached.Task, first).WaitAsync(Patience)).ShouldBe(fault.Reached.Task, $"{command} answered without reaching {point}");

            rival.Add(await race.Rival(others).WaitAsync(Patience));
            if (mode == FaultMode.Pause)
            {
                fault.Resume.SetResult();
                victim.Add(await first.WaitAsync(Patience));
            }

            victim.Add(await race.Victim(restarted).WaitAsync(Patience));
            victim.Add(await race.Victim(restarted).WaitAsync(Patience));
            rival.Add(await race.Rival(restarted).WaitAsync(Patience));

            await fault.BuryAsync();
            if (mode == FaultMode.Crash)
            {
                (await LateAsync(first).WaitAsync(Patience)).ShouldNotBeInRange(200, 299, "the process that died answered after all");
            }
        }
        finally
        {
            await fault.BuryAsync();
            await stopped.DisposeAsync();
        }

        victim.Add(await race.Victim(restarted).WaitAsync(Patience));

        var context = $"victim answered [{string.Join(", ", victim)}], rival answered [{string.Join(", ", rival)}]";
        victim.Select(a => a.ToString()).ShouldBe(Repeating(expected.Victim, victim.Count), context);
        rival.Select(a => a.ToString()).ShouldBe(Repeating(expected.Rival, rival.Count), context);
        await AssertOneAnswerAsync(restarted, book, race, victim);
        await AssertBookAndStreamsAgreeAsync(restarted.Services, book);
    }

    /// <summary>
    /// A success is one answer for good: every later answer is the same status, Location, content type and bytes, marked as a replay, the
    /// key holds exactly those bytes, and they are the resource as it stands in the store. A request that was refused leaves a key that
    /// never completed.
    /// </summary>
    private static async Task AssertOneAnswerAsync(Process process, Book book, Race race, List<Answer> victim)
    {
        if (race.Key is null)
        {
            return;
        }

        var key = await KeyOf(process.Services, race.Key);
        var answered = victim.SkipWhile(a => !a.Succeeded).ToList();
        if (answered.Count == 0)
        {
            key?.Status.ShouldNotBe("completed");
            return;
        }

        var original = answered[0];
        original.Replayed.ShouldBeFalse();
        foreach (var repeat in answered.Skip(1))
        {
            repeat.Status.ShouldBe(original.Status);
            repeat.Location.ShouldBe(original.Location);
            repeat.ContentType.ShouldBe(original.ContentType);
            repeat.Body.ShouldBe(original.Body);
            repeat.Replayed.ShouldBeTrue();
        }

        original.Location.ShouldBe(original.Status == 201 ? race.Resource : null);
        original.Body.ShouldBe((await book.ViewAsync(process, race.Resource!)).Body);
        key.ShouldNotBeNull();
        key.Status.ShouldBe("completed");
        key.Body.ShouldBe(original.Body);
        foreach (var reference in key.Journals)
        {
            (await CountOf(process.Services, reference)).ShouldBe(1);
        }
    }

    public static TheoryData<string, string> ClosesThatDie() => new() { { "capture", "Captured" }, { "reverse", "Reversed" } };

    /// <summary>
    /// The close that wins the book and dies before its event leaves a payment whose money moved and whose stream still says Authorized.
    /// The close it beat is the one that finds out: the book refuses its lines, and before it answers it records the event the journal
    /// already in the book stands for. The winner is never retried here, so nothing else could have written that event.
    /// </summary>
    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(ClosesThatDie))]
    public async Task A_close_that_died_after_its_journal_is_recorded_from_the_book_by_the_close_it_beat(string winner, string recorded)
    {
        var book = new Book();
        await using var others = Start(book);
        await book.FundAsync(others, 100_00);
        var payment = await MustAsync(others, book.Authorization(40_00));
        var capture = book.Capture(payment, 25_00);
        var reverse = book.Step(payment, "reverse");
        var (wins, loses) = winner == "capture" ? (capture, reverse) : (reverse, capture);

        using var fault = new ScriptedFault(LedgerFaultPoint.AfterJournalPost, FaultMode.Crash);
        var dying = Start(book, fault: fault);
        try
        {
            var lost = Task.Run(() => SendAsync(dying.Client, wins.Request));
            await fault.Reached.Task.WaitAsync(Patience);
            (await book.ViewAsync(others, payment)).What.ShouldBe("Authorized");

            var refused = await SendAsync(others.Client, loses.Request);

            refused.ToString().ShouldBe("409 card.already_closed");
            lost.IsCompleted.ShouldBeFalse();
            (await book.ViewAsync(others, payment)).What.ShouldBe(recorded);
            (await Events(others.Services, LedgerServices.CardCategory, book.Payments[0])).Select(e => e.GetType().Name)
                .ShouldBe([nameof(CardAuthorized), winner == "capture" ? nameof(CardCaptured) : nameof(CardReversed)]);
            await AssertBookAndStreamsAgreeAsync(others.Services, book);
        }
        finally
        {
            await fault.BuryAsync();
            await dying.DisposeAsync();
        }
    }

    /// <summary>
    /// The answer of a keyed step is the resource as that step left it. A capture that died after its event is retried only after another
    /// request settled the payment: the retry still answers Captured, the bytes the capture would have answered, and the same key with a
    /// different amount is refused as a different request.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_capture_that_died_after_its_event_still_answers_with_the_capture_when_the_payment_settled_before_the_retry()
    {
        var book = new Book();
        await using var others = Start(book);
        await book.FundAsync(others, 100_00);
        var payment = await MustAsync(others, book.Authorization(40_00));
        var capture = book.Capture(payment, 25_00);
        Answer retried;
        Answer replayed;

        using var fault = new ScriptedFault(LedgerFaultPoint.AfterEventAppend, FaultMode.Crash);
        var dying = Start(book, fault: fault);
        await using var restarted = Start(book, PastLease);
        try
        {
            var lost = Task.Run(() => SendAsync(dying.Client, capture.Request));
            await fault.Reached.Task.WaitAsync(Patience);
            await MustAsync(others, book.Step(payment, "settle", staff: true));

            retried = await SendAsync(restarted.Client, capture.Request);
            replayed = await SendAsync(restarted.Client, capture.Request);
        }
        finally
        {
            await fault.BuryAsync();
            await dying.DisposeAsync();
        }

        retried.ToString().ShouldBe("200 Captured");
        retried.Replayed.ShouldBeFalse();
        System.Text.Json.JsonSerializer.Deserialize<CardPaymentResponse>(retried.Body, System.Text.Json.JsonSerializerOptions.Web)
            .ShouldBe(new CardPaymentResponse(book.Payments[0], book.Customer, Tenant, Ccy, 40_00, 25_00, book.Merchant, "Captured"));
        replayed.Body.ShouldBe(retried.Body);
        replayed.Replayed.ShouldBeTrue();
        (await book.ViewAsync(restarted, payment)).What.ShouldBe("Settled");
        (await SendAsync(restarted.Client, Post($"{payment}/capture", Staff, new CaptureCardRequest(30_00), capture.Key))).ToString().ShouldBe("422 idempotency.key_reuse");
        await AssertBookAndStreamsAgreeAsync(restarted.Services, book);
    }

    /// <summary>
    /// A request that dies after event number <see cref="Events"/> of its own, what moves the resource on before anybody retries it, the
    /// answer the retry owes and the state a plain read shows by then.
    /// </summary>
    private sealed record Outlived(Call Request, int Events, Func<Process, Task> MovesOn, string Answer, string Now);

    private static async Task SettleByTheBankAsync(Process process, Book book, long amount)
    {
        var reference = book.Payouts[0].ToString("N");
        (await Send<ApplyBankEventCommand, Unit>(process.Services, new(BankEventTypes.Settled, reference, $"tr-{reference}", amount, Ccy, NewKey()))).ShouldBe(Ok);
    }

    private static readonly Dictionary<string, Func<Process, Book, Task<Outlived>>> Outliving = new()
    {
        ["authorizeCard"] = async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var authorize = b.Authorization(40_00);
            return new(authorize, 1, o => MustAsync(o, b.Step(authorize.Resource, "reverse")), "201 Authorized", "Reversed");
        },
        ["placeFundHold"] = async (p, b) =>
        {
            await b.FundAsync(p, 100_00);
            var place = b.Placement(40_00);
            return new(place, 1, o => MustAsync(o, b.Step(place.Resource, "release")), "201 Active", "Released");
        },
        ["openDeposit"] = async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var open = b.Opening(1_000_00);
            return new(open, 3, o => MustAsync(o, b.Step(open.Resource, "redeem")), "201 Active", "Redeemed");
        },
        ["advanceDeposit"] = async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var deposit = await b.StuckDepositAsync(events: 1);
            return new(b.Step(deposit, "advance"), 2, o => MustAsync(o, b.Step(deposit, "redeem")), "200 Active", "Redeemed");
        },
        ["requestPayout"] = async (p, b) =>
        {
            await b.FundAsync(p, 300_00);
            return new(b.PayoutRequest(200_00), 2, o => SettleByTheBankAsync(o, b, 200_00), "201 Submitted", "Settled");
        },
        ["advancePayout"] = async (p, b) =>
        {
            await b.FundAsync(p, 300_00);
            b.Bank.Open = false;
            var payout = await MustAsync(p, b.PayoutRequest(200_00));
            b.Bank.Open = true;
            return new(b.Step(payout, "advance"), 1, o => SettleByTheBankAsync(o, b, 200_00), "200 Submitted", "Settled");
        },
    };

    public static TheoryData<string> RequestsTheirResourceOutlives() => [.. Outliving.Keys];

    /// <summary>
    /// The same rule on every route whose resource can still move after the request: opening, authorizing, placing, advancing and
    /// requesting. The request dies after its last event, another request or the bank moves the resource on, and the retry still answers
    /// with the resource as the request left it, then replays those bytes.
    /// </summary>
    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(RequestsTheirResourceOutlives))]
    public async Task A_request_that_died_after_its_last_event_answers_with_the_resource_as_it_left_it_whatever_happened_since(string command)
    {
        var book = new Book();
        await using var others = Start(book);
        await AssertRetryAnswersAsync(book, others, await Outliving[command](others, book));
    }

    private static readonly Dictionary<string, Func<Process, Book, Task<Outlived>>> FinishedByAnother = new()
    {
        ["openDeposit"] = async (p, b) =>
        {
            await b.FundAsync(p, 1_500_00);
            var open = b.Opening(1_000_00);
            return new(open, 1, async o =>
            {
                await MustAsync(o, b.Step(open.Resource, "advance"));
                await MustAsync(o, b.Step(open.Resource, "redeem"));
            }, "201 Active", "Redeemed");
        },
        ["requestPayout"] = async (p, b) =>
        {
            await b.FundAsync(p, 300_00);
            var request = b.PayoutRequest(200_00);
            return new(request, 1, async o =>
            {
                await MustAsync(o, b.Step(request.Resource, "advance"));
                await SettleByTheBankAsync(o, b, 200_00);
            }, "201 Submitted", "Settled");
        },
    };

    public static TheoryData<string> RequestsAnotherRequestFinishes() => [.. FinishedByAnother.Keys];

    /// <summary>
    /// An opening and a payout request take several events. The request dies after the first one, another request's advance writes the
    /// rest, and the resource moves on again before the retry. The retry answers what the request would have answered had it run to its
    /// end: the deposit Active, the payout Submitted, not the half-done state its own last event left nor the state it finds.
    /// </summary>
    [RequiresInfraTheory(2113, 5432)]
    [MemberData(nameof(RequestsAnotherRequestFinishes))]
    public async Task A_request_that_died_after_its_first_event_and_was_finished_by_an_advance_answers_as_if_it_had_finished_itself(string command)
    {
        var book = new Book();
        await using var others = Start(book);
        await AssertRetryAnswersAsync(book, others, await FinishedByAnother[command](others, book));
    }

    private static async Task AssertRetryAnswersAsync(Book book, Process others, Outlived outlived)
    {
        Answer retried;
        Answer replayed;

        using var fault = new ScriptedFault(LedgerFaultPoint.AfterEventAppend, FaultMode.Crash, skip: outlived.Events - 1);
        var dying = Start(book, fault: fault);
        await using var restarted = Start(book, PastLease);
        try
        {
            var lost = Task.Run(() => SendAsync(dying.Client, outlived.Request.Request));
            await fault.Reached.Task.WaitAsync(Patience);
            await outlived.MovesOn(others);

            retried = await SendAsync(restarted.Client, outlived.Request.Request);
            replayed = await SendAsync(restarted.Client, outlived.Request.Request);
        }
        finally
        {
            await fault.BuryAsync();
            await dying.DisposeAsync();
        }

        retried.ToString().ShouldBe(outlived.Answer);
        retried.Replayed.ShouldBeFalse();
        replayed.Status.ShouldBe(retried.Status);
        replayed.Location.ShouldBe(retried.Location);
        replayed.Body.ShouldBe(retried.Body);
        replayed.Replayed.ShouldBeTrue();
        (await book.ViewAsync(restarted, outlived.Request.Resource)).What.ShouldBe(outlived.Now);
        await AssertBookAndStreamsAgreeAsync(restarted.Services, book);
    }

    /// <summary>
    /// A release posts its journal and dies, the hold comes due, and the expiry worker finds the money already back: it records the hold as
    /// expired over the release's own journal. The release's retry is not refused for that. Its key posted the journal that closed the hold,
    /// so it answers success, with the hold as the stream recorded it, and keeps answering those bytes.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_release_that_died_after_its_journal_and_was_recorded_as_an_expiry_by_the_worker_answers_its_retry_as_done()
    {
        var book = new Book();
        await using var others = Start(book);
        await book.FundAsync(others, 100_00);
        var hold = await MustAsync(others, book.Placement(40_00));
        var due = await book.DueAsync(others, hold);
        var release = book.Step(hold, "release");
        Answer retried;
        Answer replayed;

        using var fault = new ScriptedFault(LedgerFaultPoint.AfterJournalPost, FaultMode.Crash);
        var dying = Start(book, fault: fault);
        await using var later = Start(book, PastDue + PastLease);
        try
        {
            var lost = Task.Run(() => SendAsync(dying.Client, release.Request));
            await fault.Reached.Task.WaitAsync(Patience);
            (await ExpireAsync(later, due)).What.ShouldBe(FundHoldOutcomes.Expired);

            retried = await SendAsync(later.Client, release.Request);
            replayed = await SendAsync(later.Client, release.Request);
        }
        finally
        {
            await fault.BuryAsync();
            await dying.DisposeAsync();
        }

        retried.ToString().ShouldBe("200 Expired");
        retried.Replayed.ShouldBeFalse();
        retried.Body.ShouldBe((await book.ViewAsync(later, hold)).Body);
        replayed.Body.ShouldBe(retried.Body);
        replayed.Replayed.ShouldBeTrue();
        (await KeyOf(later.Services, release.Key))!.Journals.ShouldBe([Books.CloseReference(book.Holds[0])]);
        (await later.Services.GetRequiredService<IJournalStore>().BalanceAsync(AccountCode.Wallet(Tenant, book.Customer, Ccy), default)).ShouldBe(100_00);
        await AssertBookAndStreamsAgreeAsync(later.Services, book);
    }

    /// <summary>
    /// The deterministic version of the race the card suite could only hit by chance: the reverse posts its close and stops, the network's
    /// capture passes every check on a payment that is still Authorized, the book refuses its lines, the capture records the reversal the
    /// book already holds and the clearing becomes a card.unapplied item. The reverse then resumes and still answers success.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_network_capture_refused_by_the_book_after_passing_every_check_opens_card_unapplied()
    {
        var book = new Book();
        var token = "tok-" + Guid.NewGuid().ToString("N");
        var networkRef = "nr-" + Guid.NewGuid().ToString("N");
        Cards.Register(token, new CardHolder(Tenant, book.Customer));
        var paymentId = CardNetworkProcessor.PaymentIdFor(Tenant, networkRef);
        book.Payments.Add(paymentId);
        await using var network = Start(book);
        await book.FundAsync(network, 100_00);
        await using (var scope = network.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<CardNetworkProcessor>()
                .ApplyAsync(new NetworkAuthorization(networkRef, token, 40_00, Ccy, book.Merchant), default)).ShouldBe(NetworkOutcome.Applied);
        }

        using var fault = new ScriptedFault(LedgerFaultPoint.AfterJournalPost, FaultMode.Pause);
        await using var reverser = Start(book, fault: fault);
        var reverse = Task.Run(() => Send<ReverseCardCommand, Unit>(reverser.Services, new ReverseCardCommand(paymentId, NewKey())));
        await fault.Reached.Task.WaitAsync(Patience);

        NetworkOutcome clearing;
        await using (var scope = network.Services.CreateAsyncScope())
        {
            clearing = await scope.ServiceProvider.GetRequiredService<CardNetworkProcessor>()
                .ApplyAsync(Tenant, new NetworkClearing("clr-" + Guid.NewGuid().ToString("N"), networkRef, 25_00, Ccy), default);
        }

        fault.Resume.SetResult();

        clearing.ShouldBe(NetworkOutcome.Flagged);
        (await reverse.WaitAsync(Patience)).ShouldBe(Ok);
        var unapplied = await network.Services.GetRequiredService<IOpsStore>()
            .GetAsync(Tenant, OpsItem.IdFor(Tenant, NetworkOpsKinds.Unapplied, $"{networkRef}:clearing"), default);
        unapplied.ShouldNotBeNull();
        unapplied.Status.ShouldBe(OpsStatus.Open);
        unapplied.Detail.ShouldContain(CardErrors.AlreadyClosed.Code);
        (await Load<CardPayment>(network.Services, paymentId))!.Status.ShouldBe(CardPaymentStatus.Reversed);
        (await network.Services.GetRequiredService<IJournalStore>().BalanceAsync(AccountCode.Wallet(Tenant, book.Customer, Ccy), default)).ShouldBe(100_00);
        await AssertBookAndStreamsAgreeAsync(network.Services, book);
    }

    /// <summary>
    /// A payment closed in the book under the reference capture used before capture and reverse shared one, whose event never landed,
    /// is recorded from the book by the next command against EventStoreDB and Postgres: the reverse is refused, a later capture finds the
    /// payment already captured, and no second close is ever booked.
    /// </summary>
    [RequiresInfraFact(2113, 5432)]
    public async Task A_close_under_the_legacy_capture_reference_is_adopted_from_the_real_book_before_anything_else_can_close_the_payment()
    {
        var book = new Book();
        Guid id;
        await using (var setup = Start(book))
        {
            await book.FundAsync(setup, 100_00);
            await MustAsync(setup, book.Authorization(40_00));
            id = book.Payments[0];
            var payment = (await Load<CardPayment>(setup.Services, id))!;
            var current = Books.Capture(payment, 25_00, 0, book.Start).Value;
            var legacy = Journal.Create(Books.LegacyCardCloseReferences(id)[0], Tenant, Ccy, current.Memo, current.At, current.Postings).Value;
            (await setup.Services.GetRequiredService<IJournalStore>().PostAsync(legacy, default)).IsSuccess.ShouldBeTrue();
        }

        await using var restarted = Start(book);
        (await Send<ReverseCardCommand, Unit>(restarted.Services, new ReverseCardCommand(id, NewKey()))).ShouldBe(CardErrors.AlreadyClosed.Code);
        (await Send<CaptureCardCommand, Unit>(restarted.Services, new CaptureCardCommand(id, 25_00, NewKey()))).ShouldBe("card.wrong_state");

        var adopted = (await Load<CardPayment>(restarted.Services, id))!;
        adopted.Status.ShouldBe(CardPaymentStatus.Captured);
        adopted.Captured.ShouldBe(25_00);
        (await References(restarted.Services, id)).ShouldBe([$"card:{id}:authorize", $"card:{id}:capture"], ignoreOrder: true);
        (await restarted.Services.GetRequiredService<IJournalStore>().BalanceAsync(AccountCode.Wallet(Tenant, book.Customer, Ccy), default)).ShouldBe(75_00);
    }
}
