namespace Lab.Messaging;

public interface IInbox
{
    /// <summary>Returns true only the first time a message is seen by a consumer.</summary>
    Task<bool> TryRegisterAsync(Guid messageId, string consumer, CancellationToken ct);

    /// <summary>Undoes a registration whose work failed, so the redelivery is processed instead of skipped.</summary>
    Task ForgetAsync(Guid messageId, string consumer, CancellationToken ct);
}

public static class InboxExtensions
{
    public static async Task<bool> RunOnceAsync(
        this IInbox inbox, Guid messageId, string consumer, Func<Task> work, CancellationToken ct)
    {
        if (!await inbox.TryRegisterAsync(messageId, consumer, ct))
        {
            return false;
        }

        try
        {
            await work();
        }
        catch
        {
            await inbox.ForgetAsync(messageId, consumer, CancellationToken.None);
            throw;
        }

        return true;
    }
}
