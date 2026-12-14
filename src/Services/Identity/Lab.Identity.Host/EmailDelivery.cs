using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using Lab.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Identity.Host;

public sealed record SmtpSettings(string Host, int Port, bool StartTls, string From, string? User, string? Password)
{
    public static SmtpSettings Read(IConfiguration configuration)
    {
        var host = configuration["Email:Smtp:Host"];
        var from = configuration["Email:From"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(from) || !EmailAddress.TryNormalize(from, out var sender))
        {
            throw new InvalidOperationException("Email:Provider=smtp needs Email:Smtp:Host and a valid Email:From.");
        }

        var port = configuration.GetValue("Email:Smtp:Port", 587);
        if (port is < 1 or > 65535)
        {
            throw new InvalidOperationException("Email:Smtp:Port must be between 1 and 65535.");
        }

        var user = configuration["Email:Smtp:User"];
        return new SmtpSettings(host.Trim(), port, configuration.GetValue("Email:Smtp:StartTls", true), sender, string.IsNullOrEmpty(user) ? null : user, configuration["Email:Smtp:Password"]);
    }
}

public sealed class SmtpEmailSender(SmtpSettings settings) : IEmailSender
{
    public async Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        using var message = new MailMessage(settings.From, email.To, email.Subject, email.Body);
        using var client = new SmtpClient(settings.Host, settings.Port) { EnableSsl = settings.StartTls, Timeout = 15_000 };
        if (settings.User is not null)
        {
            client.Credentials = new NetworkCredential(settings.User, settings.Password);
        }

        await client.SendMailAsync(message, ct);
    }
}

/// <summary>Hands mail to the real provider off the request path, so registering a new address, an existing one and a pending one cost the caller the same, and a slow provider never slows or fails the response.</summary>
public sealed class QueuedEmailSender : BackgroundService, IEmailSender
{
    private readonly Channel<OutgoingEmail> _queue;
    private readonly IEmailSender _inner;
    private readonly ILogger<QueuedEmailSender> _logger;
    private readonly TimeSpan[] _retryDelays;

    public QueuedEmailSender(IEmailSender inner, ILogger<QueuedEmailSender> logger, int capacity = 1000, TimeSpan[]? retryDelays = null)
    {
        _inner = inner;
        _logger = logger;
        _retryDelays = retryDelays ?? [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];
        _queue = Channel.CreateBounded<OutgoingEmail>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    }

    public Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        if (!_queue.Writer.TryWrite(email))
        {
            LabMetrics.EmailDelivery(email.Kind.ToString(), "dropped");
            _logger.LogWarning("The outgoing e-mail queue is full: a {Kind} e-mail was dropped.", email.Kind);
        }

        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var email in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            await DeliverAsync(email, stoppingToken);
        }
    }

    private async Task DeliverAsync(OutgoingEmail email, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await _inner.SendAsync(email, ct);
                LabMetrics.EmailDelivery(email.Kind.ToString(), "sent");
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= _retryDelays.Length)
                {
                    LabMetrics.EmailDelivery(email.Kind.ToString(), "failed");
                    _logger.LogWarning("A {Kind} e-mail could not be delivered after {Attempts} attempts ({Error}).", email.Kind, attempt + 1, ex.GetType().Name);
                    return;
                }

                LabMetrics.EmailDelivery(email.Kind.ToString(), "retried");
                await Task.Delay(_retryDelays[attempt], ct);
            }
        }
    }
}

public static class EmailRegistration
{
    public const string FakeProvider = "fake";
    public const string SmtpProvider = "smtp";

    public static bool IsProduction(IConfiguration configuration)
    {
        var name = EnvironmentName(configuration);
        return string.IsNullOrWhiteSpace(name) || string.Equals(name, "Production", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDevelopment(IConfiguration configuration) =>
        string.Equals(EnvironmentName(configuration), "Development", StringComparison.OrdinalIgnoreCase);

    private static string? EnvironmentName(IConfiguration configuration) =>
        configuration["ASPNETCORE_ENVIRONMENT"] ?? configuration["DOTNET_ENVIRONMENT"] ?? configuration["environment"];

    public static bool DevOutboxEnabled(IConfiguration configuration) =>
        string.Equals(configuration["Email:Provider"], FakeProvider, StringComparison.OrdinalIgnoreCase)
        && configuration.GetValue("Email:DevOutbox", false)
        && !IsProduction(configuration);

    public static EmailFlowSettings AddIdentityEmail(this IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration["Email:Provider"]?.Trim().ToLowerInvariant();
        switch (provider)
        {
            case FakeProvider:
                if (IsProduction(configuration))
                {
                    throw new InvalidOperationException("Email:Provider=fake never runs in production: set Email:Provider=smtp.");
                }

                services.AddSingleton<InMemoryEmailSender>();
                services.AddSingleton<IEmailSender>(sp => sp.GetRequiredService<InMemoryEmailSender>());
                break;
            case SmtpProvider:
                var smtp = SmtpSettings.Read(configuration);
                services.AddSingleton(sp => new QueuedEmailSender(new SmtpEmailSender(smtp), sp.GetRequiredService<ILogger<QueuedEmailSender>>()));
                services.AddSingleton<IEmailSender>(sp => sp.GetRequiredService<QueuedEmailSender>());
                services.AddHostedService(sp => sp.GetRequiredService<QueuedEmailSender>());
                break;
            default:
                throw new InvalidOperationException("Email:Provider is required and must be 'smtp' or 'fake'. The identity service never guesses how to send mail.");
        }

        var hours = configuration.GetValue("Auth:EmailConfirmationHours", (int)EmailFlowSettings.DefaultConfirmationLifetime.TotalHours);
        if (hours is < 1 or > 168)
        {
            throw new InvalidOperationException("Auth:EmailConfirmationHours must be between 1 and 168.");
        }

        var perHour = configuration.GetValue("Auth:EmailMaxPerHour", EmailFlowSettings.Default.MaxSendsPerWindow);
        if (perHour is < 1 or > 1000)
        {
            throw new InvalidOperationException("Auth:EmailMaxPerHour must be between 1 and 1000.");
        }

        return new EmailFlowSettings(
            AbsoluteUrl(configuration, "Auth:ConsoleUrl", EmailFlowSettings.DefaultConsoleUrl),
            TimeSpan.FromHours(hours),
            perHour,
            TimeSpan.FromHours(1));
    }

    private static string AbsoluteUrl(IConfiguration configuration, string key, string fallback)
    {
        var value = configuration[key];
        value = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{key} must be an absolute http(s) URL without a query or fragment.");
        }

        return value.EndsWith('/') ? value : value + "/";
    }
}
