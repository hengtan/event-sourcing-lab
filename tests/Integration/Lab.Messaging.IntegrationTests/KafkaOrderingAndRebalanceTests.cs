using System.Diagnostics;
using Confluent.Kafka;
using Lab.Kafka;
using Lab.KafkaConsumerProcess;
using Lab.Postgres;
using Lab.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lab.Messaging.IntegrationTests;

/// <summary>
/// Per-account ordering end to end: Postgres outbox, the polling relay, a multi-partition Kafka topic and the transactional inbox,
/// first with a stable group and then while members join, leave cleanly and are killed without leaving.
/// </summary>
public class KafkaOrderingAndRebalanceTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string Bootstrap = RequiresInfraFactAttribute.KafkaBootstrap;
    private const int Partitions = KafkaTopicSettings.DefaultPartitions;
    private static readonly TimeSpan OrphanWindow = TimeSpan.FromSeconds(10);

    private readonly string _prefix = "lab.test.order." + Guid.NewGuid().ToString("N")[..8] + ".";
    private readonly List<Process> _children = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var child in _children.Where(c => !c.HasExited))
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }

        await KafkaTopics.DeleteByPrefixAsync(Bootstrap, _prefix);
    }

    private sealed record Rig(PgSchema Pg, KafkaBroker Broker, string Topic, string Group);

    private async Task<Rig> NewRigAsync()
    {
        var pg = await PgSchema.CreateAsync();
        await using (var ddl = pg.DataSource.CreateCommand(AccountEffects.Ddl))
        {
            await ddl.ExecuteNonQueryAsync();
        }

        var topic = _prefix + Guid.NewGuid().ToString("N")[..6];
        var broker = new KafkaBroker(Bootstrap, partitions: Partitions);
        await broker.EnsureAsync(new BrokerTopology([topic], []), default);
        (await KafkaTopics.PartitionCountAsync(Bootstrap, topic, Partitions)).ShouldBe(Partitions);
        return new Rig(pg, broker, topic, "g-" + Guid.NewGuid().ToString("N")[..8]);
    }

    private static KafkaConsumerHost Host(Rig rig, string instance, TimeSpan pace) =>
        (KafkaConsumerHost)rig.Broker.CreateConsumer(
            new ConsumerOptions([rig.Topic], rig.Group, 3, TimeSpan.FromMilliseconds(100)), AccountEffects.Handler(rig.Pg.DataSource, instance, pace));

    private static async Task<IReadOnlyList<Guid>> StageThroughOutboxAsync(Rig rig, int accounts, int revisions)
    {
        var outbox = new PostgresOutboxStore(rig.Pg.DataSource, TimeProvider.System);
        var unitOfWork = new PostgresUnitOfWork(rig.Pg.DataSource);
        var ids = Enumerable.Range(0, accounts).Select(_ => Guid.NewGuid()).ToArray();
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (account, ct) =>
        {
            var revision = 1;
            while (revision <= revisions)
            {
                var first = revision;
                var count = Math.Min(1 + (first % 3), revisions - first + 1);
                await unitOfWork.ExecuteAsync(async (_, token) =>
                {
                    for (var r = first; r < first + count; r++)
                    {
                        await outbox.EmitAsync(TimeProvider.System, AccountEffects.EventType, new AccountChanged(account, r), account.ToString(), token);
                    }
                }, ct);
                revision += count;
            }
        });
        return ids;
    }

    private static OutboxRelayService Relay(Rig rig) =>
        new(
            new OutboxProcessor(new PostgresOutboxStore(rig.Pg.DataSource, TimeProvider.System), new BrokerPublisher(rig.Broker, rig.Topic)),
            OutboxRelayOptions.Default,
            NullLogger<OutboxRelayService>.Instance);

    private static async Task<long> PendingAsync(Rig rig) =>
        (await new PostgresOutboxStore(rig.Pg.DataSource, TimeProvider.System).GetBacklogAsync(default)).Pending;

    private static async Task<long> ScalarAsync(Rig rig, string sql, Guid? id = null)
    {
        await using var command = rig.Pg.DataSource.CreateCommand(sql);
        if (id is { } value)
        {
            command.Parameters.AddWithValue("id", value);
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static Task<long> AppliedAsync(Rig rig) => ScalarAsync(rig, "SELECT count(*) FROM account_effects");

    private static Task<long> DeliveredAsync(Rig rig) => ScalarAsync(rig, "SELECT count(*) FROM account_deliveries");

    private static async Task<Dictionary<Guid, List<int>>> OrderAsync(Rig rig, string table)
    {
        await using var command = rig.Pg.DataSource.CreateCommand($"SELECT account_id, revision FROM {table} ORDER BY seq");
        await using var reader = await command.ExecuteReaderAsync();
        var order = new Dictionary<Guid, List<int>>();
        while (await reader.ReadAsync())
        {
            var account = reader.GetGuid(0);
            if (!order.TryGetValue(account, out var list))
            {
                order[account] = list = [];
            }

            list.Add(reader.GetInt32(1));
        }

        return order;
    }

    private static async Task<Dictionary<string, long>> CountByAsync(Rig rig, string table, string column)
    {
        await using var command = rig.Pg.DataSource.CreateCommand($"SELECT {column}, count(*) FROM {table} GROUP BY {column}");
        await using var reader = await command.ExecuteReaderAsync();
        var counts = new Dictionary<string, long>();
        while (await reader.ReadAsync())
        {
            counts[reader.GetString(0)] = reader.GetInt64(1);
        }

        return counts;
    }

    private static async Task Until(Func<Task<bool>> condition, TimeSpan timeout, Func<Task<string>> describe)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Not reached within {timeout.TotalSeconds:0}s: {await describe()}");
            }

            await Task.Delay(100);
        }
    }

    private static Task Until(Func<bool> condition, TimeSpan timeout, Func<string> describe) =>
        Until(() => Task.FromResult(condition()), timeout, () => Task.FromResult(describe()));

    private static bool Covers(params IReadOnlyCollection<int>[] assignments)
    {
        var owned = assignments.SelectMany(a => a).ToList();
        return owned.Count == Partitions && owned.ToHashSet().SetEquals(Enumerable.Range(0, Partitions));
    }

    private static IReadOnlyCollection<int> Of(KafkaConsumerHost host) => [.. host.Assignment.Select(p => p.Partition.Value)];

    private static string Describe(params (string Name, IReadOnlyCollection<int> Assignment)[] members) =>
        string.Join(" ", members.Select(m => $"{m.Name}=[{string.Join(",", m.Assignment.Order())}]"));

    private static Dictionary<Guid, HashSet<int>> PartitionsOfAccounts(string topic, int expected)
    {
        using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = Bootstrap,
            GroupId = "g-" + Guid.NewGuid().ToString("N")[..8],
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();
        consumer.Assign(Enumerable.Range(0, Partitions).Select(p => new TopicPartitionOffset(topic, p, Offset.Beginning)));
        var partitions = new Dictionary<Guid, HashSet<int>>();
        var read = 0;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (read < expected && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is { } result)
            {
                read++;
                var account = Guid.Parse(result.Message.Key!);
                if (!partitions.TryGetValue(account, out var set))
                {
                    partitions[account] = set = [];
                }

                set.Add(result.Partition.Value);
            }
        }

        read.ShouldBe(expected, $"the topic should hold exactly {expected} records, one per staged event");
        return partitions;
    }

    [RequiresInfraFact(5432, 9092)]
    public async Task Every_account_is_consumed_in_revision_order_after_the_outbox_relay_and_stays_in_one_partition()
    {
        const int accounts = 64;
        const int revisions = 25;
        const int total = accounts * revisions;
        var rig = await NewRigAsync();
        await using var pg = rig.Pg;
        using var broker = rig.Broker;

        var first = Host(rig, "A", TimeSpan.Zero);
        var second = Host(rig, "B", TimeSpan.Zero);
        await first.StartAsync(default);
        await second.StartAsync(default);
        await Until(
            () => Of(first).Count > 0 && Of(second).Count > 0 && Covers(Of(first), Of(second)),
            TimeSpan.FromSeconds(60),
            () => "the group never split the partitions between A and B: " + Describe(("A", Of(first)), ("B", Of(second))));
        var split = Describe(("A", Of(first)), ("B", Of(second)));

        var relay = Relay(rig);
        await relay.StartAsync(default);
        var ids = await StageThroughOutboxAsync(rig, accounts, revisions);

        await Until(
            async () => await PendingAsync(rig) == 0 && await DeliveredAsync(rig) >= total && await AppliedAsync(rig) >= total,
            TimeSpan.FromSeconds(120),
            async () => $"pending outbox rows {await PendingAsync(rig)}, deliveries {await DeliveredAsync(rig)}, effects {await AppliedAsync(rig)} of {total}");
        await relay.StopAsync(default);
        await first.StopAsync(default);
        await second.StopAsync(default);

        (await DeliveredAsync(rig)).ShouldBe(total, "a stable group must deliver every event exactly once");
        (await AppliedAsync(rig)).ShouldBe(total);
        var delivered = await OrderAsync(rig, "account_deliveries");
        var applied = await OrderAsync(rig, "account_effects");
        delivered.Keys.ShouldBe(ids, ignoreOrder: true);
        applied.Keys.ShouldBe(ids, ignoreOrder: true);
        foreach (var account in ids)
        {
            delivered[account].ShouldBe(Enumerable.Range(1, revisions).ToList(), $"account {account} was consumed out of revision order");
            applied[account].ShouldBe(Enumerable.Range(1, revisions).ToList(), $"account {account} had its effects applied out of revision order");
        }

        var partitionsOf = PartitionsOfAccounts(rig.Topic, total);
        partitionsOf.Keys.ShouldBe(ids, ignoreOrder: true);
        partitionsOf.Where(p => p.Value.Count != 1).Select(p => p.Key).ShouldBeEmpty("every account must live in exactly one partition");
        var used = partitionsOf.Values.Select(p => p.Single()).Distinct().Order().ToList();
        used.Count.ShouldBeGreaterThan(1, "the accounts should spread over more than one partition");

        var byInstance = await CountByAsync(rig, "account_deliveries", "delivered_to");
        output.WriteLine($"ordering: {accounts} accounts x {revisions} revisions = {total} events staged in Postgres outbox transactions of 1 to 3 events, relayed to a {Partitions}-partition topic");
        output.WriteLine($"ordering: split {split}; deliveries A={byInstance.GetValueOrDefault("A")} B={byInstance.GetValueOrDefault("B")}; {used.Count}/{Partitions} partitions used; every account in one partition and in revision order");
    }

    private sealed class ChildConsumer
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<Guid> _crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Process _process;
        private readonly Queue<string> _errors = new();
        private IReadOnlyCollection<int> _assignment = [];

        public ChildConsumer(Rig rig, string instance, TimeSpan pace, List<Process> children)
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "Lab.KafkaConsumerProcess.dll");
            File.Exists(dll).ShouldBeTrue($"the child consumer was not built next to the tests: {dll}");
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
            {
                dll, Bootstrap, rig.Topic, rig.Group, rig.Pg.ConnectionString, instance,
                ((int)pace.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
            })
            {
                start.ArgumentList.Add(arg);
            }

            _process = Process.Start(start) ?? throw new InvalidOperationException("could not start the child consumer");
            children.Add(_process);
            _process.OutputDataReceived += (_, e) => Read(e.Data);
            _process.ErrorDataReceived += (_, e) => Remember(e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public IReadOnlyCollection<int> Assignment
        {
            get
            {
                lock (_gate)
                {
                    return _assignment;
                }
            }
        }

        public bool HasExited => _process.HasExited;

        public string Errors
        {
            get
            {
                lock (_gate)
                {
                    return _errors.Count == 0 ? "no stderr" : "stderr: " + string.Join(" | ", _errors);
                }
            }
        }

        public Task<Guid> Crashed => _crashed.Task;

        public void ArmCrash()
        {
            _process.StandardInput.WriteLine("crash");
            _process.StandardInput.Flush();
        }

        public async Task KillAsync()
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
            lock (_gate)
            {
                _assignment = [];
            }
        }

        private void Remember(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (_gate)
            {
                _errors.Enqueue(line);
                while (_errors.Count > 20)
                {
                    _errors.Dequeue();
                }
            }
        }

        private void Read(string? line)
        {
            if (line is null)
            {
                return;
            }

            if (line.StartsWith("assigned [", StringComparison.Ordinal))
            {
                var inside = line["assigned [".Length..^1];
                lock (_gate)
                {
                    _assignment = inside.Length == 0 ? [] : [.. inside.Split(',').Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture))];
                }
            }
            else if (line.StartsWith("crashed ", StringComparison.Ordinal))
            {
                _crashed.TrySetResult(Guid.Parse(line["crashed ".Length..]));
            }
        }
    }

    [RequiresInfraFact(5432, 9092)]
    public async Task A_backlog_survives_members_joining_leaving_and_being_killed_with_every_effect_applied_once_and_in_revision_order()
    {
        const int accounts = 60;
        const int revisions = 50;
        const int total = accounts * revisions;
        const int step = 150;
        var pace = TimeSpan.FromMilliseconds(20);
        var rig = await NewRigAsync();
        await using var pg = rig.Pg;
        using var broker = rig.Broker;

        var relay = Relay(rig);
        await relay.StartAsync(default);
        var ids = await StageThroughOutboxAsync(rig, accounts, revisions);
        await Until(async () => await PendingAsync(rig) == 0, TimeSpan.FromSeconds(120), async () => $"pending outbox rows {await PendingAsync(rig)}");
        await relay.StopAsync(default);

        var a = Host(rig, "A", pace);
        var b = Host(rig, "B", pace);
        var c = Host(rig, "C", pace);
        var k = new ChildConsumer(rig, "K", pace, _children);

        async Task<long> Mark(string what)
        {
            var applied = await AppliedAsync(rig);
            k.HasExited.ShouldBeFalse($"the child consumer K exited on its own before '{what}' ({k.Errors})");
            output.WriteLine($"rebalance: {what} at {applied}/{total}");
            applied.ShouldBeLessThan(total, $"the backlog drained before '{what}', so the change would not be mid-stream");
            return applied;
        }

        Task Progress(long from) =>
            Until(async () => await AppliedAsync(rig) >= from + step, TimeSpan.FromSeconds(90), async () => $"applied {await AppliedAsync(rig)}, waiting for {from + step}");

        await a.StartAsync(default);
        await b.StartAsync(default);
        await Until(
            async () => Of(a).Count > 0 && Of(b).Count > 0 && k.Assignment.Count > 0 && Covers(Of(a), Of(b), k.Assignment)
                && await ScalarAsync(rig, "SELECT count(*) FROM account_effects WHERE applied_by = 'K'") > 0,
            TimeSpan.FromSeconds(90),
            () => Task.FromResult("A, B and the child K never shared the partitions: " + Describe(("A", Of(a)), ("B", Of(b)), ("K", k.Assignment))));
        var started = await Mark("A, B and child process K sharing " + Describe(("A", Of(a)), ("B", Of(b)), ("K", k.Assignment)));
        await Progress(started);

        await c.StartAsync(default);
        await Until(
            () => Of(c).Count > 0 && Covers(Of(a), Of(b), Of(c), k.Assignment),
            TimeSpan.FromSeconds(90),
            () => "C never got partitions: " + Describe(("A", Of(a)), ("B", Of(b)), ("C", Of(c)), ("K", k.Assignment)));
        var joined = await Mark("C joined " + Describe(("A", Of(a)), ("B", Of(b)), ("C", Of(c)), ("K", k.Assignment)));
        await Progress(joined);

        var leaving = await Mark("B leaves cleanly");
        var left = Stopwatch.StartNew();
        await b.StopAsync(default);
        await Until(
            () => k.Assignment.Count > 0 && Covers(Of(a), Of(c), k.Assignment),
            TimeSpan.FromSeconds(90),
            () => "the group did not rebalance after B left: " + Describe(("A", Of(a)), ("C", Of(c)), ("K", k.Assignment)));
        output.WriteLine($"rebalance: {left.Elapsed.TotalSeconds:0.0}s after B left cleanly " + Describe(("A", Of(a)), ("C", Of(c)), ("K", k.Assignment)));
        await Progress(leaving);

        await Mark("K armed to die after an effect commits and before its offset commits, owning " + Describe(("K", k.Assignment)));
        k.ArmCrash();
        await Until(
            () => k.Crashed.IsCompleted || k.HasExited,
            TimeSpan.FromSeconds(60),
            () => "K handled no message after it was armed, so its partitions had nothing left: " + Describe(("K", k.Assignment)));
        k.HasExited.ShouldBeFalse($"K exited before it could be killed ({k.Errors})");
        var crashedMessage = await k.Crashed;
        (await ScalarAsync(rig, "SELECT count(*) FROM account_effects WHERE message_id = @id", crashedMessage))
            .ShouldBe(1, "K's last effect must be committed before the kill");
        await k.KillAsync();
        var killedAt = Stopwatch.StartNew();
        var orphaned = Stopwatch.StartNew();
        while (orphaned.Elapsed < OrphanWindow)
        {
            Covers(Of(a), Of(c)).ShouldBeFalse(
                $"A and C took over K's partitions {orphaned.Elapsed.TotalSeconds:0.0}s after SIGKILL, long before a 45s session could expire, so K left the group cleanly instead of dying");
            await Task.Delay(100);
        }

        await Until(
            () => Covers(Of(a), Of(c)),
            TimeSpan.FromSeconds(120),
            () => "A and C never took over K's partitions: " + Describe(("A", Of(a)), ("C", Of(c))));
        output.WriteLine($"rebalance: A and C own all {Partitions} partitions {killedAt.Elapsed.TotalSeconds:0.0}s after the kill: " + Describe(("A", Of(a)), ("C", Of(c))));

        await Until(async () => await AppliedAsync(rig) >= total, TimeSpan.FromSeconds(180), async () => $"applied {await AppliedAsync(rig)} of {total}");
        await Until(
            async () => await ScalarAsync(rig, "SELECT count(*) FROM account_deliveries WHERE message_id = @id AND delivered_to <> 'K'", crashedMessage) > 0,
            TimeSpan.FromSeconds(30),
            () => Task.FromResult($"the message K applied right before it was killed ({crashedMessage}) was never delivered again"));
        await a.StopAsync(default);
        await c.StopAsync(default);

        (await AppliedAsync(rig)).ShouldBe(total, "every event must have its effect applied, none lost and none twice");
        (await ScalarAsync(rig, "SELECT count(DISTINCT message_id) FROM account_effects")).ShouldBe(total);
        (await ScalarAsync(rig, $"SELECT count(*) FROM inbox WHERE consumer = '{AccountEffects.InboxConsumer}'")).ShouldBe(total);
        (await ScalarAsync(rig, "SELECT count(*) FROM account_effects WHERE message_id = @id", crashedMessage)).ShouldBe(1);

        var applied = await OrderAsync(rig, "account_effects");
        applied.Keys.ShouldBe(ids, ignoreOrder: true);
        foreach (var account in ids)
        {
            applied[account].ShouldBe(Enumerable.Range(1, revisions).ToList(), $"account {account} had its effects applied out of revision order across the rebalances");
        }

        var effectsBy = await CountByAsync(rig, "account_effects", "applied_by");
        var deliveries = await DeliveredAsync(rig);
        var redelivered = await ScalarAsync(rig, "SELECT count(*) FROM (SELECT message_id FROM account_deliveries GROUP BY message_id HAVING count(*) > 1) d");
        effectsBy.Keys.Order().ToList().ShouldBe(new List<string> { "A", "B", "C", "K" }, "every member, including the killed one, should have applied effects");

        output.WriteLine($"rebalance: {total} events ({accounts} accounts x {revisions}), effects A={effectsBy["A"]} B={effectsBy["B"]} C={effectsBy["C"]} K={effectsBy["K"]}");
        output.WriteLine($"rebalance: {deliveries} deliveries, {deliveries - total} redeliveries over {redelivered} messages, all absorbed by the inbox; every effect applied once and in revision order");
    }
}
