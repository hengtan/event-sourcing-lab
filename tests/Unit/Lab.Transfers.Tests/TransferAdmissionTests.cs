using System.Text.Json;
using Lab.InMemory;
using Lab.Sagas;
using Lab.Transfers.Application;
using Lab.Transfers.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Lab.Transfers.Tests;

public sealed class TransferAdmissionTests
{
    private static SagaInstance Saga(Guid id, string tenant, SagaStatus status = SagaStatus.Running) =>
        new(id, TransferSaga.Name, status, 0, -1, JsonSerializer.Serialize(new TransferContext(id, Guid.NewGuid(), Guid.NewGuid(), 1m, tenant)), 0, null, [], DateTimeOffset.UtcNow);

    private static async Task<InMemorySagaStateStore> StoreWithAsync(params (string Tenant, SagaStatus Status)[] sagas)
    {
        var store = new InMemorySagaStateStore();
        foreach (var (tenant, status) in sagas)
        {
            await store.SaveAsync(Saga(Guid.NewGuid(), tenant, status), default);
        }

        return store;
    }

    private static TransferAdmission Admission(ISagaStateStore store, int global, int perTenant) =>
        new(new TransferAdmissionSettings(global, perTenant, 7), store);

    private static async Task<(int Status, string? RetryAfter, string Body)> RunAsync(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder().Build().Services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, context.Response.Headers.RetryAfter.ToString(), await new StreamReader(context.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Below_both_caps_a_new_transfer_is_admitted()
    {
        var store = await StoreWithAsync(("a", SagaStatus.Running), ("a", SagaStatus.Running));

        (await Admission(store, 3, 3).RefuseAsync(Guid.NewGuid(), "a", default)).ShouldBeNull();
    }

    [Fact]
    public async Task At_the_global_cap_a_new_transfer_is_refused_with_503_and_retry_after()
    {
        var store = await StoreWithAsync(("a", SagaStatus.Running), ("b", SagaStatus.Compensating));

        var refused = await Admission(store, 2, 0).RefuseAsync(Guid.NewGuid(), "c", default);

        refused.ShouldNotBeNull();
        var (status, retry, body) = await RunAsync(refused);
        status.ShouldBe(503);
        retry.ShouldBe("7");
        body.ShouldContain("service_saturated");
    }

    [Fact]
    public async Task One_tenant_at_its_cap_is_refused_while_another_tenant_is_not()
    {
        var store = await StoreWithAsync(("a", SagaStatus.Running), ("a", SagaStatus.Running), ("b", SagaStatus.Running));
        var admission = Admission(store, 0, 2);

        (await admission.RefuseAsync(Guid.NewGuid(), "a", default)).ShouldNotBeNull();
        (await admission.RefuseAsync(Guid.NewGuid(), "b", default)).ShouldBeNull();
    }

    [Fact]
    public async Task Finished_transfers_do_not_count_against_the_cap()
    {
        var store = await StoreWithAsync(
            ("a", SagaStatus.Completed), ("a", SagaStatus.Compensated), ("a", SagaStatus.NeedsAttention), ("a", SagaStatus.Running));

        (await Admission(store, 2, 2).RefuseAsync(Guid.NewGuid(), "a", default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_key_that_was_already_accepted_is_never_refused_even_when_full()
    {
        var store = new InMemorySagaStateStore();
        var known = Guid.NewGuid();
        await store.SaveAsync(Saga(known, "a"), default);
        await store.SaveAsync(Saga(Guid.NewGuid(), "a"), default);
        var admission = Admission(store, 1, 1);

        (await admission.RefuseAsync(known, "a", default)).ShouldBeNull();
        (await admission.RefuseAsync(Guid.NewGuid(), "a", default)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Zero_turns_both_caps_off()
    {
        var store = await StoreWithAsync(("a", SagaStatus.Running), ("a", SagaStatus.Running));

        (await Admission(store, 0, 0).RefuseAsync(Guid.NewGuid(), "a", default)).ShouldBeNull();
    }

    [Fact]
    public void Settings_come_from_configuration_with_safe_defaults_and_reject_nonsense()
    {
        var defaults = TransferAdmissionSettings.From(new ConfigurationBuilder().Build());
        (defaults.MaxInFlight, defaults.MaxInFlightPerTenant, defaults.RetryAfterSeconds).ShouldBe((5000, 2000, 5));

        var bad = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Transfers:Admission:MaxInFlight"] = "-1" }).Build();
        Should.Throw<InvalidOperationException>(() => TransferAdmissionSettings.From(bad));
    }

    [Fact]
    public async Task The_in_memory_count_stops_at_the_limit()
    {
        var store = await StoreWithAsync(("a", SagaStatus.Running), ("a", SagaStatus.Running), ("a", SagaStatus.Running));

        (await store.CountOpenAsync(null, 2, default)).ShouldBe(2);
        (await store.CountOpenAsync("a", 10, default)).ShouldBe(3);
        (await store.CountOpenAsync("z", 10, default)).ShouldBe(0);
    }
}
