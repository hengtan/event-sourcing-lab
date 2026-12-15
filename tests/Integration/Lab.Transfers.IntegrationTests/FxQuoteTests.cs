using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lab.Auth;
using Lab.TestSupport;
using Lab.Transfers.Contracts;

namespace Lab.Transfers.IntegrationTests;

public class FxQuoteTests
{
    private static readonly AuthSettings Settings = new(new string('f', 48));

    private static string CustomerToken() =>
        new TokenIssuer(Settings, TimeProvider.System).Issue("alice", LabRoles.Customer, TimeSpan.FromMinutes(5), "default").Value;

    private static Dictionary<string, string?> Config(int timeoutMs, params (string Name, int LatencyMs, int SpreadBps, string Behavior)[] providers)
    {
        var config = new Dictionary<string, string?>
        {
            ["Auth:SigningKey"] = Settings.SigningKey,
            ["RateLimit:Global:Permit"] = "600",
            ["Fx:PerProviderTimeoutMs"] = timeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        for (var i = 0; i < providers.Length; i++)
        {
            config[$"Fx:Providers:{i}:Name"] = providers[i].Name;
            config[$"Fx:Providers:{i}:LatencyMs"] = providers[i].LatencyMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
            config[$"Fx:Providers:{i}:SpreadBps"] = providers[i].SpreadBps.ToString(System.Globalization.CultureInfo.InvariantCulture);
            config[$"Fx:Providers:{i}:Behavior"] = providers[i].Behavior;
        }

        return config;
    }

    private static async Task<HttpResponseMessage> QuoteAsync(TransferHarness harness, string query, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/fx/quotes?{query}");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await harness.Transfers.SendAsync(request);
    }

    [RequiresInfraFact(5432)]
    public async Task The_endpoint_answers_in_about_the_slowest_provider_and_picks_the_smallest_spread()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Config(5_000, ("alpha", 200, 40, "Answer"), ("bravo", 400, 10, "Answer"), ("charlie", 600, 25, "Answer")));
        var token = CustomerToken();
        (await QuoteAsync(harness, "from=USD&to=BRL&amountMinor=1", token)).EnsureSuccessStatusCode();

        var watch = Stopwatch.StartNew();
        var response = await QuoteAsync(harness, "from=usd&to=brl&amountMinor=10000", token);
        watch.Stop();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var quote = (await response.Content.ReadFromJsonAsync<FxQuoteResponse>())!;
        quote.Provider.ShouldBe("bravo");
        quote.RateMicros.ShouldBe(5_430_000L * 9_990 / 10_000);
        quote.ConvertedMinor.ShouldBe(54_245);
        quote.Providers.ShouldAllBe(p => p.Status == "quoted");
        watch.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(580));
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(1_000), "200 + 400 + 600 = 1200 ms would mean the providers were awaited one after another");
    }

    [RequiresInfraFact(5432)]
    public async Task A_hanging_and_a_failing_provider_do_not_stop_the_quote_and_are_reported()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Config(300, ("alpha", 50, 40, "Answer"), ("bravo", 0, 0, "Hang"), ("charlie", 10, 0, "Fail")));

        var watch = Stopwatch.StartNew();
        var response = await QuoteAsync(harness, "from=USD&to=BRL&amountMinor=10000", CustomerToken());
        watch.Stop();

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var quote = (await response.Content.ReadFromJsonAsync<FxQuoteResponse>())!;
        quote.Provider.ShouldBe("alpha");
        quote.Providers.Single(p => p.Provider == "bravo").Status.ShouldBe("timed_out");
        quote.Providers.Single(p => p.Provider == "charlie").Status.ShouldBe("failed");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2));
    }

    [RequiresInfraFact(5432)]
    public async Task No_answer_in_time_is_a_503_with_retry_after_and_bad_input_is_a_400()
    {
        await using var harness = new TransferHarness();
        await harness.StartTransfersAsync(extra: Config(100, ("alpha", 0, 0, "Hang"), ("bravo", 0, 0, "Fail")));
        var token = CustomerToken();

        var none = await QuoteAsync(harness, "from=USD&to=BRL&amountMinor=10000", token);
        none.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        none.Headers.RetryAfter.ShouldNotBeNull();

        (await QuoteAsync(harness, "from=USD&to=USD&amountMinor=10000", token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await QuoteAsync(harness, "from=USD&to=BRL&amountMinor=0", token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await QuoteAsync(harness, "from=USD&to=BRL&amountMinor=10000", null)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
