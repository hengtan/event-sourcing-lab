using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lab.TestSupport;

namespace Lab.Transfers.IntegrationTests;

public class TransferTenantQuotaTests
{
    [RequiresInfraFact(5432)]
    public async Task Starting_a_transfer_draws_from_the_tenant_quota_and_a_refusal_creates_no_saga()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: new Dictionary<string, string?>
        {
            ["TenantQuota:Enabled"] = "true",
            ["TenantQuota:WindowSeconds"] = "3600",
            ["TenantQuota:DefaultWriteQuota"] = "2",
        });
        var from = await harness.OpenAccountAsync(1_000m);
        var to = await harness.OpenAccountAsync(0m);
        (await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var refused = await harness.PostTransferAsync(from, to, 10m, Guid.NewGuid());

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 1800);
        var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("title").GetString().ShouldBe("tenant_quota_exceeded");
        body.GetProperty("tenant").GetString().ShouldBe("default");
        (await harness.CountAsync("sagas")).ShouldBe(2);
    }
}
