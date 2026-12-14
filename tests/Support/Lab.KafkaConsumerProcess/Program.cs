using Lab.Kafka;
using Lab.KafkaConsumerProcess;
using Lab.Messaging;
using Npgsql;

if (args.Length != 6)
{
    await Console.Error.WriteLineAsync("usage: Lab.KafkaConsumerProcess <bootstrap> <topic> <group> <postgres> <instance> <pace-ms>");
    return 2;
}

var (bootstrap, topic, group, postgres, instance) = (args[0], args[1], args[2], args[3], args[4]);
var pace = TimeSpan.FromMilliseconds(int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture));

await using var dataSource = NpgsqlDataSource.Create(postgres);
using var broker = new KafkaBroker(bootstrap);
var crash = new CrashAfterEffect(AccountEffects.Handler(dataSource, instance, pace), Console.Out);
var host = (KafkaConsumerHost)broker.CreateConsumer(new ConsumerOptions([topic], group, 3, TimeSpan.FromMilliseconds(100)), crash);
await host.StartAsync(CancellationToken.None);

using var stopping = new CancellationTokenSource();
var reporting = Task.Run(async () =>
{
    var last = "?";
    while (!stopping.IsCancellationRequested)
    {
        var now = string.Join(",", host.Assignment.Select(p => p.Partition.Value).Order());
        if (now != last)
        {
            await Console.Out.WriteLineAsync($"assigned [{now}]");
            await Console.Out.FlushAsync();
            last = now;
        }

        await Task.Delay(50, CancellationToken.None);
    }
});

while (await Console.In.ReadLineAsync() is { } line)
{
    if (line == "crash")
    {
        crash.Arm();
    }
}

await stopping.CancelAsync();
await reporting;
await host.StopAsync(CancellationToken.None);
return 0;
