namespace Lab.Messaging;

/// <summary>A transaction as the application sees it. The business write and the events it emits commit together.</summary>
public interface IUnitOfWork
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct);
}
