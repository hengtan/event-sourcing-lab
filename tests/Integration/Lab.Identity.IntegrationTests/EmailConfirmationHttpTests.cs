using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Lab.Identity.Contracts;
using Lab.Identity.Host;
using Lab.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Lab.Identity.IntegrationTests;

public sealed class EmailConfirmationHttpTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    private static async Task<(HttpStatusCode Status, string Title, string? Detail, string? Type, string? MediaType)> Shape(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, body.GetProperty("title").GetString()!, body.TryGetProperty("detail", out var d) ? d.GetString() : null, body.TryGetProperty("type", out var t) ? t.GetString() : null, response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<JsonElement> OutboxAsync(HttpClient client, string email) =>
        await client.GetFromJsonAsync<JsonElement>($"/dev/outbox?to={Uri.EscapeDataString(email)}");

    [Fact]
    public async Task The_whole_path_register_mail_confirm_login_works_and_the_account_is_unusable_before()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();

        (await Harness.RegisterAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var token = await Harness.ConfirmationTokenAsync(client, email);
        (await Harness.ConfirmRawAsync(client, token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var session = await Harness.LoginAsync(client, email);
        (await client.SendAsync(Harness.Authed(HttpMethod.Get, "/me", session.AccessToken))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_replayed_token_is_refused_and_the_account_keeps_working()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(client, email);
        var token = await Harness.ConfirmationTokenAsync(client, email);
        await Harness.ConfirmRawAsync(client, token);

        var replay = await Shape(await Harness.ConfirmRawAsync(client, token));

        replay.Status.ShouldBe(HttpStatusCode.BadRequest);
        replay.Title.ShouldBe("identity.invalid_confirmation_token");
        replay.MediaType.ShouldBe("application/problem+json");
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Wrong_expired_used_empty_and_oversized_tokens_get_the_same_400_problem()
    {
        var clock = new TestClock();
        using var factory = Harness.IdentityFactory(clock: clock);
        using var client = factory.CreateClient();
        var used = NewEmail();
        var late = NewEmail();
        await Harness.RegisterAsync(client, used);
        var usedToken = await Harness.ConfirmationTokenAsync(client, used);
        await Harness.ConfirmRawAsync(client, usedToken);
        await Harness.RegisterAsync(client, late);
        var lateToken = await Harness.ConfirmationTokenAsync(client, late);
        clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(5));

        var answers = new[]
        {
            await Shape(await Harness.ConfirmRawAsync(client, usedToken)),
            await Shape(await Harness.ConfirmRawAsync(client, lateToken)),
            await Shape(await Harness.ConfirmRawAsync(client, "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8S9t0U1v")),
            await Shape(await Harness.ConfirmRawAsync(client, string.Empty)),
            await Shape(await Harness.ConfirmRawAsync(client, null)),
            await Shape(await Harness.ConfirmRawAsync(client, new string('x', 50_000))),
        };

        answers[0].Status.ShouldBe(HttpStatusCode.BadRequest);
        answers.Skip(1).ShouldAllBe(a => a.Equals(answers[0]));
        (await Harness.LoginRawAsync(client, late)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_expiry_follows_Auth_EmailConfirmationHours_and_a_value_out_of_bounds_stops_the_service()
    {
        var clock = new TestClock();
        using (var factory = Harness.IdentityFactory(new() { ["Auth:EmailConfirmationHours"] = "2" }, clock: clock))
        {
            using var client = factory.CreateClient();
            var email = NewEmail();
            await Harness.RegisterAsync(client, email);
            var token = await Harness.ConfirmationTokenAsync(client, email);
            clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(30));
            (await Harness.ConfirmRawAsync(client, token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

            var late = NewEmail();
            await Harness.RegisterAsync(client, late);
            var lateToken = await Harness.ConfirmationTokenAsync(client, late);
            clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));
            (await Harness.ConfirmRawAsync(client, lateToken)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        foreach (var bad in new[] { "0", "169" })
        {
            using var broken = Harness.IdentityFactory(new() { ["Auth:EmailConfirmationHours"] = bad });
            Should.Throw<InvalidOperationException>(() => broken.CreateClient()).Message.ShouldContain("Auth:EmailConfirmationHours");
        }
    }

    [Fact]
    public async Task Sixteen_concurrent_confirmations_over_http_have_exactly_one_winner()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(client, email);
        var token = await Harness.ConfirmationTokenAsync(client, email);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 16).Select(async _ => (await Harness.ConfirmRawAsync(client, token)).StatusCode));

        statuses.Count(s => s == HttpStatusCode.NoContent).ShouldBe(1);
        statuses.Count(s => s == HttpStatusCode.BadRequest).ShouldBe(15);
    }

    [Fact]
    public async Task Logging_in_to_an_unconfirmed_account_looks_exactly_like_an_unknown_e_mail_even_with_the_right_password()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var pending = NewEmail();
        await Harness.RegisterAsync(client, pending);

        var unconfirmed = await Shape(await Harness.LoginRawAsync(client, pending));
        var unknown = await Shape(await Harness.LoginRawAsync(client, NewEmail()));

        unconfirmed.ShouldBe(unknown);
        unconfirmed.Status.ShouldBe(HttpStatusCode.Unauthorized);
        unconfirmed.Title.ShouldBe("identity.invalid_credentials");
    }

    [Fact]
    public async Task Locking_an_unconfirmed_account_looks_exactly_like_locking_an_unknown_one()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var pending = NewEmail();
        var ghost = NewEmail();
        await Harness.RegisterAsync(client, pending);

        var pendingShapes = new List<(HttpStatusCode, string, string?, string?, string?)>();
        var ghostShapes = new List<(HttpStatusCode, string, string?, string?, string?)>();
        for (var i = 0; i < 7; i++)
        {
            pendingShapes.Add(await Shape(await Harness.LoginRawAsync(client, pending)));
            ghostShapes.Add(await Shape(await Harness.LoginRawAsync(client, ghost)));
        }

        pendingShapes.ShouldBe(ghostShapes);
        pendingShapes[^1].Item1.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Registering_a_new_an_existing_and_a_pending_address_gets_the_identical_answer()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var existing = NewEmail();
        await Harness.RegisterConfirmedAsync(client, existing);
        var pending = NewEmail();
        await Harness.RegisterAsync(client, pending);

        var fresh = await Harness.RegisterAsync(client, NewEmail());
        var confirmed = await Harness.RegisterAsync(client, existing);
        var again = await Harness.RegisterAsync(client, pending);

        foreach (var other in new[] { confirmed, again })
        {
            other.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await other.Content.ReadAsStringAsync()).ShouldBe(await fresh.Content.ReadAsStringAsync());
            other.Headers.Location.ShouldBe(fresh.Headers.Location);
            other.Content.Headers.ContentType.ShouldBe(fresh.Content.Headers.ContentType);
            other.Headers.Select(h => h.Key).Order().ShouldBe(fresh.Headers.Select(h => h.Key).Order());
        }
    }

    [Fact]
    public async Task Registering_with_an_address_that_has_an_account_mails_the_owner_a_notice_and_no_link()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterConfirmedAsync(client, email);

        await Harness.RegisterAsync(client, email, password: "somebody else chose this password");

        var mails = (await OutboxAsync(client, email)).EnumerateArray().ToList();
        mails.Select(m => m.GetProperty("kind").GetString()).ShouldBe(["Confirmation", "AlreadyRegistered"]);
        mails[1].GetProperty("body").GetString()!.ShouldNotContain("token");
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Harness.LoginRawAsync(client, email, "somebody else chose this password")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_new_and_an_existing_address_cost_the_same_order_of_time()
    {
        const int samples = 9;
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var existing = new List<string>();
        for (var i = 0; i < samples + 1; i++)
        {
            var email = NewEmail();
            await Harness.RegisterConfirmedAsync(client, email);
            existing.Add(email);
        }

        await Harness.RegisterAsync(client, NewEmail());
        await Harness.RegisterAsync(client, existing[samples]);

        async Task<double> Time(string email)
        {
            var started = Stopwatch.GetTimestamp();
            await Harness.RegisterAsync(client, email);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        var freshTimings = new List<double>();
        var knownTimings = new List<double>();
        for (var i = 0; i < samples; i++)
        {
            if (i % 2 == 0)
            {
                freshTimings.Add(await Time(NewEmail()));
                knownTimings.Add(await Time(existing[i]));
            }
            else
            {
                knownTimings.Add(await Time(existing[i]));
                freshTimings.Add(await Time(NewEmail()));
            }
        }

        var fresh = freshTimings.Order().ElementAt(samples / 2);
        var known = knownTimings.Order().ElementAt(samples / 2);

        (fresh / known).ShouldBeInRange(0.4, 2.5);
    }

    [Fact]
    public async Task Resend_answers_202_with_the_same_body_for_pending_confirmed_and_unknown_addresses()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var pending = NewEmail();
        var confirmed = NewEmail();
        await Harness.RegisterAsync(client, pending);
        await Harness.RegisterConfirmedAsync(client, confirmed);

        var answers = new[]
        {
            await Harness.ResendRawAsync(client, pending),
            await Harness.ResendRawAsync(client, confirmed),
            await Harness.ResendRawAsync(client, NewEmail()),
        };

        answers.ShouldAllBe(a => a.StatusCode == HttpStatusCode.Accepted);
        var bodies = await Task.WhenAll(answers.Select(a => a.Content.ReadAsStringAsync()));
        bodies.Distinct().Count().ShouldBe(1);
        (await OutboxAsync(client, pending)).GetArrayLength().ShouldBe(2);
        (await OutboxAsync(client, confirmed)).EnumerateArray().Last().GetProperty("kind").GetString().ShouldBe("AlreadyRegistered");
    }

    [Fact]
    public async Task A_resent_link_replaces_the_old_one()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(client, email);
        var first = await Harness.ConfirmationTokenAsync(client, email);

        await Harness.ResendRawAsync(client, email);
        var second = await Harness.ConfirmationTokenAsync(client, email);

        second.ShouldNotBe(first);
        (await Harness.ConfirmRawAsync(client, first)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Harness.ConfirmRawAsync(client, second)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Resend_is_limited_per_address_with_Retry_After_and_a_stranger_address_hits_the_same_wall()
    {
        using var factory = Harness.IdentityFactory(new() { ["Auth:EmailMaxPerHour"] = "3" });
        using var client = factory.CreateClient();
        var real = NewEmail();
        var ghost = NewEmail();
        await Harness.RegisterAsync(client, real);

        var realStatuses = new List<HttpStatusCode>();
        var ghostStatuses = new List<HttpStatusCode>();
        HttpResponseMessage lastReal = null!;
        HttpResponseMessage lastGhost = null!;
        for (var i = 0; i < 4; i++)
        {
            lastReal = await Harness.ResendRawAsync(client, real);
            lastGhost = await Harness.ResendRawAsync(client, ghost);
            realStatuses.Add(lastReal.StatusCode);
            ghostStatuses.Add(lastGhost.StatusCode);
        }

        realStatuses.ShouldBe([HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests]);
        ghostStatuses.ShouldBe([HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests]);
        (await Shape(lastReal)).ShouldBe(await Shape(lastGhost));
        lastReal.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeInRange(1, 3600);
        (await OutboxAsync(client, real)).GetArrayLength().ShouldBe(3);
    }

    [Fact]
    public async Task Resend_and_confirm_have_their_own_per_address_budgets_that_do_not_spend_the_login_one()
    {
        using var factory = Harness.IdentityFactory(new()
        {
            ["RateLimit:Resend:Permit"] = "2",
            ["RateLimit:Resend:WindowSeconds"] = "60",
            ["RateLimit:Confirm:Permit"] = "2",
            ["RateLimit:Confirm:WindowSeconds"] = "60",
            ["RateLimit:Login:Permit"] = "3",
        });
        using var client = factory.CreateClient();
        const string ip = "203.0.113.90";

        var resend = new List<HttpStatusCode>();
        var confirm = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            resend.Add((await Harness.ResendRawAsync(client, NewEmail(), ip)).StatusCode);
            confirm.Add((await Harness.ConfirmRawAsync(client, "A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8S9t0U1v", ip)).StatusCode);
        }

        resend.ShouldBe([HttpStatusCode.Accepted, HttpStatusCode.Accepted, HttpStatusCode.TooManyRequests]);
        confirm.ShouldBe([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests]);
        (await Harness.LoginRawAsync(client, NewEmail(), ip: ip)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Harness.ResendRawAsync(client, NewEmail(), "203.0.113.91")).StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Resend_refuses_a_malformed_address_without_mailing_anyone()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();

        var response = await Harness.ResendRawAsync(client, "<b>x</b>@example.com");

        (await Shape(response)).Title.ShouldBe("identity.invalid_email");
        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task The_dev_outbox_only_exists_with_the_fake_provider_and_the_explicit_flag()
    {
        using (var off = Harness.IdentityFactory(new() { ["Email:DevOutbox"] = "false" }))
        {
            using var client = off.CreateClient();
            (await client.GetAsync("/dev/outbox?to=a@example.com")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        using (var smtp = Harness.IdentityFactory(new() { ["Email:Provider"] = "smtp", ["Email:Smtp:Host"] = "127.0.0.1", ["Email:From"] = "noreply@example.com" }))
        {
            using var client = smtp.CreateClient();
            (await client.GetAsync("/dev/outbox?to=a@example.com")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            (await client.DeleteAsync("/dev/outbox")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task The_dev_outbox_returns_only_what_was_asked_for_and_can_be_cleared()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var one = NewEmail();
        var two = NewEmail();
        await Harness.RegisterAsync(client, one);
        await Harness.RegisterAsync(client, two);

        (await OutboxAsync(client, one)).GetArrayLength().ShouldBe(1);
        (await client.DeleteAsync("/dev/outbox")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await OutboxAsync(client, one)).GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public void The_fake_provider_fails_closed_in_production_and_a_missing_provider_stops_the_service()
    {
        using (var production = Harness.IdentityFactory().WithWebHostBuilder(b => b.UseEnvironment("Production")))
        {
            Should.Throw<InvalidOperationException>(() => production.CreateClient()).Message.ShouldContain("never runs in production");
        }

        foreach (var provider in new[] { "", "sendgrid" })
        {
            using var broken = Harness.IdentityFactory(new() { ["Email:Provider"] = provider });
            Should.Throw<InvalidOperationException>(() => broken.CreateClient()).Message.ShouldContain("Email:Provider");
        }

        using var noHost = Harness.IdentityFactory(new() { ["Email:Provider"] = "smtp", ["Email:Smtp:Host"] = "" });
        Should.Throw<InvalidOperationException>(() => noHost.CreateClient()).Message.ShouldContain("Email:Smtp:Host");
    }

    [Theory]
    [InlineData("Auth:ConsoleUrl", "javascript:alert(1)")]
    [InlineData("Auth:ConsoleUrl", "http://localhost:5173/?x=1")]
    [InlineData("Auth:ConsoleUrl", "not a url")]
    [InlineData("Auth:EmailMaxPerHour", "0")]
    public void A_bad_confirmation_setting_stops_the_service(string key, string value)
    {
        using var broken = Harness.IdentityFactory(new() { [key] = value });

        Should.Throw<InvalidOperationException>(() => broken.CreateClient()).Message.ShouldContain(key);
    }

    [Fact]
    public async Task The_mail_link_carries_the_token_in_the_fragment_so_no_server_or_proxy_ever_sees_it()
    {
        using var factory = Harness.IdentityFactory(new() { ["Auth:ConsoleUrl"] = "https://console.example.test" });
        using var client = factory.CreateClient();
        var email = NewEmail();
        await Harness.RegisterAsync(client, email);

        var body = (await OutboxAsync(client, email))[0].GetProperty("body").GetString()!;

        body.ShouldContain("https://console.example.test/#/confirm-email?token=");
        var link = new Uri(body[body.IndexOf("https://", StringComparison.Ordinal)..].Split('\n')[0].Trim());
        link.Query.ShouldBeEmpty();
        link.Fragment.ShouldContain("token=");
    }

    [Fact]
    public async Task The_contract_documents_confirm_and_resend_with_their_statuses()
    {
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();

        var doc = await client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");

        var confirm = doc.GetProperty("paths").GetProperty("/customers/confirm").GetProperty("post");
        confirm.GetProperty("operationId").GetString().ShouldBe("confirmEmail");
        confirm.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldBeSubsetOf(["204", "400", "429", "default"]);
        confirm.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldContain("204");
        var resend = doc.GetProperty("paths").GetProperty("/customers/confirmation").GetProperty("post");
        resend.GetProperty("operationId").GetString().ShouldBe("resendConfirmation");
        resend.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldBeSubsetOf(["202", "422", "429", "default"]);
        resend.GetProperty("responses").EnumerateObject().Select(r => r.Name).ShouldContain("429");
        doc.GetProperty("paths").EnumerateObject().Select(p => p.Name).ShouldNotContain("/dev/outbox");
    }
}

public sealed class EmailDeliveryTests
{
    private sealed class Recording : IEmailSender
    {
        private readonly List<OutgoingEmail> _sent = [];
        private int _failures;

        public Recording(int failures = 0) => _failures = failures;

        public IReadOnlyList<OutgoingEmail> Sent
        {
            get
            {
                lock (_sent)
                {
                    return [.. _sent];
                }
            }
        }

        public int Attempts;

        public Task SendAsync(OutgoingEmail email, CancellationToken ct)
        {
            Interlocked.Increment(ref Attempts);
            if (Interlocked.Decrement(ref _failures) >= 0)
            {
                throw new InvalidOperationException("provider down");
            }

            lock (_sent)
            {
                _sent.Add(email);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLog : ILogger<QueuedEmailSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception) + exception);
            }
        }
    }

    private static OutgoingEmail Mail(string to = "ana@example.com") => new(to, EmailKind.Confirmation, "Confirm", "link#token=secret-token-value");

    [Fact]
    public async Task The_queue_hands_mail_to_the_provider_off_the_request_path_and_retries_a_failure()
    {
        var inner = new Recording(failures: 2);
        var log = new CapturingLog();
        using var queued = new QueuedEmailSender(inner, log, retryDelays: [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)]);
        await queued.StartAsync(CancellationToken.None);

        await queued.SendAsync(Mail(), CancellationToken.None);

        await Eventually.Satisfies(() => Task.FromResult(inner.Sent.Count), count => count == 1);
        inner.Attempts.ShouldBe(3);
        await queued.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_provider_that_stays_down_is_logged_without_the_address_or_the_token_and_the_next_mail_still_goes()
    {
        var inner = new Recording(failures: 3);
        var log = new CapturingLog();
        using var queued = new QueuedEmailSender(inner, log, retryDelays: [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)]);
        await queued.StartAsync(CancellationToken.None);

        await queued.SendAsync(Mail("lost@example.com"), CancellationToken.None);
        await queued.SendAsync(Mail("next@example.com"), CancellationToken.None);

        await Eventually.Satisfies(() => Task.FromResult(inner.Sent.Count), count => count == 1);
        inner.Sent[0].To.ShouldBe("next@example.com");
        lock (log.Lines)
        {
            log.Lines.ShouldNotBeEmpty();
            log.Lines.ShouldAllBe(line => !line.Contains("example.com") && !line.Contains("secret-token-value"));
        }

        await queued.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_full_queue_drops_the_mail_instead_of_failing_the_caller()
    {
        var inner = new Recording();
        using var queued = new QueuedEmailSender(inner, new CapturingLog(), capacity: 2);

        for (var i = 0; i < 10; i++)
        {
            await queued.SendAsync(Mail(), CancellationToken.None);
        }

        inner.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_smtp_sender_speaks_real_smtp_with_the_configured_sender_and_no_credentials_when_none_are_set()
    {
        await using var server = new MiniSmtpServer();
        var settings = new SmtpSettings("127.0.0.1", server.Port, false, "noreply@example.com", null, null);

        await new SmtpEmailSender(settings).SendAsync(new OutgoingEmail("ana@example.com", EmailKind.Confirmation, "Confirm your e-mail", "open: http://localhost:5173/#/confirm-email?token=abc"), CancellationToken.None);

        var received = Decoded(await Eventually.AsyncValue(() => Task.FromResult(server.Messages.Count > 0 ? server.Messages[0] : null)));
        received.ShouldContain("RCPT TO:<ana@example.com>");
        received.ShouldContain("MAIL FROM:<noreply@example.com>");
        received.ShouldContain("Subject: Confirm your e-mail");
        received.ShouldContain("confirm-email?token=abc");
    }

    [Fact]
    public async Task The_whole_identity_service_delivers_through_smtp_when_configured()
    {
        await using var server = new MiniSmtpServer();
        using var factory = Harness.IdentityFactory(new()
        {
            ["Email:Provider"] = "smtp",
            ["Email:Smtp:Host"] = "127.0.0.1",
            ["Email:Smtp:Port"] = server.Port.ToString(),
            ["Email:Smtp:StartTls"] = "false",
            ["Email:From"] = "noreply@example.com",
        });
        using var client = factory.CreateClient();
        var email = $"smtp-{Guid.NewGuid():N}@example.com";

        (await Harness.RegisterAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);

        var received = Decoded(await Eventually.AsyncValue(() => Task.FromResult(server.Messages.FirstOrDefault(m => m.Contains(email)))));
        var marker = received.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length;
        var token = received[marker..].Split(['\r', '\n', ' '])[0];
        (await Harness.ConfirmRawAsync(client, token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await Harness.LoginRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static string Decoded(string message)
    {
        var split = message.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = split < 0 ? message : message[..split];
        if (split < 0 || !headers.Contains("Content-Transfer-Encoding: base64", StringComparison.OrdinalIgnoreCase))
        {
            return message.Replace("=\r\n", string.Empty).Replace("=\n", string.Empty).Replace("=3D", "=");
        }

        return headers + "\n\n" + Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(message[(split + 2)..].Split('\n', '\r'))));
    }

    private sealed class MiniSmtpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly List<string> _messages = [];

        public MiniSmtpServer()
        {
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, new ASCIIEncoding()) { NewLine = "\r\n", AutoFlush = true };
            var envelope = new StringBuilder();
            await writer.WriteLineAsync("220 mini ready");
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 go on");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } body && body != ".")
                    {
                        data.AppendLine(body);
                    }

                    lock (_messages)
                    {
                        _messages.Add(envelope + data.ToString());
                    }

                    envelope.Clear();
                    await writer.WriteLineAsync("250 queued");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else
                {
                    if (line.StartsWith("MAIL FROM", StringComparison.OrdinalIgnoreCase) || line.StartsWith("RCPT TO", StringComparison.OrdinalIgnoreCase))
                    {
                        envelope.AppendLine(line);
                    }

                    await writer.WriteLineAsync("250 ok");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}
