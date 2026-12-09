using System.Security.Cryptography;
using Lab.InMemory;
using Lab.Privacy;

namespace Lab.BuildingBlocks.Tests;

public class PrivacyTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static (PersonalDataProtector Protector, InMemoryKeyStore Keys) NewProtector()
    {
        var keys = new InMemoryKeyStore();
        return (new PersonalDataProtector(keys), keys);
    }

    [Fact]
    public async Task A_protected_value_reveals_back_to_the_original()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();

        var value = await protector.ProtectAsync(subject, "ana@example.com", Ct);

        value.ShouldStartWith("pii:v1:");
        value.ShouldNotContain("ana@example.com");
        (await protector.RevealAsync(subject, value, Ct)).ShouldBe("ana@example.com");
    }

    [Fact]
    public async Task The_same_text_protected_twice_gives_different_ciphertext()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();

        var first = await protector.ProtectAsync(subject, "ana@example.com", Ct);
        var second = await protector.ProtectAsync(subject, "ana@example.com", Ct);

        first.ShouldNotBe(second);
    }

    [Fact]
    public async Task Erasing_the_subject_makes_every_ciphertext_unreadable_at_once()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();
        var a = await protector.ProtectAsync(subject, "ana@example.com", Ct);
        var b = await protector.ProtectAsync(subject, "ana.work@example.com", Ct);

        (await protector.EraseAsync(subject, Ct)).ShouldBeTrue();

        (await protector.RevealAsync(subject, a, Ct)).ShouldBeNull();
        (await protector.RevealAsync(subject, b, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Erasing_is_idempotent_and_does_not_touch_other_subjects()
    {
        var (protector, _) = NewProtector();
        var ana = Guid.NewGuid();
        var bia = Guid.NewGuid();
        var forBia = await protector.ProtectAsync(bia, "bia@example.com", Ct);
        await protector.ProtectAsync(ana, "ana@example.com", Ct);

        (await protector.EraseAsync(ana, Ct)).ShouldBeTrue();
        (await protector.EraseAsync(ana, Ct)).ShouldBeFalse();

        (await protector.RevealAsync(bia, forBia, Ct)).ShouldBe("bia@example.com");
    }

    [Fact]
    public async Task A_subject_that_comes_back_after_erasure_gets_a_new_key_and_the_old_data_stays_unreadable()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();
        var old = await protector.ProtectAsync(subject, "ana@example.com", Ct);
        await protector.EraseAsync(subject, Ct);

        var fresh = await protector.ProtectAsync(subject, "ana@example.com", Ct);

        (await protector.RevealAsync(subject, fresh, Ct)).ShouldBe("ana@example.com");
        await Should.ThrowAsync<CryptographicException>(() => protector.RevealAsync(subject, old, Ct));
    }

    [Fact]
    public async Task A_ciphertext_copied_under_another_subject_does_not_open()
    {
        var (protector, _) = NewProtector();
        var ana = Guid.NewGuid();
        var bia = Guid.NewGuid();
        var value = await protector.ProtectAsync(ana, "ana@example.com", Ct);
        await protector.ProtectAsync(bia, "bia@example.com", Ct);

        await Should.ThrowAsync<CryptographicException>(() => protector.RevealAsync(bia, value, Ct));
    }

    [Fact]
    public async Task A_tampered_ciphertext_is_rejected()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();
        var value = await protector.ProtectAsync(subject, "ana@example.com", Ct);
        var bytes = Convert.FromBase64String(value["pii:v1:".Length..]);
        bytes[^1] ^= 0x01;

        await Should.ThrowAsync<CryptographicException>(
            () => protector.RevealAsync(subject, "pii:v1:" + Convert.ToBase64String(bytes), Ct));
    }

    [Fact]
    public async Task A_value_that_was_never_protected_is_refused_instead_of_passed_through()
    {
        var (protector, _) = NewProtector();

        await Should.ThrowAsync<FormatException>(() => protector.RevealAsync(Guid.NewGuid(), "ana@example.com", Ct));
    }

    [Fact]
    public async Task Concurrent_first_use_of_a_subject_settles_on_one_key()
    {
        var (protector, _) = NewProtector();
        var subject = Guid.NewGuid();

        var values = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => protector.ProtectAsync(subject, "ana@example.com", Ct)));

        foreach (var value in values)
        {
            (await protector.RevealAsync(subject, value, Ct)).ShouldBe("ana@example.com");
        }
    }
}
