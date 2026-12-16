using EventStore.Client;
using Lab.Accounts.Application;
using Lab.Accounts.Contracts;
using Lab.Kafka;
using Lab.EventSourcing;
using Lab.EventSourcing.EventStoreDb;
using Lab.InMemory;
using Lab.Mongo;
using Lab.Postgres;
using Lab.Projections;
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
                .AddMongo(mongo, database, TimeSpan.FromDays(configuration.GetValue("Idempotency:RetentionDays", 30d)))
                .AddMongoReadModel<AccountReadModel>(database, "accounts")
                .AddMongoReadModel<MonthlySpending>(database, "monthly_spending")
                .AddMongoReadModel<HolderAccount>(database, "holder_accounts")
                .AddMongoReadModel<JournalEntry>(database, "journal")
                .AddMongoReadModel<ShardTotal>(database, "account_shards");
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
                .AddInMemoryReadModel<JournalEntry>()
                .AddInMemoryReadModel<ShardTotal>();
        }

        services.AddAccountsLeaderElection(configuration);
        services.AddAccountsHotPath(configuration);
        services.AddStatementExports(configuration);
        services.AddKycDocuments(configuration);
        services.AddStatementSearch(configuration);
        services.AddTenantAnalytics(configuration);
        services.Replace(ServiceDescriptor.Singleton(HotAccountsFrom(configuration)));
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
    /// Leadership:ConnectionString points leader election at a Postgres database that keeps one lease row per role (projections, hot account
    /// sweeper, statement exports). With it, every replica campaigns and only the lease holder runs that role, carrying the lease's fencing
    /// token on its checkpoint writes. Leadership:TtlSeconds (default 10), Leadership:RenewSeconds (default 3) and Leadership:RetrySeconds
    /// (default 2) tune the timing. Without it election is off and Projections:Run decides, as before.
    /// </summary>
    public static IServiceCollection AddAccountsLeaderElection(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration["Leadership:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            return services;
        }

        var d = LeadershipOptions.Default;
        var options = d with
        {
            Scope = "accounts",
            Ttl = TimeSpan.FromSeconds(configuration.GetValue("Leadership:TtlSeconds", d.Ttl.TotalSeconds)),
            RenewEvery = TimeSpan.FromSeconds(configuration.GetValue("Leadership:RenewSeconds", d.RenewEvery.TotalSeconds)),
            RetryEvery = TimeSpan.FromSeconds(configuration.GetValue("Leadership:RetrySeconds", d.RetryEvery.TotalSeconds)),
        };
        if (options.RenewEvery >= options.Ttl - options.SafetyMargin)
        {
            throw new InvalidOperationException("Leadership:RenewSeconds must be shorter than the lease TTL minus its safety margin (a fifth of the TTL).");
        }

        return services
            .Replace(ServiceDescriptor.Singleton(options))
            .Replace(ServiceDescriptor.Singleton<ILeaseStore>(_ => new PostgresLeaseStore(Npgsql.NpgsqlDataSource.Create(connection))));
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
    /// KYC uploads share the object store of statement exports (ObjectStore:Endpoint and its credentials) but write to their own bucket,
    /// ObjectStore:KycBucket. Kyc:ConnectionString keeps the document rows in Postgres; without it they live in memory. Without an object
    /// store the KYC endpoints answer 503 kyc.unavailable. Kyc:* tunes sizes, quota, URL life and the scan worker.
    /// </summary>
    public static IServiceCollection AddKycDocuments(this IServiceCollection services, IConfiguration configuration)
    {
        var d = KycDocumentOptions.Default;
        var partSize = configuration.GetValue("Kyc:PartSizeBytes", d.PartSize);
        if (partSize < KycDocumentOptions.MinPartSize)
        {
            throw new InvalidOperationException($"Kyc:PartSizeBytes must be at least {KycDocumentOptions.MinPartSize}; it is {partSize}.");
        }

        var maxBytes = configuration.GetValue("Kyc:MaxBytes", d.MaxBytes);
        if ((maxBytes + partSize - 1) / partSize > KycDocumentOptions.MaxParts)
        {
            throw new InvalidOperationException(
                $"Kyc:MaxBytes {maxBytes} would need more than {KycDocumentOptions.MaxParts} parts of {partSize} bytes, the most S3 accepts.");
        }

        services.Replace(ServiceDescriptor.Singleton(d with
        {
            MaxBytes = maxBytes,
            PartSize = partSize,
            MaxDocumentsPerCustomer = configuration.GetValue("Kyc:MaxDocumentsPerCustomer", d.MaxDocumentsPerCustomer),
            MaxBytesPerCustomer = configuration.GetValue("Kyc:MaxBytesPerCustomer", d.MaxBytesPerCustomer),
            PartUrlTtl = TimeSpan.FromSeconds(configuration.GetValue("Kyc:PartUrlTtlSeconds", d.PartUrlTtl.TotalSeconds)),
            DownloadUrlTtl = TimeSpan.FromSeconds(configuration.GetValue("Kyc:DownloadUrlTtlSeconds", d.DownloadUrlTtl.TotalSeconds)),
            UploadWindow = TimeSpan.FromSeconds(configuration.GetValue("Kyc:UploadWindowSeconds", d.UploadWindow.TotalSeconds)),
            ScanLease = TimeSpan.FromSeconds(configuration.GetValue("Kyc:ScanLeaseSeconds", d.ScanLease.TotalSeconds)),
            MaxScanAttempts = configuration.GetValue("Kyc:MaxScanAttempts", d.MaxScanAttempts),
            PollInterval = TimeSpan.FromMilliseconds(configuration.GetValue("Kyc:PollMilliseconds", d.PollInterval.TotalMilliseconds)),
            WorkerEnabled = configuration.GetValue("Kyc:Worker:Enabled", d.WorkerEnabled),
        }));

        var connection = configuration["Kyc:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(connection))
        {
            services.Replace(ServiceDescriptor.Singleton<IKycDocumentStore>(_ => new PostgresKycDocumentStore(Npgsql.NpgsqlDataSource.Create(connection))));
        }

        var endpoint = configuration["ObjectStore:Endpoint"];
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return services;
        }

        var options = new ObjectStoreOptions(
            endpoint,
            configuration["ObjectStore:PublicEndpoint"] is { Length: > 0 } pub ? pub : endpoint,
            configuration["ObjectStore:KycBucket"] ?? "lab-kyc-documents",
            configuration["ObjectStore:AccessKey"] ?? throw new InvalidOperationException("ObjectStore:AccessKey is required with ObjectStore:Endpoint."),
            configuration["ObjectStore:SecretKey"] ?? throw new InvalidOperationException("ObjectStore:SecretKey is required with ObjectStore:Endpoint."),
            configuration["ObjectStore:Region"] ?? "us-east-1");
        return services.Replace(ServiceDescriptor.Singleton<IKycObjectStore>(_ => new S3KycObjectStore(options)));
    }

    /// <summary>
    /// Search:ConnectionString points statement search at a Postgres database: the projection indexes every statement line there and the
    /// search endpoint queries it. Without it the projection keeps its rows in memory and the endpoint answers 503 search.unavailable.
    /// Search:SuggestTimeoutMilliseconds is the database time budget of one merchant autocomplete query, 200 by default.
    /// </summary>
    public static IServiceCollection AddStatementSearch(this IServiceCollection services, IConfiguration configuration)
    {
        services.Replace(ServiceDescriptor.Singleton(new MerchantAutocompleteOptions(TimeSpan.FromMilliseconds(configuration.GetValue(
            "Search:SuggestTimeoutMilliseconds", MerchantAutocompleteOptions.Default.Budget.TotalMilliseconds)))));
        var connection = configuration["Search:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            return services;
        }

        return services.Replace(ServiceDescriptor.Singleton<IStatementSearchStore>(_ => new PostgresStatementSearchStore(Npgsql.NpgsqlDataSource.Create(connection))));
    }

    /// <summary>
    /// Analytics:ConnectionString keeps the tenant analytics read model in Postgres, so it survives a restart and is rebuilt only on demand.
    /// Without it the projection keeps the same rows in memory and rebuilds them from the event store every time the service starts.
    /// </summary>
    public static IServiceCollection AddTenantAnalytics(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration["Analytics:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connection))
        {
            return services;
        }

        return services.Replace(ServiceDescriptor.Singleton<ITenantAnalyticsStore>(_ => new PostgresTenantAnalyticsStore(Npgsql.NpgsqlDataSource.Create(connection))));
    }

    /// <summary>
    /// HotAccounts:Accounts maps an account id to its shard count ("id=16;id=8"); empty, the default, leaves every account as it is.
    /// HotAccounts:SweepIntervalSeconds (default 5, 0 turns it off), HotAccounts:CreditMaxAttempts, HotAccounts:CreditMaxBackoffMs
    /// and HotAccounts:QueuePerShard (default true) tune the rest.
    /// </summary>
    public static HotAccountOptions HotAccountsFrom(IConfiguration configuration)
    {
        var defaults = HotAccountOptions.Default;
        var accounts = new Dictionary<Guid, int>();
        foreach (var entry in (configuration["HotAccounts:Accounts"] ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var id) || !int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var shards))
            {
                throw new InvalidOperationException($"HotAccounts:Accounts entry '{entry}' must be <account id>=<shard count>.");
            }

            accounts[id] = shards;
        }

        return new HotAccountOptions(
            accounts,
            new Lab.EventSourcing.ConcurrencyRetry(
                configuration.GetValue("HotAccounts:CreditMaxAttempts", defaults.CreditRetry.MaxAttempts),
                TimeSpan.FromMilliseconds(configuration.GetValue("HotAccounts:CreditMaxBackoffMs", defaults.CreditRetry.MaxBackoff.TotalMilliseconds))),
            TimeSpan.FromSeconds(configuration.GetValue("HotAccounts:SweepIntervalSeconds", defaults.SweepInterval.TotalSeconds)),
            configuration.GetValue("HotAccounts:QueuePerShard", defaults.QueuePerShard));
    }

    /// <summary>
    /// Redis:ConnectionString swaps the in-memory hot read cache and change notifier for the Redis adapters. Cache:HotRead:TtlSeconds
    /// (default 5) bounds how long a cached balance can outlive a missed update, spread by Cache:HotRead:TtlJitter (default 0.2, from 0 up to
    /// but not including 1) so entries written together expire apart. A jitter outside that range stops startup.
    /// </summary>
    public static IServiceCollection AddAccountsHotPath(this IServiceCollection services, IConfiguration configuration)
    {
        var defaults = HotReadCacheOptions.Default;
        var jitter = configuration.GetValue("Cache:HotRead:TtlJitter", defaults.TtlJitter);
        if (!(jitter >= 0 && jitter < 1))
        {
            throw new InvalidOperationException($"Cache:HotRead:TtlJitter must be at least 0 and less than 1; it is {jitter}.");
        }

        services.Replace(ServiceDescriptor.Singleton(defaults with
        {
            Ttl = TimeSpan.FromSeconds(configuration.GetValue("Cache:HotRead:TtlSeconds", defaults.Ttl.TotalSeconds)),
            TtlJitter = jitter,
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
