namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>Gives each test its own schema with the tables it declares, so tests in this folder can run in parallel with everything else.</summary>
public abstract class SchemaTest : IAsyncLifetime
{
    private IsolatedSchema? _schema;

    protected abstract string Prefix { get; }

    protected abstract string Tables { get; }

    protected IsolatedSchema Db => _schema ?? throw new InvalidOperationException("Postgres is not running on localhost:5432.");

    public async Task InitializeAsync()
    {
        if (!IsolatedSchema.Available)
        {
            return;
        }

        _schema = await IsolatedSchema.CreateAsync(Prefix);
        await _schema.ExecuteAsync(Tables);
    }

    public async Task DisposeAsync()
    {
        if (_schema is not null)
        {
            await _schema.DisposeAsync();
        }
    }

    protected static async Task ShouldStayBlockedAsync(Task task)
    {
        var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(400)));
        finished.ShouldNotBe(task, "the second transaction should be waiting on the first one's row lock");
    }
}
