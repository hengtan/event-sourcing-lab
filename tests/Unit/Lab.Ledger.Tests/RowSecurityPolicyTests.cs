using Lab.Ledger.Infrastructure;

namespace Lab.Ledger.Tests;

/// <summary>
/// The comparison the startup check makes between the policy Postgres prints back and the one the migration writes. The texts below are
/// what <c>pg_get_expr</c> prints on Postgres 16, line breaks included; the integration tests read the same texts from a migrated database.
/// </summary>
public sealed class RowSecurityPolicyTests
{
    private const string Tenant = "(tenant_id = NULLIF(current_setting('lab.tenant'::text, true), ''::text))";
    private const string PostingTenant = "(split_part(account, ':'::text, 1) = NULLIF(current_setting('lab.tenant'::text, true), ''::text))";
    private const string PostingCheck = "((split_part(account, ':'::text, 1) = NULLIF(current_setting('lab.tenant'::text, true), ''::text)) AND (EXISTS ( SELECT 1\n   FROM ledger_journals j\n  WHERE (j.id = ledger_postings.journal_id))))";

    [Theory]
    [InlineData("ledger_journals")]
    [InlineData("ledger_balances")]
    [InlineData("ledger_ops_items")]
    public void The_policy_the_migration_writes_on_a_tenant_column_passes(string table) =>
        LedgerRowSecurity.IsTheMigrationsOwn(table, Tenant, Tenant).ShouldBeTrue();

    [Fact]
    public void The_postings_policy_the_migration_writes_passes_whatever_whitespace_Postgres_puts_in_the_subquery()
    {
        LedgerRowSecurity.IsTheMigrationsOwn("ledger_postings", PostingTenant, PostingCheck).ShouldBeTrue();
        LedgerRowSecurity.IsTheMigrationsOwn("ledger_postings", PostingTenant, PostingCheck.Replace("\n  ", " ", StringComparison.Ordinal)).ShouldBeTrue();
    }

    public static TheoryData<string, string?, string?> Weakened => new()
    {
        { "ledger_balances", "(tenant_id <> NULLIF(current_setting('lab.tenant'::text, true), ''::text))", Tenant },
        { "ledger_journals", "(NOT (tenant_id IS DISTINCT FROM NULLIF(current_setting('lab.tenant'::text, true), ''::text)))", Tenant },
        { "ledger_journals", "(tenant_id IS DISTINCT FROM NULLIF(current_setting('lab.tenant'::text, true), ''::text))", Tenant },
        { "ledger_ops_items", Tenant, "((tenant_id = NULLIF(current_setting('lab.tenant'::text, true), ''::text)) OR true)" },
        { "ledger_ops_items", Tenant, "true" },
        { "ledger_balances", "(tenant_id = COALESCE(NULLIF(current_setting('lab.tenant'::text, true), ''::text), tenant_id))", Tenant },
        { "ledger_postings", PostingTenant, PostingTenant },
        { "ledger_postings", PostingTenant, "((split_part(account, ':'::text, 1) = NULLIF(current_setting('lab.tenant'::text, true), ''::text)) AND (EXISTS ( SELECT 1\n   FROM ledger_postings j\n  WHERE (j.journal_id = ledger_postings.journal_id))))" },
        { "ledger_balances", null, Tenant },
        { "ledger_balances", Tenant, null },
    };

    [Theory]
    [MemberData(nameof(Weakened))]
    public void A_policy_that_differs_from_the_migrations_own_in_any_part_fails(string table, string? actualUsing, string? actualCheck) =>
        LedgerRowSecurity.IsTheMigrationsOwn(table, actualUsing, actualCheck).ShouldBeFalse();
}
