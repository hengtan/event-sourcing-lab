using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Lab.Identity;

public enum EmailKind
{
    Confirmation,
    AlreadyRegistered,
    PasswordReset,
    PasswordChanged,
}

public sealed record OutgoingEmail(string To, EmailKind Kind, string Subject, string Body);

public interface IEmailSender
{
    Task SendAsync(OutgoingEmail email, CancellationToken ct);
}

/// <summary>The fake provider: keeps what would have been sent so tests and the dev outbox can read it. Never a production sender.</summary>
public sealed class InMemoryEmailSender(int capacity = 1000) : IEmailSender
{
    private readonly ConcurrentQueue<OutgoingEmail> _sent = new();

    public IReadOnlyList<OutgoingEmail> All => [.. _sent];

    public IReadOnlyList<OutgoingEmail> To(string address) =>
        [.. _sent.Where(m => string.Equals(m.To, address, StringComparison.OrdinalIgnoreCase))];

    public Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        _sent.Enqueue(email);
        while (_sent.Count > capacity && _sent.TryDequeue(out _))
        {
        }

        return Task.CompletedTask;
    }

    public void Clear() => _sent.Clear();
}

public sealed record EmailFlowSettings(string ConsoleUrl, TimeSpan ConfirmationLifetime, int MaxSendsPerWindow, TimeSpan SendWindow)
{
    public const string DefaultConsoleUrl = "http://localhost:5173/";
    public const string ConfirmationRoute = "#/confirm-email?token=";
    public const string ResetRoute = "#/reset-password?token=";
    public static readonly TimeSpan DefaultConfirmationLifetime = TimeSpan.FromHours(24);

    public static EmailFlowSettings Default { get; } = new(DefaultConsoleUrl, DefaultConfirmationLifetime, 5, TimeSpan.FromHours(1));

    public string SignInUrl => ConsoleUrl;

    public string ConfirmationLink(string token) => $"{ConsoleUrl}{ConfirmationRoute}{token}";

    public string ResetLink(string token) => $"{ConsoleUrl}{ResetRoute}{token}";
}

public static class EmailTemplates
{
    public static OutgoingEmail Confirmation(string to, string? locale, string link, TimeSpan lifetime)
    {
        var hours = (int)Math.Ceiling(lifetime.TotalHours);
        return IsPortuguese(locale)
            ? new OutgoingEmail(to, EmailKind.Confirmation, "Confirme seu e-mail", $"Para ativar sua conta, abra o link abaixo em até {hours} horas:\n\n{link}\n\nSe você não pediu este cadastro, ignore esta mensagem e nada será criado.\n")
            : new OutgoingEmail(to, EmailKind.Confirmation, "Confirm your e-mail", $"To activate your account, open the link below within {hours} hours:\n\n{link}\n\nIf you did not ask for this sign-up, ignore this message and nothing will be created.\n");
    }

    public static OutgoingEmail AlreadyRegistered(string to, string? locale, string signInUrl) =>
        IsPortuguese(locale)
            ? new OutgoingEmail(to, EmailKind.AlreadyRegistered, "Você já tem uma conta", $"Alguém tentou cadastrar este e-mail, mas ele já tem uma conta. Se foi você, entre aqui:\n\n{signInUrl}\n\nSe não foi você, não precisa fazer nada: a conta continua como estava.\n")
            : new OutgoingEmail(to, EmailKind.AlreadyRegistered, "You already have an account", $"Someone tried to sign up with this e-mail, but it already has an account. If it was you, sign in here:\n\n{signInUrl}\n\nIf it was not you, you do not need to do anything: the account is unchanged.\n");

    public static OutgoingEmail PasswordReset(string to, string? locale, string link, TimeSpan lifetime)
    {
        var minutes = (int)Math.Ceiling(lifetime.TotalMinutes);
        return IsPortuguese(locale)
            ? new OutgoingEmail(to, EmailKind.PasswordReset, "Redefina sua senha", $"Recebemos um pedido para redefinir a senha desta conta. Para escolher uma senha nova, abra o link abaixo em até {minutes} minutos:\n\n{link}\n\nO link vale uma vez só. Se você não pediu a troca, ignore esta mensagem e a senha atual continua valendo.\n")
            : new OutgoingEmail(to, EmailKind.PasswordReset, "Reset your password", $"We got a request to reset the password of this account. To choose a new one, open the link below within {minutes} minutes:\n\n{link}\n\nThe link works once. If you did not ask for this, ignore this message and your current password keeps working.\n");
    }

    public static OutgoingEmail PasswordChanged(string to, string? locale, string signInUrl) =>
        IsPortuguese(locale)
            ? new OutgoingEmail(to, EmailKind.PasswordChanged, "Sua senha foi alterada", $"A senha desta conta acabou de ser redefinida, e todas as sessões abertas foram encerradas. Para entrar com a senha nova, use o link abaixo:\n\n{signInUrl}\n\nSe não foi você, peça uma nova redefinição agora mesmo e fale com o suporte.\n")
            : new OutgoingEmail(to, EmailKind.PasswordChanged, "Your password was changed", $"The password of this account was just reset, and every open session was signed out. To sign in with the new password, use the link below:\n\n{signInUrl}\n\nIf this was not you, ask for a new reset right away and contact support.\n");

    private static bool IsPortuguese(string? locale) => locale?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>Caps how many mails one address can receive per window, whether or not an account exists, so the same limit answers for every address.</summary>
public sealed class SendBudget(TimeProvider time, int maxPerWindow, TimeSpan window, int capacity = 50_000)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public int Count => _entries.Count;

    public bool TryTake(string email)
    {
        var now = time.GetUtcNow();
        var key = KeyOf(email);
        lock (_gate)
        {
            if (_entries.Count >= capacity)
            {
                Purge(now);
            }

            if (!_entries.TryGetValue(key, out var entry) || entry.ResetAt <= now)
            {
                if (_entries.Count >= capacity && !_entries.ContainsKey(key))
                {
                    return true;
                }

                _entries[key] = new Entry(1, now + window);
                return true;
            }

            if (entry.Used >= maxPerWindow)
            {
                return false;
            }

            _entries[key] = entry with { Used = entry.Used + 1 };
            return true;
        }
    }

    public int RetryAfterSeconds(string email)
    {
        var now = time.GetUtcNow();
        return _entries.TryGetValue(KeyOf(email), out var entry) && entry.ResetAt > now
            ? Math.Max(1, (int)Math.Ceiling((entry.ResetAt - now).TotalSeconds))
            : 1;
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.ResetAt <= now)
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private static string KeyOf(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Length > 512 ? email[..512] : email)));

    private sealed record Entry(int Used, DateTimeOffset ResetAt);
}
