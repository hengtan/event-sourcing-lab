using System.Text;
using System.Text.Json;
using Lab.Banking;

namespace Lab.FakeBank.Api;

public sealed class HttpWebhookSink(IHttpClientFactory clients, IConfiguration configuration) : IWebhookSink
{
    public const string ClientName = "webhook";

    public async Task<bool> DeliverAsync(string body, string signature, CancellationToken ct)
    {
        var url = configuration["Webhook:Url"];
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add(WebhookSignature.Header, signature);
            using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }
}

/// <summary>Delivers queued webhooks on a timer. Tests call <see cref="RoundAsync"/> directly to stay deterministic.</summary>
public sealed class WebhookDispatcher(FakeBankEngine bank, IWebhookSink sink, TimeProvider time, IConfiguration configuration) : BackgroundService
{
    public Task<int> RoundAsync(CancellationToken ct) =>
        bank.DrainAsync(sink, evt =>
        {
            var body = JsonSerializer.Serialize(evt, BankJson.Options);
            return (body, WebhookSignature.Sign(configuration["Webhook:Secret"] ?? "dev-webhook-secret", time.GetUtcNow(), body));
        }, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(configuration.GetValue("Dispatch:IntervalMs", 250));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RoundAsync(stoppingToken);
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
