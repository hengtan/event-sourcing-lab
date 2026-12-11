using Lab.SharedKernel;
using Shouldly;

namespace Lab.Identity.Tests;

internal static class ConfirmedRegistration
{
    public const string Marker = "?token=";

    public static string LinkIn(OutgoingEmail mail)
    {
        var start = mail.Body.IndexOf("http", StringComparison.Ordinal);
        var end = mail.Body.IndexOfAny(['\n', '\r', ' '], start);
        return mail.Body[start..(end < 0 ? mail.Body.Length : end)];
    }

    public static string TokenIn(OutgoingEmail mail)
    {
        var start = mail.Body.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length;
        var end = mail.Body.IndexOfAny(['\n', '\r', ' '], start);
        return mail.Body[start..(end < 0 ? mail.Body.Length : end)];
    }

    public static OutgoingEmail LastConfirmation(this InMemoryEmailSender outbox, string email) =>
        outbox.To(email.Trim().ToLowerInvariant()).Last(m => m.Kind == EmailKind.Confirmation);

    public static async Task<Guid> RegisterConfirmedAsync(this IdentityService identity, InMemoryEmailSender outbox, string email, string password, string? tenant = null)
    {
        var registered = await identity.RegisterAsync(email, password, tenant, CancellationToken.None);
        registered.IsSuccess.ShouldBeTrue();
        (await identity.ConfirmEmailAsync(TokenIn(outbox.LastConfirmation(email)), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        return registered.Value;
    }
}
