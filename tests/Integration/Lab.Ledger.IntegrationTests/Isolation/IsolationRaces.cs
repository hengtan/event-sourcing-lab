namespace Lab.Ledger.IntegrationTests.Isolation;

/// <summary>
/// The races in this folder open many connections at once. Running their classes one after another keeps the total under the lab
/// Postgres connection limit, which other suites and other processes share.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class IsolationRaces
{
    public const string Name = "Postgres isolation races";
}
