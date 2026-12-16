using System.Net;
using System.Net.Http.Json;
using Lab.Accounts.Contracts;
using Lab.Transfers.Application;
using Lab.Transfers.Contracts;
using Lab.Transfers.Host;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Lab.Transfers.IntegrationTests;

/// <summary>The real Accounts service (in memory) and the real Transfers service with its saga in Postgres. Stopping and restarting Transfers is a first-class operation.</summary>
internal sealed class TransferHarness : IAsyncDisposable
{
    private const string Admin = "Host=localhost;Port=5432;Username=lab;Password=lab;Database=ledger";

    private readonly WebApplicationFactory<Program> _accountsHost = new();
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private WebApplication? _transfersHost;
    private WebApplication? _peerHost;

    public TransferHarness() => Accounts = _accountsHost.CreateClient();

    public HttpClient Accounts { get; }

    public HttpClient Transfers { get; private set; } = null!;

    public IServiceProvider TransferServices => _transfersHost?.Services ?? throw new InvalidOperationException("Transfers is not running.");

    public async Task StartTransfersAsync(Func<IAccountsGateway, IAccountsGateway>? decorate = null, IReadOnlyDictionary<string, string?>? extra = null)
    {
        _transfersHost = await StartHostAsync(decorate, extra);
        Transfers = _transfersHost.GetTestClient();
    }

    /// <summary>A second Transfers replica on the same database, as a deployment with two replicas would run. Stopped with the harness.</summary>
    public async Task<HttpClient> StartPeerAsync(Func<IAccountsGateway, IAccountsGateway>? decorate = null, IReadOnlyDictionary<string, string?>? extra = null)
    {
        _peerHost = await StartHostAsync(decorate, extra);
        return _peerHost.GetTestClient();
    }

    private async Task<WebApplication> StartHostAsync(Func<IAccountsGateway, IAccountsGateway>? decorate, IReadOnlyDictionary<string, string?>? extra)
    {
        var config = new Dictionary<string, string?>
        {
            ["Postgres:Database"] = $"transfers_{_suffix}",
            ["Transfers:RetryAttempts"] = "3",
            [Lab.Auth.AuthExtensions.OpenWhenUnconfiguredSetting] = "true",
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            config[key] = value;
        }

        var host = TransfersService.Build([], new HostOverrides(
            Config: config,
            WebHost: host => host.UseTestServer(),
            Services: services =>
            {
                services.RemoveAll<IAccountsGateway>();
                services.AddSingleton<IAccountsGateway>(_ =>
                {
                    IAccountsGateway real = new HttpAccountsGateway(_accountsHost.CreateDefaultClient(new CorrelationPropagationHandler()));
                    return decorate?.Invoke(real) ?? real;
                });
                services.RemoveAll<IAccountDirectory>();
                services.AddSingleton<IAccountDirectory>(_ => new HttpAccountDirectory(_accountsHost.CreateDefaultClient(new CorrelationPropagationHandler())));
            }));
        await host.StartAsync();
        return host;
    }

    public async Task StopTransfersAsync()
    {
        if (_transfersHost is null)
        {
            return;
        }

        await _transfersHost.StopAsync();
        await _transfersHost.DisposeAsync();
        _transfersHost = null;
    }

    public async Task<Guid> OpenAccountAsync(decimal initialBalance, string currency = "BRL")
    {
        var response = await Send(Accounts, HttpMethod.Post, "/accounts", new OpenAccountRequest(Guid.NewGuid(), currency));
        var id = (await response.Content.ReadFromJsonAsync<AccountResponse>())!.AccountId;
        if (initialBalance > 0)
        {
            (await Send(Accounts, HttpMethod.Post, $"/accounts/{id}/deposits", new MoneyRequest(initialBalance))).EnsureSuccessStatusCode();
        }

        return id;
    }

    public async Task<AccountResponse> LedgerAsync(Guid accountId) =>
        (await Accounts.GetFromJsonAsync<AccountResponse>($"/accounts/{accountId}/ledger"))!;

    public async Task<Guid> StartTransferAsync(Guid from, Guid to, decimal amount, Guid? transferId = null, string? correlationId = null)
    {
        var id = transferId ?? Guid.NewGuid();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(new StartTransferRequest(from, to, amount)) };
        request.Headers.Add("Idempotency-Key", id.ToString());
        if (correlationId is not null)
        {
            request.Headers.Add("X-Correlation-Id", correlationId);
        }

        var response = await Transfers.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        return (await response.Content.ReadFromJsonAsync<TransferResponse>())!.TransferId;
    }

    public async Task<HttpResponseMessage> PostTransferAsync(Guid from, Guid to, decimal amount, Guid transferId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/transfers") { Content = JsonContent.Create(new StartTransferRequest(from, to, amount)) };
        request.Headers.Add("Idempotency-Key", transferId.ToString());
        return await Transfers.SendAsync(request);
    }

    public async Task<TransferResponse?> TransferAsync(Guid id)
    {
        var response = await Transfers.GetAsync($"/transfers/{id}");
        return response.StatusCode == HttpStatusCode.NotFound ? null : await response.Content.ReadFromJsonAsync<TransferResponse>();
    }

    public async Task<IReadOnlyList<Lab.EventSourcing.StoredEvent>> AccountEventsAsync(Guid accountId) =>
        await _accountsHost.Services.GetRequiredService<Lab.EventSourcing.IEventStore>()
            .ReadStreamAsync(Lab.EventSourcing.StreamId.For("account", accountId), 0, default);

    public async Task<string?> SagaCorrelationAsync(Guid sagaId)
    {
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Admin) { Database = $"transfers_{_suffix}" }.ConnectionString);
        await using var command = source.CreateCommand("SELECT correlation_id FROM sagas WHERE id = @id");
        command.Parameters.AddWithValue("id", sagaId);
        return await command.ExecuteScalarAsync() as string;
    }

    public async Task<long> CountAsync(string table)
    {
        await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Admin) { Database = $"transfers_{_suffix}" }.ConnectionString);
        await using var command = source.CreateCommand($"SELECT count(*) FROM {table}");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        if (_peerHost is not null)
        {
            await _peerHost.StopAsync();
            await _peerHost.DisposeAsync();
        }

        await StopTransfersAsync();
        Accounts.Dispose();
        await _accountsHost.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var admin = NpgsqlDataSource.Create(Admin);
        await using var drop = admin.CreateCommand($"DROP DATABASE IF EXISTS \"transfers_{_suffix}\" WITH (FORCE)");
        await drop.ExecuteNonQueryAsync();
    }

    private static async Task<HttpResponseMessage> Send<T>(HttpClient client, HttpMethod method, string url, T body)
    {
        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return response;
    }
}
