using EventStore.Client;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Kafka;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Mongo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Lab.Accounts.Infrastructure;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// EventStore:Provider = InMemory (default) | EventStoreDb. Mongo:ConnectionString turns on the durable
    /// read models, checkpoints and idempotency. Without it everything stays in memory.
    /// </summary>
    public static IServiceCollection AddAccountsInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.Equals(configuration["EventStore:Provider"], "EventStoreDb", StringComparison.OrdinalIgnoreCase))
        {
            var connection = configuration["EventStore:ConnectionString"]
                ?? throw new InvalidOperationException("EventStore:ConnectionString is required for the EventStoreDb provider.");

            services.AddSingleton(new EventStoreClient(EventStoreClientSettings.Create(connection)));
            services.AddSingleton<IEventStore>(sp => new EventStoreDbEventStore(
                sp.GetRequiredService<EventStoreClient>(), sp.GetRequiredService<EventTypeRegistry>(), sp.GetRequiredService<EventSerializer>()));
            services.AddSingleton<IEventSubscriptionSource>(sp => new EventStoreDbSubscriptionSource(
                sp.GetRequiredService<EventStoreClient>(), sp.GetRequiredService<EventSerializer>()));
            services.AddSingleton<ISnapshotStore>(sp => new EventStoreDbSnapshotStore(sp.GetRequiredService<EventStoreClient>()));
        }
        else
        {
            services.AddInMemoryEventStore();
        }

        var mongo = configuration["Mongo:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(mongo))
        {
            var database = configuration["Mongo:Database"] ?? "accounts";
            services
                .AddMongo(mongo, database)
                .AddMongoReadModel<AccountReadModel>(database, "accounts")
                .AddMongoReadModel<MonthlySpending>(database, "monthly_spending")
                .AddMongoReadModel<HolderAccount>(database, "holder_accounts")
                .AddMongoReadModel<JournalEntry>(database, "journal");
            services.Replace(ServiceDescriptor.Singleton<ITenantEventFeedStore>(sp =>
                new MongoTenantEventFeedStore(sp.GetRequiredService<MongoDB.Driver.IMongoClient>(), database)));
            services.Replace(ServiceDescriptor.Singleton<IStatementExportStore>(sp =>
                new MongoStatementExportStore(sp.GetRequiredService<MongoDB.Driver.IMongoClient>(), database)));
        }
        else
        {
            services
                .AddInMemoryIdempotency()
                .AddInMemoryCheckpointStore()
                .AddInMemoryReadModel<AccountReadModel>()
                .AddInMemoryReadModel<MonthlySpending>()
                .AddInMemoryReadModel<HolderAccount>()
                .AddInMemoryReadModel<JournalEntry>();
        }

        services.AddAccountsHotPath(configuration);
        services.AddStatementExports(configuration);
        services.Replace(ServiceDescriptor.Singleton(ReadYourWritesOptions.Default with
        {
            MaxWait = TimeSpan.FromMilliseconds(configuration.GetValue("ReadYourWrites:MaxWaitMilliseconds", ReadYourWritesOptions.Default.MaxWait.TotalMilliseconds)),
        }));

        var kafka = configuration["Kafka:BootstrapServers"];
        if (!string.IsNullOrWhiteSpace(kafka))
        {
            services
                .AddKafkaPublisher(new KafkaOptions(kafka, configuration["Kafka:Topic"] ?? AccountTopics.Events))
                .AddAccountsIntegrationPublishing();
        }

        return services;
    }

    /// <summary>
    /// ObjectStore:Endpoint (with Bucket, AccessKey, SecretKey and optionally PublicEndpoint and Region) turns statement exports on, backed
    /// by an S3-compatible bucket. Without it the export endpoints answer 503 export.unavailable. Exports:* tunes limits, URL life and retention.
    /// </summary>
    public static IServiceCollection AddStatementExports(this IServiceCollection services, IConfiguration configuration)
    {
        var d = StatementExportOptions.Default;
        services.Replace(ServiceDescriptor.Singleton(d with
        {
            MaxRows = configuration.GetValue("Exports:MaxRows", d.MaxRows),
            MaxBytes = configuration.GetValue("Exports:MaxBytes", d.MaxBytes),
            MaxRangeDays = configuration.GetValue("Exports:MaxRangeDays", d.MaxRangeDays),
            UrlTtl = TimeSpan.FromSeconds(configuration.GetValue("Exports:UrlTtlSeconds", d.UrlTtl.TotalSeconds)),
            RetentionDays = configuration.GetValue("Exports:RetentionDays", d.RetentionDays),
            Lease = TimeSpan.FromSeconds(configuration.GetValue("Exports:LeaseSeconds", d.Lease.TotalSeconds)),
            MaxAttempts = configuration.GetValue("Exports:MaxAttempts", d.MaxAttempts),
            PollInterval = TimeSpan.FromMilliseconds(configuration.GetValue("Exports:PollMilliseconds", d.PollInterval.TotalMilliseconds)),
            WorkerEnabled = configuration.GetValue("Exports:Worker:Enabled", d.WorkerEnabled),
        }));

        var endpoint = configuration["ObjectStore:Endpoint"];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return services;
        }

        var options = new ObjectStoreOptions(
            endpoint,
            configuration["ObjectStore:PublicEndpoint"] is { Length: > 0 } pub ? pub : endpoint,
            configuration["ObjectStore:Bucket"] ?? "lab-statement-exports",
            configuration["ObjectStore:AccessKey"] ?? throw new InvalidOperationException("ObjectStore:AccessKey is required with ObjectStore:Endpoint."),
            configuration["ObjectStore:SecretKey"] ?? throw new InvalidOperationException("ObjectStore:SecretKey is required with ObjectStore:Endpoint."),
            configuration["ObjectStore:Region"] ?? "us-east-1");
        return services.Replace(ServiceDescriptor.Singleton<IExportObjectStore>(_ => new S3ExportObjectStore(options)));
    }

    /// <summary>
    /// Redis:ConnectionString swaps the in-memory hot read cache and change notifier for the Redis adapters. Cache:HotRead:TtlSeconds
    /// (default 5) bounds how long a cached balance can outlive a missed update.
    /// </summary>
    public static IServiceCollection AddAccountsHotPath(this IServiceCollection services, IConfiguration configuration)
    {
        var defaults = HotReadCacheOptions.Default;
        services.Replace(ServiceDescriptor.Singleton(defaults with
        {
            Ttl = TimeSpan.FromSeconds(configuration.GetValue("Cache:HotRead:TtlSeconds", defaults.Ttl.TotalSeconds)),
        }));

        var redis = configuration["Redis:ConnectionString"];
        if (string.IsNullOrWhiteSpace(redis))
        {
            return services;
        }

        var options = ConfigurationOptions.Parse(redis);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.SyncTimeout = 500;
        options.AsyncTimeout = 500;
        return services
            .AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(options))
            .Replace(ServiceDescriptor.Singleton<IHotReadCache, RedisHotReadCache>())
            .Replace(ServiceDescriptor.Singleton<IAccountChangeNotifier, RedisAccountChangeNotifier>());
    }
}
