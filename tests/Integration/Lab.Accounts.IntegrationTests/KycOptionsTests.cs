using Lab.Accounts.Application;
using Lab.Accounts.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Accounts.IntegrationTests;

public sealed class KycOptionsTests
{
    private static IServiceCollection Configure(params (string Key, string Value)[] settings) =>
        new ServiceCollection().AddKycDocuments(
            new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build());

    [Fact]
    public void A_maximum_size_that_needs_more_parts_than_s3_accepts_is_refused_at_startup()
    {
        var limit = KycDocumentOptions.MinPartSize * KycDocumentOptions.MaxParts;

        Should.NotThrow(() => Configure(("Kyc:MaxBytes", limit.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        Should.Throw<InvalidOperationException>(() => Configure(("Kyc:MaxBytes", (limit + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))))
            .Message.ShouldContain("Kyc:MaxBytes");
    }

    [Fact]
    public void A_part_smaller_than_the_s3_minimum_is_refused_at_startup() =>
        Should.Throw<InvalidOperationException>(() => Configure(("Kyc:PartSizeBytes", "1024"))).Message.ShouldContain("Kyc:PartSizeBytes");
}
