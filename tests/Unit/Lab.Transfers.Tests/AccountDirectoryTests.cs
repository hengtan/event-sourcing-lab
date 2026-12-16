using System.Net;
using System.Text;
using Lab.SharedKernel;
using Lab.Transfers.Host;

namespace Lab.Transfers.Tests;

/// <summary>
/// A transfer records its currency when it starts, so its money can later be counted in minor units. Only an account answer gives that
/// currency: anything else refuses the start with a status the caller can act on, and never starts a transfer whose money cannot be counted.
/// </summary>
public class AccountDirectoryTests
{
    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused.");
    }

    private static HttpAccountDirectory Directory(HttpMessageHandler handler) => new(new HttpClient(handler) { BaseAddress = new Uri("http://accounts.test") });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_currency_comes_from_the_account_and_the_lookup_only_reads()
    {
        var id = Guid.NewGuid();
        var handler = new Answering(_ => Json(HttpStatusCode.OK,
            $$"""{"accountId":"{{id}}","holderId":"{{Guid.NewGuid()}}","currency":"JPY","balance":10,"version":2,"tenantId":"acme"}"""));

        var currency = await Directory(handler).CurrencyOfAsync(id, default);

        currency.Value.ShouldBe("JPY");
        handler.Methods.ShouldBe([HttpMethod.Get]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, ErrorType.NotFound, "account.not_found")]
    [InlineData(HttpStatusCode.Forbidden, ErrorType.Forbidden, "transfer.forbidden")]
    [InlineData(HttpStatusCode.ServiceUnavailable, ErrorType.Unavailable, "accounts.unavailable")]
    [InlineData(HttpStatusCode.TooManyRequests, ErrorType.Unavailable, "accounts.unavailable")]
    public async Task An_answer_that_is_not_an_account_refuses_the_start(HttpStatusCode status, ErrorType type, string code)
    {
        var result = await Directory(new Answering(_ => new HttpResponseMessage(status))).CurrencyOfAsync(Guid.NewGuid(), default);

        result.Error.Type.ShouldBe(type);
        result.Error.Code.ShouldBe(code);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 7, 7)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 120, 30)]
    [InlineData(HttpStatusCode.TooManyRequests, 0, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, 1)]
    public async Task An_accounts_service_that_asks_to_wait_passes_its_wait_on_within_bounds(HttpStatusCode status, int? askedSeconds, int waitSeconds)
    {
        var handler = new Answering(_ =>
        {
            var answer = new HttpResponseMessage(status);
            if (askedSeconds is { } seconds)
            {
                answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            }

            return answer;
        });

        var result = await Directory(handler).CurrencyOfAsync(Guid.NewGuid(), default);

        result.Error.Code.ShouldBe("accounts.unavailable");
        result.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(waitSeconds));
    }

    [Theory]
    [InlineData("""{"accountId":"00000000-0000-0000-0000-000000000001"}""")]
    [InlineData("not json")]
    public async Task An_account_answer_without_a_currency_is_unavailable_and_asks_to_retry(string body)
    {
        var result = await Directory(new Answering(_ => Json(HttpStatusCode.OK, body))).CurrencyOfAsync(Guid.NewGuid(), default);

        result.Error.ShouldBe(HttpAccountDirectory.AccountUnavailable);
        result.Error.RetryAfter.ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task An_unreachable_accounts_service_is_unavailable_and_asks_to_retry()
    {
        var result = await Directory(new Unreachable()).CurrencyOfAsync(Guid.NewGuid(), default);

        result.Error.ShouldBe(HttpAccountDirectory.AccountUnavailable);
    }
}
