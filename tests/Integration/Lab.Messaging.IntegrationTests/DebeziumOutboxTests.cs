using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Confluent.Kafka;
using Lab.Postgres;
using Lab.TestSupport;

namespace Lab.Messaging.IntegrationTests;

/// <summary>
/// The CDC path of the outbox, end to end: a row committed by <see cref="PostgresUnitOfWork"/> and <see cref="PostgresOutboxStore"/>
/// leaves Postgres through logical decoding, goes through the Debezium EventRouter configured in the committed connector file and lands
/// on <c>outbox.&lt;type&gt;</c> with the key, the raw payload and the headers the consumers read. No relay runs in these tests.
/// </summary>
[Trait("Category", "Cdc")]
public sealed class DebeziumOutboxTests(DebeziumRig rig) : IClassFixture<DebeziumRig>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "EventSourcingLab.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("EventSourcingLab.sln was not found above the test output.");
    }

    private static readonly SemaphoreSlim Registration = new(1, 1);

    private async Task EnsureConnectorAsync()
    {
        await Registration.WaitAsync();
        try
        {
            await PostgresSchema.EnsureAsync(rig.DataSource, default);
            using var http = new HttpClient { BaseAddress = rig.ConnectUri };
            if ((await http.GetAsync($"/connectors/{DebeziumRig.ConnectorName}")).IsSuccessStatusCode)
            {
                return;
            }

            var connector = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "infra", "debezium", "outbox-connector.json")))!;
            var created = await http.PostAsJsonAsync("/connectors", connector);
            created.IsSuccessStatusCode.ShouldBeTrue(await created.Content.ReadAsStringAsync());
            await RunningAsync(http);
        }
        finally
        {
            Registration.Release();
        }
    }

    private static async Task RunningAsync(HttpClient http)
    {
        var until = DateTime.UtcNow + Deadline;
        var last = string.Empty;
        while (DateTime.UtcNow < until)
        {
            var response = await http.GetAsync($"/connectors/{DebeziumRig.ConnectorName}/status");
            last = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                var status = JsonDocument.Parse(last).RootElement;
                var tasks = status.GetProperty("tasks");
                if (status.GetProperty("connector").GetProperty("state").GetString() == "RUNNING"
                    && tasks.GetArrayLength() > 0 && tasks.EnumerateArray().All(t => t.GetProperty("state").GetString() == "RUNNING"))
                {
                    return;
                }

                tasks.EnumerateArray().ShouldNotContain(t => t.GetProperty("state").GetString() == "FAILED", last);
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"The connector did not reach RUNNING within {Deadline}: {last}");
    }

    private async Task StageAsync(params OutboxMessage[] messages)
    {
        var outbox = new PostgresOutboxStore(rig.DataSource, TimeProvider.System);
        await new PostgresUnitOfWork(rig.DataSource).ExecuteAsync(async (_, ct) =>
        {
            foreach (var message in messages)
            {
                await outbox.AddAsync(message, ct);
            }
        }, default);
    }

    /// <summary>Reads until <paramref name="count"/> records arrived, then keeps polling for <paramref name="settle"/> to catch extras.</summary>
    private List<ConsumeResult<string?, string>> Read(string topic, int count, TimeSpan? settle = null)
    {
        using var consumer = new ConsumerBuilder<string?, string>(new ConsumerConfig
        {
            BootstrapServers = rig.KafkaBootstrap,
            GroupId = "cdc-test-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
            AllowAutoCreateTopics = false,
        }).Build();
        consumer.Subscribe(topic);

        var received = new List<ConsumeResult<string?, string>>();
        var until = DateTime.UtcNow + Deadline;
        DateTime? quiet = null;
        while (DateTime.UtcNow < (quiet ?? until))
        {
            if (quiet is null && received.Count >= count)
            {
                quiet = DateTime.UtcNow + (settle ?? TimeSpan.FromSeconds(3));
            }

            try
            {
                if (consumer.Consume(TimeSpan.FromMilliseconds(500)) is { IsPartitionEOF: false } result)
                {
                    received.Add(result);
                }
            }
            catch (ConsumeException e) when (e.Error.Code == ErrorCode.UnknownTopicOrPart)
            {
                Thread.Sleep(250);
            }
        }

        consumer.Close();
        return received;
    }

    private static string Header(ConsumeResult<string?, string> result, string name) =>
        result.Message.Headers.TryGetLastBytes(name, out var bytes) ? DebeziumRig.Utf8(bytes) : $"<no {name} header>";

    private static OutboxMessage Message(string type, string key, string payload, string? correlation = null) =>
        new(Guid.NewGuid(), type, payload, key, DateTimeOffset.UtcNow, correlation)
        {
            TraceParent = "00-" + Guid.NewGuid().ToString("N") + "-" + Guid.NewGuid().ToString("N")[..16] + "-01",
        };

    [RequiresDebeziumFact]
    public async Task A_committed_outbox_row_reaches_its_topic_with_key_payload_and_headers()
    {
        await EnsureConnectorAsync();
        var type = "cdc.user.registered." + Guid.NewGuid().ToString("N")[..8];
        var sent = Message(type, "user-42", """{"userId":"42","name":"Ana"}""", correlation: "corr-" + Guid.NewGuid().ToString("N")[..8]);

        await StageAsync(sent);

        var got = Read($"outbox.{type}", 1).ShouldHaveSingleItem();
        got.Message.Key.ShouldBe("user-42");
        got.Message.Value.ShouldBe(sent.Payload);
        Header(got, "message-id").ShouldBe(sent.Id.ToString());
        Header(got, "type").ShouldBe(type);
        Header(got, "correlation-id").ShouldBe(sent.CorrelationId);
        Header(got, "traceparent").ShouldBe(sent.TraceParent);

        await using var pending = rig.DataSource.CreateCommand("SELECT published_at IS NULL FROM outbox WHERE id = @id");
        pending.Parameters.AddWithValue("id", sent.Id);
        ((bool)(await pending.ExecuteScalarAsync())!).ShouldBeTrue("CDC reads the log and never marks the row, which is why a service on CDC must not also run the relay");
    }

    [RequiresDebeziumFact]
    public async Task Rows_of_one_transaction_with_one_key_arrive_once_and_in_commit_order()
    {
        await EnsureConnectorAsync();
        var type = "cdc.order.changed." + Guid.NewGuid().ToString("N")[..8];
        var sent = Enumerable.Range(1, 5).Select(i => Message(type, "order-7", $$"""{"step":{{i}}}""")).ToArray();

        await StageAsync(sent);

        var got = Read($"outbox.{type}", sent.Length);
        got.Select(r => Header(r, "message-id")).ShouldBe(sent.Select(m => m.Id.ToString()));
        got.Select(r => r.Message.Value).ShouldBe(sent.Select(m => m.Payload));
        got.Select(r => r.Partition.Value).Distinct().ShouldHaveSingleItem();

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = rig.KafkaBootstrap }).Build();
        admin.GetMetadata($"outbox.{type}", TimeSpan.FromSeconds(10)).Topics.ShouldHaveSingleItem().Partitions.Count
            .ShouldBe(DebeziumRig.PartitionsPerTopic, "with one partition the single-partition check above would prove nothing about the key");
    }

    [RequiresDebeziumFact]
    public async Task A_row_committed_while_connect_is_down_is_delivered_when_it_comes_back()
    {
        await EnsureConnectorAsync();
        var type = "cdc.payment.captured." + Guid.NewGuid().ToString("N")[..8];
        var before = Message(type, "payment-1", """{"seq":1}""");
        await StageAsync(before);
        Read($"outbox.{type}", 1).ShouldHaveSingleItem();

        await rig.StopConnectAsync();
        var whileDown = Message(type, "payment-1", """{"seq":2}""");
        await StageAsync(whileDown);
        await rig.StartConnectAsync();
        using (var http = new HttpClient { BaseAddress = rig.ConnectUri })
        {
            await RunningAsync(http);
        }

        var got = Read($"outbox.{type}", 2);
        got.Select(r => Header(r, "message-id")).Distinct().ShouldBe([before.Id.ToString(), whileDown.Id.ToString()]);
        got[^1].Message.Value.ShouldBe(whileDown.Payload);
    }
}
