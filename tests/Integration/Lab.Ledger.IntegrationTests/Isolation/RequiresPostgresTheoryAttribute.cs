namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>A theory that is skipped, not passed, when Postgres is not listening on localhost:5432.</summary>
public sealed class RequiresPostgresTheoryAttribute : TheoryAttribute
{
    public RequiresPostgresTheoryAttribute()
    {
        if (!IsolatedSchema.Available)
        {
            Skip = "Infrastructure not running: localhost:5432 refused the connection (run `make up-infra`).";
        }
    }
}
