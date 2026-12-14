using System.Net;
using System.Text;
using Lab.Transfers.Host;

namespace Lab.Transfers.Tests;

/// <summary>
/// The saga compensates a refusal and retries an exception. Every answer that does not say for sure that Accounts refused must be an
/// exception, or the saga would refund money whose credit may still land.
/// </summary>
public class AccountsGatewayFailClosedTests
{
    private sealed class Answering(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(answer());
        }
    }

    private sealed class TimesOutAfterSend : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("Sent, and no answer came back in time.");
    }

    private static HttpAccountsGateway Gateway(HttpMessageHandler handler) => new(new HttpClient(handler) { BaseAddress = new Uri("http://accounts.test") });

    private static HttpResponseMessage Problem(HttpStatusCode status, string title) =>
        new(status) { Content = new StringContent($$"""{"title":"{{title}}","detail":"x"}""", Encoding.UTF8, "application/problem+json") };

    [Fact]
    public async Task A_write_still_running_under_the_same_key_is_retried_and_never_compensated()
    {
        var gateway = Gateway(new Answering(() => Problem(HttpStatusCode.Conflict, "idempotency.in_progress")));

        await Should.ThrowAsync<HttpRequestException>(() => gateway.CreditAsync(Guid.NewGuid(), 10m, "saga:credit", default));
    }

    [Fact]
    public async Task A_timeout_after_the_credit_went_out_is_retried_and_never_compensated()
    {
        var gateway = Gateway(new TimesOutAfterSend());

        await Should.ThrowAsync<HttpRequestException>(() => gateway.CreditAsync(Guid.NewGuid(), 10m, "saga:credit", default));
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task A_status_that_is_neither_success_nor_refusal_is_retried(HttpStatusCode status)
    {
        var gateway = Gateway(new Answering(() => new HttpResponseMessage(status)));

        await Should.ThrowAsync<HttpRequestException>(() => gateway.DebitAsync(Guid.NewGuid(), Guid.NewGuid(), 10m, "saga:debit", default));
    }

    [Fact]
    public async Task A_genuine_refusal_is_still_a_business_outcome()
    {
        var gateway = Gateway(new Answering(() => Problem(HttpStatusCode.UnprocessableEntity, "account.insufficient_funds")));

        var result = await gateway.DebitAsync(Guid.NewGuid(), Guid.NewGuid(), 10m, "saga:debit", default);

        result.Error.Code.ShouldBe("account.insufficient_funds");
    }
}
