using System.Net;
using System.Security.Cryptography;
using Lab.Identity.Host;
using Microsoft.Extensions.Configuration;

namespace Lab.Identity.IntegrationTests;

public sealed class PasswordHashingConfigurationTests
{
    private static string NewSecret(int bytes = 32) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));

    private static IConfiguration Config(string environment, Dictionary<string, string?> values)
    {
        values["ASPNETCORE_ENVIRONMENT"] = environment;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Outside_development_a_missing_pepper_stops_the_service(string environment)
    {
        var error = Should.Throw<InvalidOperationException>(() => PasswordHashing.From(Config(environment, [])));

        error.Message.ShouldContain("PasswordHashing:Pepper");
    }

    [Fact]
    public void Outside_development_a_current_key_id_that_is_not_configured_stops_the_service() =>
        Should.Throw<InvalidOperationException>(() => PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Pepper:CurrentKeyId"] = "p2",
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = NewSecret(),
        })));

    [Fact]
    public void A_short_or_non_base64_pepper_stops_the_service_and_the_message_never_carries_the_value()
    {
        var shortSecret = NewSecret(16);
        var shortError = Should.Throw<InvalidOperationException>(() => PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = shortSecret,
        })));
        shortError.Message.ShouldNotContain(shortSecret);

        Should.Throw<InvalidOperationException>(() => PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = "not base64 at all!",
        })));
    }

    [Fact]
    public void Outside_development_parameters_below_the_owasp_floor_stop_the_service() =>
        Should.Throw<InvalidOperationException>(() => PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Argon2:MemoryKiB"] = "1024",
            ["PasswordHashing:Argon2:Iterations"] = "1",
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = NewSecret(),
        })));

    [Fact]
    public void Production_with_a_pepper_uses_the_default_argon2id_parameters_and_the_first_key()
    {
        var hasher = PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p2",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = NewSecret(),
            ["PasswordHashing:Pepper:Keys:1:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:1:Secret"] = NewSecret(),
        }));

        hasher.Parameters.ShouldBe(Argon2Parameters.Default);
        hasher.CurrentKeyId.ShouldBe("p2");
        hasher.Hash("a long enough password").ShouldStartWith("argon2id$v=1$m=65536,t=3,p=4$k=p2$");
    }

    [Fact]
    public void An_empty_previous_key_slot_is_ignored_so_compose_can_leave_it_blank()
    {
        var hasher = PasswordHashing.From(Config("Production", new()
        {
            ["PasswordHashing:Pepper:CurrentKeyId"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Id"] = "p1",
            ["PasswordHashing:Pepper:Keys:0:Secret"] = NewSecret(),
            ["PasswordHashing:Pepper:Keys:1:Id"] = "",
            ["PasswordHashing:Pepper:Keys:1:Secret"] = "",
        }));

        hasher.CurrentKeyId.ShouldBe("p1");
    }

    [Fact]
    public void Development_without_a_pepper_runs_on_an_ephemeral_one() =>
        PasswordHashing.From(Config("Development", [])).CurrentKeyId.ShouldBe("ephemeral");

    [Fact]
    public async Task Over_http_a_new_account_is_stored_as_argon2id_with_the_configured_key()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = $"argon-{Guid.NewGuid():N}@example.com";

        await Harness.RegisterConfirmedAsync(client, email);

        var stored = await factory.Services.StoredPasswordHashAsync(email);
        stored.ShouldStartWith("argon2id$v=1$m=19456,t=2,p=1$k=test$");
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}

internal static class StoredHash
{
    public static async Task<string> StoredPasswordHashAsync(this IServiceProvider services, string email)
    {
        var store = (ICustomerStore)services.GetService(typeof(ICustomerStore))!;
        return (await store.FindByEmailAsync(email, CancellationToken.None))!.PasswordHash;
    }
}
