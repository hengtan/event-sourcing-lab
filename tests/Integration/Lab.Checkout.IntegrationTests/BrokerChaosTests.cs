using System.Collections.Concurrent;
using System.Diagnostics;
using Confluent.Kafka;
using Lab.Checkout.Contracts;
using Lab.Kafka;
using Lab.Messaging;
using Lab.Payments;
using Lab.PaymentsProcess;
using Lab.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit.Abstractions;
using static Lab.Checkout.IntegrationTests.CheckoutHarness;

namespace Lab.Checkout.IntegrationTests;

/// <summary>
/// Chaos on the money path of the checkout: the Kafka broker killed for a minute while orders keep arriving, and a Payments instance
/// frozen with SIGSTOP in the middle of a charge until the group gives its partitions away, then resumed as a zombie. Both runs end with
/// every order in one terminal state, every order charged exactly once, every outbox drained and the payments group back to zero lag.
/// </summary>
[Trait("Category", "BrokerChaos")]
public class BrokerChaosTests(ITestOutputHelper output)
{
    private const string Sku = "sku-chaos";
    private const int Stock = 100_000;
    private const decimal UnitPrice = 10m;
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WriteEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Settle = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Ten seconds of orders left unconsumed. A group that keeps up sits at a handful of messages behind; while the frozen member still
    /// holds its partitions, for the whole 45 s session timeout, its share of the orders piles up well past this.
    /// </summary>
    private static readonly long StalledLagFloor = (long)(TimeSpan.FromSeconds(10) / WriteEvery);

    /// <summary>The writer places about 240 orders a minute from one address, twice the default write limit per caller.</summary>
    private static readonly Dictionary<string, string?> Unthrottled = new()
    {
        ["RateLimit:Write:Permit"] = "100000",
        ["RateLimit:Global:Permit"] = "100000",
    };

    private sealed class RecordingGateway : IPaymentGateway
    {
        private readonly LimitPaymentGateway _inner = new(10_000m);

        public ConcurrentDictionary<Guid, int> Charges { get; } = new();

        public Task<GatewayResult> ChargeAsync(Guid orderId, Guid customerId, decimal amount, CancellationToken ct)
        {
            Charges.AddOrUpdate(orderId, 1, (_, n) => n + 1);
            return _inner.ChargeAsync(orderId, customerId, amount, ct);
        }
    }

    /// <summary>Places one order every <see cref="WriteEvery"/> until stopped. Every POST must still answer 202 while the broker is down.</summary>
    private sealed class ContinuousWriter(CheckoutHarness checkout) : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<Guid> _placed = new();
        private Task _running = Task.CompletedTask;

        public ConcurrentQueue<Guid> Placed => _placed;

        public void Start() => _running = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                _placed.Enqueue(await checkout.PlaceOrderAsync(Sku, quantity: 1, unitPrice: UnitPrice));
                try
                {
                    await Task.Delay(WriteEvery, _stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        });

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await _running;
        }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _running.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }

            _stop.Dispose();
        }
    }

    [RequiresBrokerChaosFact]
    public async Task Killing_the_broker_for_a_minute_under_continuous_orders_loses_nothing_charges_once_and_drains_the_outbox()
    {
        var gateway = new RecordingGateway();
        await using var checkout = await StartAsync(antifraud: false, paymentServices: services => Replace(services, gateway), extraConfig: Unthrottled);
        await checkout.SeedStockAsync(Sku, Stock);
        var warmup = await checkout.PlaceOrderAsync(Sku, 1, UnitPrice);
        await checkout.OrderInAsync(warmup, "Completed");

        using var writer = new ContinuousWriter(checkout);
        writer.Start();
        await Task.Delay(TimeSpan.FromSeconds(5));

        await Docker("kill", RequiresBrokerChaosFactAttribute.KafkaContainer);
        var down = Stopwatch.StartNew();
        var placedBeforeOutage = writer.Placed.Count;
        var worstDuringOutage = new OutboxBacklog(0, 0);
        TimeSpan killedFor;
        try
        {
            while (down.Elapsed < Outage)
            {
                var backlog = await checkout.OutboxBacklogAsync("orders");
                worstDuringOutage = new OutboxBacklog(
                    Math.Max(worstDuringOutage.Pending, backlog.Pending), Math.Max(worstDuringOutage.OldestAgeSeconds, backlog.OldestAgeSeconds));
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
        finally
        {
            killedFor = down.Elapsed;
            await Docker("start", RequiresBrokerChaosFactAttribute.KafkaContainer);
        }

        await BrokerAnswersAsync();
        var back = Stopwatch.StartNew();
        output.WriteLine($"outage: container killed for {killedFor.TotalSeconds:F1} s, broker answering again {down.Elapsed.TotalSeconds:F1} s after the kill");
        var placedDuringOutage = writer.Placed.Count - placedBeforeOutage;
        await Task.Delay(TimeSpan.FromSeconds(10));
        await writer.StopAsync();

        var orders = writer.Placed.Append(warmup).ToList();
        placedDuringOutage.ShouldBeGreaterThan(100, "the orders API must keep accepting orders while the broker is down");
        worstDuringOutage.OldestAgeSeconds.ShouldBeGreaterThan(45, "the orders outbox must have held events for most of the outage");

        await AllTerminalAsync(checkout, orders);
        var drained = await OutboxesDrainedAsync(checkout);
        await LagReturnsToZeroAsync(checkout);
        var drainSeconds = back.Elapsed.TotalSeconds;
        await AssertChargedOnceAndCompletedAsync(checkout, orders, order => gateway.Charges.GetValueOrDefault(order));

        output.WriteLine($"outage: {orders.Count} orders, {placedDuringOutage} of them accepted with 202 while the broker was down");
        output.WriteLine($"outage: orders outbox peaked at {worstDuringOutage.Pending} pending rows, oldest {worstDuringOutage.OldestAgeSeconds:F0} s");
        output.WriteLine($"outage: every order terminal and every outbox empty {drainSeconds:F1} s after the broker answered ({drained})");
    }

    [RequiresBrokerChaosFact]
    public async Task A_payments_instance_frozen_mid_charge_and_resumed_as_a_zombie_never_charges_an_order_twice()
    {
        var healthy = new RecordingGateway();
        await using var checkout = await StartAsync(antifraud: false, paymentServices: services => Replace(services, healthy), extraConfig: Unthrottled);
        await checkout.SeedStockAsync(Sku, Stock);
        var warmup = await checkout.PlaceOrderAsync(Sku, 1, UnitPrice);
        await checkout.OrderInAsync(warmup, "Completed");

        using var zombie = new ZombiePayments(checkout);
        using var writer = new ContinuousWriter(checkout);
        writer.Start();

        var inFlight = await zombie.FirstChargeAsync.WaitAsync(TimeSpan.FromSeconds(120));
        zombie.Signal("STOP");
        var frozen = Stopwatch.StartNew();
        output.WriteLine($"zombie: frozen with SIGSTOP inside the inbox transaction of order {inFlight}");

        var lag = new List<long>();
        var waited = false;
        while (!waited && frozen.Elapsed < TimeSpan.FromSeconds(150))
        {
            lag.Add(PaymentsLag(checkout));
            waited = await checkout.CountAsync(
                "payments", "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        waited.ShouldBeTrue("the healthy instance must take the frozen instance's partitions and reach its in-flight message");
        output.WriteLine($"zombie: the healthy instance waited on the zombie's inbox row {frozen.Elapsed.TotalSeconds:F1} s after SIGSTOP");
        zombie.Signal("CONT");
        await Task.Delay(TimeSpan.FromSeconds(10));
        await writer.StopAsync();

        var orders = writer.Placed.Append(warmup).ToList();
        await AllTerminalAsync(checkout, orders);
        var drained = await OutboxesDrainedAsync(checkout);
        await LagReturnsToZeroAsync(checkout);
        zombie.Charges.GetValueOrDefault(inFlight).ShouldBe(1);
        healthy.Charges.GetValueOrDefault(inFlight).ShouldBe(0, "the healthy instance must find the zombie's inbox row and skip the charge");
        await AssertChargedOnceAndCompletedAsync(
            checkout, orders, order => healthy.Charges.GetValueOrDefault(order) + zombie.Charges.GetValueOrDefault(order));
        lag.Max().ShouldBeGreaterThan(
            StalledLagFloor, "the payments group must fall well behind while the zombie holds its partitions, not just by the normal flow");

        output.WriteLine($"zombie: {orders.Count} orders; zombie charged {zombie.Charges.Values.Sum()}, healthy instance {healthy.Charges.Values.Sum()}");
        output.WriteLine($"zombie: payments lag peaked at {lag.Max()} on {checkout.Prefix}inventory.events and returned to 0; {drained}");
    }

    private static void Replace(IServiceCollection services, IPaymentGateway gateway)
    {
        services.RemoveAll<IPaymentGateway>();
        services.AddSingleton(gateway);
    }

    private static async Task AllTerminalAsync(CheckoutHarness checkout, List<Guid> orders)
    {
        var pending = orders.ToHashSet();
        var deadline = Stopwatch.StartNew();
        while (pending.Count > 0 && deadline.Elapsed < Settle)
        {
            foreach (var id in pending.ToList())
            {
                if (await GetOrNullAsync<OrderResponse>(checkout.Orders, $"/orders/{id}") is { Status: "Completed" or "Cancelled" })
                {
                    pending.Remove(id);
                }
            }

            if (pending.Count > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }

        pending.ShouldBeEmpty($"{pending.Count} of {orders.Count} orders never reached a terminal state");
    }

    private static async Task<string> OutboxesDrainedAsync(CheckoutHarness checkout)
    {
        var services = ServiceNames.Where(s => s != "antifraud").ToList();
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var backlogs = new Dictionary<string, long>();
            foreach (var service in services)
            {
                backlogs[service] = (await checkout.OutboxBacklogAsync(service)).Pending;
            }

            var report = string.Join(", ", backlogs.Select(b => $"{b.Key}={b.Value}"));
            if (backlogs.Values.All(p => p == 0))
            {
                return "outbox pending " + report;
            }

            deadline.Elapsed.ShouldBeLessThan(Settle, "outboxes still pending: " + report);
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    private static async Task LagReturnsToZeroAsync(CheckoutHarness checkout) =>
        await Eventually.Satisfies(() => Task.FromResult(PaymentsLag(checkout)), lag => lag == 0, TimeSpan.FromSeconds(90));

    private static long PaymentsLag(CheckoutHarness checkout)
    {
        try
        {
            using var reader = new KafkaLagReader(RequiresInfraFactAttribute.KafkaBootstrap, checkout.Prefix + "payments");
            return reader.Read([checkout.Prefix + CheckoutTopics.Inventory], TimeSpan.FromSeconds(5)).Sum(p => p.Lag);
        }
        catch (KafkaException)
        {
            return -1;
        }
    }

    private static async Task AssertChargedOnceAndCompletedAsync(CheckoutHarness checkout, List<Guid> orders, Func<Guid, int> charges)
    {
        foreach (var id in orders)
        {
            (await GetOrNullAsync<OrderResponse>(checkout.Orders, $"/orders/{id}"))!.Status.ShouldBe("Completed");
            charges(id).ShouldBe(1, $"order {id} must reach the gateway exactly once");
            (await GetOrNullAsync<PaymentResponse>(checkout.Payments, $"/payments/{id}"))!.Status.ShouldBe("Approved");
            (await GetOrNullAsync<InvoiceResponse>(checkout.Invoices, $"/invoices/{id}"))!.Amount.ShouldBe(UnitPrice);
        }

        (await checkout.CountAsync("payments", "SELECT count(*) FROM payments")).ShouldBe(orders.Count);
        (await checkout.CountAsync("invoices", "SELECT count(*) FROM invoices")).ShouldBe(orders.Count);
        (await checkout.CountAsync("inventory", "SELECT count(*) FROM reservations")).ShouldBe(orders.Count);
        (await checkout.StockAsync(Sku)).ShouldBe(Stock - orders.Count);
    }

    private static async Task Docker(string verb, string container)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(verb);
        start.ArgumentList.Add(container);
        using var docker = Process.Start(start) ?? throw new InvalidOperationException("could not run docker");
        var error = await docker.StandardError.ReadToEndAsync();
        await docker.WaitForExitAsync();
        docker.ExitCode.ShouldBe(0, $"docker {verb} {container} failed: {error}");
    }

    private static async Task BrokerAnswersAsync()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = RequiresInfraFactAttribute.KafkaBootstrap }).Build();
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (admin.GetMetadata(TimeSpan.FromSeconds(2)).Brokers.Count > 0)
                {
                    return;
                }
            }
            catch (KafkaException) when (deadline.Elapsed < TimeSpan.FromMinutes(2))
            {
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// A second Payments instance in its own process, in the same consumer group and on the same database as the one in the test process.
    /// Its gateway announces every charge on stdout and holds the first, which is where the test freezes it.
    /// </summary>
    private sealed class ZombiePayments : IDisposable
    {
        private readonly Process _process;
        private readonly TaskCompletionSource<Guid> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ZombiePayments(CheckoutHarness checkout)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "Lab.PaymentsProcess.dll");
            File.Exists(dll).ShouldBeTrue($"the zombie Payments instance was not built next to the tests: {dll}");
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(dll);
            foreach (var argument in checkout.ArgumentsFor("payments"))
            {
                start.ArgumentList.Add(argument);
            }

            start.ArgumentList.Add("--urls=http://127.0.0.1:0");
            start.ArgumentList.Add("--Logging:LogLevel:Default=Warning");
            start.Environment[AnnouncingGateway.HoldVariable] = "10000";
            _process = Process.Start(start) ?? throw new InvalidOperationException("could not start the zombie Payments instance");
            _process.OutputDataReceived += (_, e) => Read(e.Data);
            _process.ErrorDataReceived += (_, _) => { };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public ConcurrentDictionary<Guid, int> Charges { get; } = new();

        public Task<Guid> FirstChargeAsync => _first.Task;

        public void Signal(string signal)
        {
            using var kill = Process.Start("kill", $"-{signal} {_process.Id}");
            kill.WaitForExit();
            kill.ExitCode.ShouldBe(0, $"kill -{signal} {_process.Id} failed");
        }

        private void Read(string? line)
        {
            if (line is null || !line.StartsWith(AnnouncingGateway.Charging, StringComparison.Ordinal))
            {
                return;
            }

            var order = Guid.Parse(line[AnnouncingGateway.Charging.Length..]);
            Charges.AddOrUpdate(order, 1, (_, n) => n + 1);
            _first.TrySetResult(order);
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }

            _process.Dispose();
        }
    }
}
