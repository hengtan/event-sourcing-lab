using System.Reflection;
using Lab.Accounts.Contracts;
using Lab.Accounts.Domain;
using Lab.EventSourcing;
using Lab.Messaging;
using Lab.Sagas;
using Lab.SharedKernel;
using Lab.Transfers.Application;
using NetArchTest.Rules;

namespace Lab.ArchitectureTests;

public class DependencyRules
{
    private static readonly string[] Frameworks =
    [
        "Microsoft.AspNetCore", "EventStore.Client", "MongoDB", "Npgsql", "Confluent.Kafka", "StackExchange.Redis", "Amazon",
    ];

    private static void MustNotDependOn(Assembly assembly, params string[] forbidden)
    {
        var result = Types.InAssembly(assembly).ShouldNot().HaveDependencyOnAny(forbidden).GetResult();
        result.IsSuccessful.ShouldBeTrue(
            $"{assembly.GetName().Name} must not depend on [{string.Join(", ", forbidden)}]. " +
            $"Offenders: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void Domain_is_pure()
    {
        MustNotDependOn(typeof(Account).Assembly,
            ["Lab.Accounts.Application", "Lab.Accounts.Infrastructure", "Lab.Accounts.Api", "Lab.InMemory", "Lab.Web", .. Frameworks]);
    }

    [Fact]
    public void Application_does_not_know_infrastructure_or_http()
    {
        MustNotDependOn(typeof(Lab.Accounts.Application.OpenAccountCommand).Assembly,
            ["Lab.Accounts.Infrastructure", "Lab.Accounts.Api", "Lab.InMemory", "Lab.Mongo", "Lab.Kafka", "Lab.Postgres", "Lab.Web", .. Frameworks]);
    }

    [Fact]
    public void Messaging_abstractions_know_no_broker_or_database_adapter()
    {
        MustNotDependOn(typeof(IOutboxStore).Assembly, ["Lab.Kafka", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", .. Frameworks]);
    }

    [Fact]
    public void The_simulated_service_bus_knows_the_neutral_contract_and_no_other_adapter_or_service()
    {
        MustNotDependOn(typeof(Lab.ServiceBus.Simulated.ServiceBusEngine).Assembly,
            ["Lab.Kafka", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", "Lab.Broker", "Lab.Choreography", "Lab.Accounts", "Lab.Orders", "Lab.Transfers", "Lab.Ledger", .. Frameworks]);
    }

    [Fact]
    public void The_kafka_adapter_does_not_know_the_service_bus_simulator()
    {
        MustNotDependOn(typeof(Lab.Kafka.KafkaBroker).Assembly,
            ["Lab.ServiceBus", "Lab.Broker", "Lab.Choreography", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory"]);
    }

    [Fact]
    public void A_choreographed_service_reaches_a_broker_only_through_the_neutral_selector()
    {
        MustNotDependOn(typeof(Lab.Choreography.ChoreographyOptions).Assembly, ["Lab.Kafka", "Lab.ServiceBus", "Confluent.Kafka"]);
    }

    [Fact]
    public void External_providers_are_ports_that_know_no_broker_database_or_service()
    {
        MustNotDependOn(typeof(Lab.Providers.Payments.IPaymentProcessor).Assembly,
            ["Lab.Kafka", "Lab.ServiceBus", "Lab.Broker", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", "Lab.Choreography", "Lab.Web", "Lab.Accounts", "Lab.Orders", "Lab.Transfers", "Lab.Ledger", .. Frameworks]);
    }

    [Fact]
    public void The_card_network_is_plain_messages_that_know_no_broker_database_or_service()
    {
        MustNotDependOn(typeof(Lab.CardNetwork.CardNetworkSimulator).Assembly,
            ["Lab.Kafka", "Lab.ServiceBus", "Lab.Broker", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", "Lab.Choreography", "Lab.Web", "Lab.Accounts", "Lab.Orders", "Lab.Transfers", "Lab.Ledger", "Lab.Providers", .. Frameworks]);
    }

    [Fact]
    public void Agent_tools_can_only_describe_and_audit_never_reach_a_store_a_broker_or_a_domain()
    {
        MustNotDependOn(typeof(Lab.AgentTools.McpServer).Assembly,
            ["Lab.Kafka", "Lab.ServiceBus", "Lab.Broker", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", "Lab.EventSourcing", "Lab.Choreography", "Lab.Web", "Lab.Accounts", "Lab.Orders", "Lab.Transfers", "Lab.Ledger", "Lab.Providers", "Lab.CardNetwork"]);
    }

    [Fact]
    public void The_agent_tools_service_knows_no_saga_and_no_transfer_so_releasing_a_parked_transfer_stays_off_the_mcp_surface()
    {
        MustNotDependOn(typeof(Lab.AgentTools.Api.GetOnlyHandler).Assembly, ["Lab.Sagas", "Lab.Transfers", "Lab.Postgres", "Lab.Web"]);
    }

    [Fact]
    public void Privacy_is_pure_cryptography_with_no_adapter_and_no_service_knowledge()
    {
        MustNotDependOn(typeof(Lab.Privacy.IKeyStore).Assembly,
            ["Lab.Kafka", "Lab.Postgres", "Lab.Mongo", "Lab.InMemory", "Lab.Messaging", "Lab.Accounts", "Lab.Orders", "Lab.Transfers", .. Frameworks]);
    }

    [Fact]
    public void Contracts_depend_on_nothing_of_ours()
    {
        MustNotDependOn(typeof(AccountResponse).Assembly,
            "Lab.Accounts.Domain", "Lab.Accounts.Application", "Lab.Accounts.Infrastructure", "Lab.Accounts.Api",
            "Lab.EventSourcing", "Lab.SharedKernel", "Lab.Application", "Lab.Sagas", "Lab.Messaging");
    }

    [Theory]
    [InlineData(typeof(Result))]
    [InlineData(typeof(IEventStore))]
    [InlineData(typeof(IOutboxStore))]
    [InlineData(typeof(SagaOrchestrator<>))]
    public void Building_blocks_never_depend_on_services(Type marker)
    {
        MustNotDependOn(marker.Assembly, "Lab.Accounts", "Lab.Transfers");
    }

    [Theory]
    [InlineData(typeof(Result))]
    [InlineData(typeof(IEventStore))]
    [InlineData(typeof(IOutboxStore))]
    [InlineData(typeof(SagaOrchestrator<>))]
    public void Abstractions_stay_free_of_vendor_sdks(Type marker)
    {
        MustNotDependOn(marker.Assembly, Frameworks);
    }

    [Fact]
    public void Transfers_application_talks_to_accounts_only_through_a_port()
    {
        MustNotDependOn(typeof(IAccountsGateway).Assembly, "Lab.Accounts", Frameworks[0], Frameworks[1]);
    }

    [Fact]
    public void Every_domain_event_is_a_sealed_record_with_a_stable_type_name()
    {
        var events = typeof(Account).Assembly.GetTypes().Where(t => typeof(IDomainEvent).IsAssignableFrom(t) && !t.IsAbstract).ToList();

        events.ShouldNotBeEmpty();
        events.ShouldAllBe(t => t.IsSealed);
        events.ShouldAllBe(t => t.GetCustomAttribute<EventTypeAttribute>() != null);
        events.ShouldAllBe(t => t.GetCustomAttribute<EventTypeAttribute>()!.Name.EndsWith(".v1", StringComparison.Ordinal)
                                || t.GetCustomAttribute<EventTypeAttribute>()!.Name.Contains(".v", StringComparison.Ordinal));
    }

    private static readonly string[] CheckoutServices = ["Orders", "Inventory", "Payments", "Invoices", "Notifications", "Antifraud"];

    private static IEnumerable<string> OtherServices(string self) => CheckoutServices.Where(s => s != self).Select(s => "Lab." + s);

    public static TheoryData<string> Services => new(CheckoutServices);

    [Theory]
    [MemberData(nameof(Services))]
    public void A_service_never_references_another_service(string service)
    {
        foreach (var assembly in new[] { Assembly.Load("Lab." + service), Assembly.Load($"Lab.{service}.Host") })
        {
            MustNotDependOn(assembly, [.. OtherServices(service)]);
        }
    }

    [Theory]
    [MemberData(nameof(Services))]
    public void A_service_library_is_pure_domain_and_application_with_no_infrastructure(string service)
    {
        MustNotDependOn(Assembly.Load("Lab." + service),
            ["Lab.Postgres", "Lab.Kafka", "Lab.Choreography", "Lab.Web", "Lab.InMemory", "Lab.Mongo", .. Frameworks]);
    }

    [Fact]
    public void The_checkout_contracts_depend_on_nothing_of_ours()
    {
        var references = typeof(Lab.Checkout.Contracts.OrderCreated).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.ShouldNotContain(name => name.StartsWith("Lab.", StringComparison.Ordinal));
        references.ShouldNotContain(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || name == "Npgsql" || name == "Confluent.Kafka");
    }

    [Fact]
    public void Ledger_domain_is_pure()
    {
        MustNotDependOn(typeof(Lab.Ledger.Domain.Journal).Assembly,
            ["Lab.Ledger.Application", "Lab.Ledger.Infrastructure", "Lab.Ledger.Api", "Lab.Ledger.Contracts", "Lab.InMemory", "Lab.Web", .. Frameworks]);
    }

    [Fact]
    public void Ledger_application_does_not_know_infrastructure_or_http()
    {
        MustNotDependOn(typeof(Lab.Ledger.Application.Books).Assembly,
            ["Lab.Ledger.Infrastructure", "Lab.Ledger.Api", "Lab.InMemory", "Lab.Mongo", "Lab.Kafka", "Lab.Postgres", "Lab.Web", .. Frameworks]);
    }

    [Fact]
    public void Ledger_contracts_depend_on_nothing_of_ours()
    {
        var references = typeof(Lab.Ledger.Contracts.WalletResponse).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        references.ShouldNotContain(name => name.StartsWith("Lab.", StringComparison.Ordinal));
        references.ShouldNotContain(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || name == "Npgsql");
    }

    [Fact]
    public void The_ledger_never_references_another_service()
    {
        foreach (var assembly in new[] { typeof(Lab.Ledger.Domain.Journal).Assembly, typeof(Lab.Ledger.Application.Books).Assembly, typeof(Lab.Ledger.Infrastructure.PostgresJournalStore).Assembly })
        {
            MustNotDependOn(assembly, "Lab.Accounts", "Lab.Transfers", "Lab.Orders", "Lab.Inventory", "Lab.Payments", "Lab.Invoices", "Lab.Notifications", "Lab.Antifraud", "Lab.Identity");
        }
    }

    [Fact]
    public void The_banking_port_and_resilience_depend_on_nothing_of_ours_or_of_any_framework()
    {
        foreach (var assembly in new[] { typeof(Lab.Banking.IBankingProvider).Assembly, typeof(Lab.Resilience.CircuitBreaker).Assembly })
        {
            var references = assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

            references.ShouldNotContain(name => name.StartsWith("Lab.", StringComparison.Ordinal) && name != assembly.GetName().Name);
            references.ShouldNotContain(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || name == "Npgsql" || name == "Confluent.Kafka");
        }
    }

    [Fact]
    public void The_fake_bank_knows_only_the_banking_port()
    {
        MustNotDependOn(typeof(Lab.FakeBank.Api.FakeBankEngine).Assembly,
            "Lab.Ledger", "Lab.Accounts", "Lab.Transfers", "Lab.Orders", "Lab.Identity", "Lab.Web", "Lab.Auth", "Lab.EventSourcing", "Lab.Resilience");
    }

    [Fact]
    public void The_ledger_application_reaches_a_bank_only_through_the_port()
    {
        MustNotDependOn(typeof(Lab.Ledger.Application.Books).Assembly, "Lab.FakeBank", "Lab.Resilience", "System.Net.Http");
    }

    [Fact]
    public void The_bff_session_logic_knows_no_http_framework_store_adapter_or_service()
    {
        MustNotDependOn(typeof(Lab.Bff.SessionService).Assembly,
            ["Lab.Bff.Host", "Lab.Web", "Lab.Identity", "Lab.Accounts", "Lab.Transfers", "Lab.Orders", "Lab.Ledger", "Lab.Mongo", "Lab.Kafka", "Lab.Postgres", .. Frameworks]);
    }

    [Fact]
    public void The_bff_contracts_depend_on_nothing_of_ours()
    {
        typeof(Lab.Bff.Contracts.BffSessionResponse).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ShouldNotContain(name => name.StartsWith("Lab.", StringComparison.Ordinal));
    }

    [Fact]
    public void The_bff_host_reaches_services_only_over_http_never_through_their_code()
    {
        MustNotDependOn(typeof(Lab.Bff.Host.BffHost).Assembly,
            "Lab.Identity", "Lab.Accounts", "Lab.Transfers", "Lab.Orders", "Lab.Inventory", "Lab.Payments", "Lab.Invoices", "Lab.Notifications", "Lab.Antifraud", "Lab.Ledger", "Lab.Mongo", "Lab.Auth");
    }

    [Fact]
    public void The_gateway_reaches_replicas_only_over_http_and_knows_no_service_code_or_store()
    {
        MustNotDependOn(typeof(Lab.Gateway.GatewayHost).Assembly,
            "Lab.Identity", "Lab.Accounts", "Lab.Transfers", "Lab.Orders", "Lab.Inventory", "Lab.Payments", "Lab.Invoices", "Lab.Notifications", "Lab.Antifraud", "Lab.Ledger", "Lab.Bff", "Lab.Mongo", "Lab.Postgres", "Lab.Kafka", "Lab.Auth", "Lab.LegacyMonolith", "Lab.Movements");
    }

    [Fact]
    public void The_movements_domain_never_sees_the_legacy_model_and_the_new_service_never_links_the_monolith()
    {
        var assembly = typeof(Lab.Movements.MovementsHost).Assembly;
        var domain = Types.InAssembly(assembly).That().ResideInNamespace("Lab.Movements.Domain")
            .ShouldNot().HaveDependencyOnAny("Lab.Movements.LegacyAcl", "Lab.LegacyMonolith", "Microsoft.AspNetCore", "System.Net.Http").GetResult();
        domain.IsSuccessful.ShouldBeTrue($"Offenders: {string.Join(", ", domain.FailingTypeNames ?? [])}");
        MustNotDependOn(assembly, "Lab.LegacyMonolith");
        MustNotDependOn(typeof(Lab.LegacyMonolith.LegacyHost).Assembly, "Lab.Movements");
    }
}
