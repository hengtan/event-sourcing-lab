using Lab.Bff;

namespace Lab.Bff.Tests;

public sealed class SessionStoreTests
{
    [Fact]
    public async Task What_the_store_holds_never_contains_a_raw_token_or_the_email()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();

        var payloads = string.Join('\n', rig.Store.RawPayloads);

        payloads.ShouldNotBeEmpty();
        payloads.ShouldNotContain(session.AccessToken);
        payloads.ShouldNotContain(session.RefreshToken);
        payloads.ShouldNotContain("access-secret");
        payloads.ShouldNotContain("refresh-secret");
        payloads.ShouldNotContain("ana@example.com");
        payloads.ShouldContain(session.CustomerId.ToString());
    }

    [Fact]
    public async Task A_compare_and_swap_loses_to_a_newer_version_and_never_resurrects_a_deleted_session()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        var next = session with { AccessToken = "access-secret-9", Version = 2 };

        (await rig.Store.ReplaceAsync(next, expectedVersion: 7, TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldBeFalse();
        (await rig.Store.ReplaceAsync(next, expectedVersion: 1, TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldBeTrue();
        await rig.Store.DeleteAsync(session.Id, CancellationToken.None);
        (await rig.Store.ReplaceAsync(next with { Version = 3 }, expectedVersion: 2, TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldBeFalse();
        (await rig.Store.GetAsync(session.Id, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Touching_a_deleted_session_does_not_bring_it_back()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        await rig.Store.DeleteAsync(session.Id, CancellationToken.None);

        (await rig.Store.TouchAsync(session.Id, rig.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_lock_is_exclusive_until_released()
    {
        var rig = new Rig();

        var first = await rig.Store.TryLockAsync("s", TimeSpan.FromSeconds(5), CancellationToken.None);
        (await rig.Store.TryLockAsync("s", TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldBeNull();
        (await rig.Store.TryLockAsync("other", TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldNotBeNull();
        await first!.DisposeAsync();
        (await rig.Store.TryLockAsync("s", TimeSpan.FromSeconds(5), CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_stored_blob_cannot_be_read_back_with_a_different_key()
    {
        var rig = new Rig();
        var session = await rig.SignInAsync();
        var stolen = new SessionCodec(rig.Cipher).Encode(session);
        var elsewhere = new SessionCodec(new SessionCipher("a-different-key-0123456789abcdefghijkl"));

        elsewhere.Decode(session.Id, stolen).ShouldBeNull();
        new SessionCodec(rig.Cipher).Decode("another-id", stolen).ShouldBeNull();
        new SessionCodec(rig.Cipher).Decode(session.Id, stolen)!.AccessToken.ShouldBe(session.AccessToken);
    }
}
