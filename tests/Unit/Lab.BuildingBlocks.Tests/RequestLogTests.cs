using System.Collections.Concurrent;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Lab.BuildingBlocks.Tests;

public sealed record CapturedLog(string Category, LogLevel Level, string Message, IReadOnlyDictionary<string, object?> State, IReadOnlyDictionary<string, object?> Scopes);

public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<CapturedLog> Logs { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Capturing(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class Capturing(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner.scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    values[key] = value;
                }
            }

            var scoped = new Dictionary<string, object?>();
            owner.scopes.ForEachScope((scope, into) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object>> items)
                {
                    foreach (var (key, value) in items)
                    {
                        into[key] = value;
                    }
                }
            }, scoped);

            owner.Logs.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception), values, scoped));
        }
    }
}

public sealed class RequestLogTests
{
    private static async Task<(IReadOnlyList<CapturedLog> Logs, HttpResponseMessage Last)> CallAsync(params (string Path, string? Correlation)[] calls)
    {
        var capture = new CapturingLoggerProvider();
        var app = ServiceHost.Build([], (_, _) => { }, a =>
            {
                a.MapGet("/accounts/{id:guid}", (Guid id) => Results.Ok(new { id })).AllowAnonymous();
                a.MapGet("/boom", IResult () => throw new InvalidOperationException("boom")).AllowAnonymous();
            },
            new HostOverrides(
                Config: new Dictionary<string, string?> { ["Auth:SigningKey"] = new string('k', 64) },
                WebHost: w => w.UseUrls("http://127.0.0.1:0"),
                Services: s => s.AddLogging(l => l.ClearProviders().AddProvider(capture))));
        await using (app)
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            HttpResponseMessage last = null!;
            foreach (var (path, correlation) in calls)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
                if (correlation is not null)
                {
                    request.Headers.Add(LabWebExtensions.CorrelationIdHeader, correlation);
                }

                last = await client.SendAsync(request);
            }

            await app.StopAsync();
            return ([.. capture.Logs.Where(l => l.Category == LabLogging.RequestCategory)], last);
        }
    }

    [Fact]
    public async Task Every_request_leaves_one_line_with_the_correlation_id_in_the_message_and_in_the_scope()
    {
        var (logs, _) = await CallAsync(("/accounts/0f8fad5b-d9cb-469f-a165-70867728950e", "loki-probe-1"));

        var line = logs.ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Information);
        line.Message.ShouldContain("loki-probe-1");
        line.State["CorrelationId"].ShouldBe("loki-probe-1");
        line.Scopes["CorrelationId"].ShouldBe("loki-probe-1");
    }

    [Fact]
    public async Task The_line_carries_the_route_template_and_never_the_id_from_the_path_in_its_message()
    {
        var (logs, _) = await CallAsync(("/accounts/0f8fad5b-d9cb-469f-a165-70867728950e", "c-route"), ("/nowhere", "c-404"));

        logs.Count.ShouldBe(2);
        logs[0].State["Route"].ShouldBe("/accounts/{id:guid}");
        logs[0].State["StatusCode"].ShouldBe(200);
        logs[0].Message.ShouldNotContain("0f8fad5b");
        logs[1].State["Route"].ShouldBe(LabLogging.Unmatched);
        logs[1].State["StatusCode"].ShouldBe(404);
    }

    [Fact]
    public async Task A_request_without_the_header_is_logged_with_the_id_the_service_generated_and_returned()
    {
        var (logs, response) = await CallAsync(("/nowhere", null));

        var generated = response.Headers.GetValues(LabWebExtensions.CorrelationIdHeader).Single();
        logs.ShouldHaveSingleItem().State["CorrelationId"].ShouldBe(generated);
    }

    [Fact]
    public async Task A_handler_that_throws_is_logged_as_a_500()
    {
        var (logs, response) = await CallAsync(("/boom", "c-boom"));

        ((int)response.StatusCode).ShouldBe(500);
        logs.ShouldHaveSingleItem().State["StatusCode"].ShouldBe(500);
    }

    [Fact]
    public async Task Health_probes_are_not_logged_so_the_poll_does_not_drown_real_traffic()
    {
        var (logs, _) = await CallAsync(("/health", "c-probe"), ("/health/ready", "c-probe-2"));

        logs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("true", null, true)]
    [InlineData("TRUE", null, true)]
    [InlineData(null, null, false)]
    [InlineData("false", null, false)]
    [InlineData("true", "simple", false)]
    public void Only_a_container_without_an_explicit_formatter_switches_to_json(string? container, string? formatter, bool json)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [LabLogging.ContainerKey] = container,
            [LabLogging.FormatterKey] = formatter,
        }).Build();

        LabLogging.WritesJson(configuration).ShouldBe(json);
    }

    [Fact]
    public void In_a_container_the_console_writes_json_with_scopes_so_the_correlation_id_is_in_every_line()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [LabLogging.ContainerKey] = "true" }).Build();
        using var provider = new ServiceCollection().AddLabLogging(configuration).BuildServiceProvider();

        provider.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.FormatterName.ShouldBe(ConsoleFormatterNames.Json);
        var json = provider.GetRequiredService<IOptionsMonitor<JsonConsoleFormatterOptions>>().CurrentValue;
        json.IncludeScopes.ShouldBeTrue();
        json.UseUtcTimestamp.ShouldBeTrue();
    }

    [Fact]
    public void Outside_a_container_the_console_keeps_its_default_format()
    {
        using var provider = new ServiceCollection().AddLabLogging(new ConfigurationBuilder().Build()).AddLogging(l => l.AddConsole()).BuildServiceProvider();

        provider.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.FormatterName.ShouldNotBe(ConsoleFormatterNames.Json);
    }
}
