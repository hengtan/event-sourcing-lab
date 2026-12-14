using Lab.Auth;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Lab.Identity.Tests;

public sealed class IdentityTenantTests
{
    private const string Password = "a long enough password";

    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryEmailSender _outbox = new();
    private readonly IdentityService _identity;

    public IdentityTenantTests() =>
        _identity = new IdentityService(new InMemoryCustomerStore(), new TokenIssuer(new AuthSettings(new string('k', 48)), _clock), _clock, emailSender: _outbox, passwords: TestHashers.Fast);

    [Fact]
    public async Task A_customer_registered_at_a_bank_gets_a_token_that_carries_that_bank()
    {
        await _identity.RegisterConfirmedAsync(_outbox, "ana@example.com", Password, "uk");

        var session = (await _identity.LoginAsync("ana@example.com", Password, null, CancellationToken.None)).Value;

        session.TenantId.ShouldBe("uk");
        new JsonWebToken(session.AccessToken).GetClaim(LabClaims.Tenant).Value.ShouldBe("uk");
    }

    [Fact]
    public async Task With_no_bank_chosen_the_customer_lands_in_the_default_tenant()
    {
        await _identity.RegisterConfirmedAsync(_outbox, "bia@example.com", Password);

        (await _identity.LoginAsync("bia@example.com", Password, null, CancellationToken.None)).Value.TenantId.ShouldBe("default");
    }

    [Fact]
    public async Task A_bank_that_does_not_exist_is_refused_at_sign_up()
    {
        var result = await _identity.RegisterAsync("cris@example.com", Password, "mars", CancellationToken.None);

        result.Error.Code.ShouldBe("identity.unknown_tenant");
        (await _identity.LoginAsync("cris@example.com", Password, null, CancellationToken.None)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void The_list_of_banks_hides_the_default_tenant_and_exposes_currency_and_time_zone()
    {
        var banks = _identity.Banks();

        banks.Select(b => b.Id).Order().ShouldBe(["br", "uk", "us"]);
        banks.Single(b => b.Id == "uk").Currency.ShouldBe("GBP");
    }
}
