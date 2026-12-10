using Lab.AgentTools;
using Lab.Auth;

namespace Lab.AgentTools.Tests;

public class AuditAndTokenTests
{
    private static readonly AuthSettings Settings = new(new string('a', 48));

    private static async Task<HashChainedAuditLog> Filled(string? path = null)
    {
        var log = new HashChainedAuditLog(new Clock(DateTimeOffset.UnixEpoch), path);
        for (var i = 0; i < 4; i++)
        {
            await log.AppendAsync(new AuditRecord("agent-7", "uk", "tools/call", "get_wallet_balance", $"{{\"n\":{i}}}", AuditOutcome.Ok, null), default);
        }

        return log;
    }

    [Fact]
    public async Task A_changed_entry_breaks_the_chain()
    {
        var entries = (await (await Filled()).ReadAsync(default)).ToList();
        entries[1] = entries[1] with { Outcome = AuditOutcome.Denied };

        HashChainedAuditLog.Verify(entries).ShouldBeFalse();
    }

    [Fact]
    public async Task A_removed_entry_breaks_the_chain()
    {
        var entries = (await (await Filled()).ReadAsync(default)).ToList();
        entries.RemoveAt(2);

        HashChainedAuditLog.Verify(entries).ShouldBeFalse();
    }

    [Fact]
    public async Task Reordered_entries_break_the_chain()
    {
        var entries = (await (await Filled()).ReadAsync(default)).ToList();
        (entries[0], entries[1]) = (entries[1], entries[0]);

        HashChainedAuditLog.Verify(entries).ShouldBeFalse();
    }

    [Fact]
    public async Task A_log_written_to_a_file_is_picked_up_again_and_keeps_its_chain()
    {
        var path = Path.Combine(Path.GetTempPath(), $"audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            await Filled(path);
            var reopened = new HashChainedAuditLog(new Clock(DateTimeOffset.UnixEpoch), path);
            await reopened.AppendAsync(new AuditRecord("agent-7", "uk", "ping", null, null, AuditOutcome.Ok, null), default);

            (await reopened.ReadAsync(default)).Count.ShouldBe(5);
            (await reopened.VerifyAsync(default)).ShouldBeTrue();
            File.ReadAllLines(path).Length.ShouldBe(5);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_token_carries_the_agent_the_tenant_and_only_the_scopes_it_was_given()
    {
        var service = new AgentTokenService(Settings, TimeProvider.System);
        var token = service.Issue("agent-7", "uk", [AgentScopes.BalanceRead, AgentScopes.StatementRead], TimeSpan.FromMinutes(10));

        var agent = await service.ValidateAsync(token.Value);

        agent.ShouldNotBeNull();
        (agent.AgentId, agent.Tenant).ShouldBe(("agent-7", "uk"));
        agent.Scopes.ShouldBe([AgentScopes.BalanceRead, AgentScopes.StatementRead], ignoreOrder: true);
        agent.Has(AgentScopes.ReconciliationRead).ShouldBeFalse();
    }

    [Fact]
    public async Task An_expired_token_is_refused()
    {
        var clock = new Clock(new DateTimeOffset(2026, 3, 2, 9, 0, 0, TimeSpan.Zero));
        var service = new AgentTokenService(Settings, clock);
        var token = service.Issue("agent-7", "uk", [AgentScopes.BalanceRead], TimeSpan.FromMinutes(10));
        clock.Advance(TimeSpan.FromMinutes(11));

        (await service.ValidateAsync(token.Value)).ShouldBeNull();
    }

    [Fact]
    public async Task A_token_signed_with_another_key_is_refused()
    {
        var forged = new AgentTokenService(new AuthSettings(new string('b', 48)), TimeProvider.System)
            .Issue("agent-7", "uk", [AgentScopes.BalanceRead], TimeSpan.FromMinutes(10));

        (await new AgentTokenService(Settings, TimeProvider.System).ValidateAsync(forged.Value)).ShouldBeNull();
    }

    [Fact]
    public async Task The_platform_tokens_do_not_work_as_agent_tokens_and_the_reverse()
    {
        var platform = new TokenIssuer(Settings, TimeProvider.System).Issue("ops-1", LabRoles.Operator, TimeSpan.FromMinutes(5), "uk");
        var agentService = new AgentTokenService(Settings, TimeProvider.System);
        var agent = agentService.Issue("agent-7", "uk", [AgentScopes.BalanceRead], TimeSpan.FromMinutes(5));

        (await agentService.ValidateAsync(platform.Value)).ShouldBeNull();
        agent.Value.ShouldNotBe(platform.Value);
        var asPlatform = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(agent.Value);
        asPlatform.Audiences.ShouldBe([AgentTokenService.Audience]);
    }

    [Theory]
    [InlineData("", "uk")]
    [InlineData("agent-7", "")]
    public void A_token_needs_an_agent_and_a_tenant(string agent, string tenant) =>
        Should.Throw<ArgumentException>(() => new AgentTokenService(Settings, TimeProvider.System).Issue(agent, tenant, [AgentScopes.BalanceRead], TimeSpan.FromMinutes(5)));

    [Fact]
    public void A_token_needs_a_known_scope_and_a_short_life()
    {
        var service = new AgentTokenService(Settings, TimeProvider.System);

        Should.Throw<ArgumentException>(() => service.Issue("a", "uk", [], TimeSpan.FromMinutes(5)));
        Should.Throw<ArgumentException>(() => service.Issue("a", "uk", ["ledger:everything:write"], TimeSpan.FromMinutes(5)));
        Should.Throw<ArgumentException>(() => service.Issue("a", "uk", [AgentScopes.BalanceRead], TimeSpan.FromHours(2)));
        Should.Throw<ArgumentException>(() => service.Issue("a", "uk", [AgentScopes.BalanceRead], TimeSpan.Zero));
    }
}
