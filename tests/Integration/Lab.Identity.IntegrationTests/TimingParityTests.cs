using System.Diagnostics;
using System.Net;

namespace Lab.Identity.IntegrationTests;

/// <summary>Tests that compare how long two kinds of request take. A ratio of medians this small is only meaningful when nothing else competes for the CPU. Inside this project they run alone, after every parallel test; the Category trait lets CI and <c>make test</c> leave them out of the solution run, where other test projects run at the same time, and run them in a step of their own.</summary>
[Collection(TimingRunsAlone.Name)]
[Trait("Category", "TimingParity")]
public sealed class TimingParityTests
{
    private static string NewEmail() => $"user-{Guid.NewGuid():N}@example.com";

    [Fact]
    public async Task An_unknown_email_and_a_pending_account_cost_about_as_much_as_a_wrong_password()
    {
        const int warmUp = 6;
        const int rounds = 25;
        using var factory = Harness.IdentityFactory();
        using var client = factory.CreateClient();
        var known = new List<string>();
        var pending = new List<string>();
        for (var i = 0; i < warmUp + rounds; i++)
        {
            var confirmed = NewEmail();
            await Harness.RegisterConfirmedAsync(client, confirmed);
            known.Add(confirmed);
            var unconfirmed = NewEmail();
            (await Harness.RegisterAsync(client, unconfirmed)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            pending.Add(unconfirmed);
        }

        var attempts = new Func<int, Task>[]
        {
            i => Harness.LoginRawAsync(client, NewEmail()),
            i => Harness.LoginRawAsync(client, known[i], "x"),
            i => Harness.LoginRawAsync(client, pending[i], "x"),
        };
        var series = new List<double>[] { [], [], [] };

        for (var i = 0; i < warmUp + rounds; i++)
        {
            for (var k = 0; k < attempts.Length; k++)
            {
                var which = (k + i) % attempts.Length;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                await attempts[which](i);
                if (i >= warmUp)
                {
                    series[which].Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
            }
        }

        static double Median(List<double> values)
        {
            var ordered = values.Order().ToList();
            return ordered[ordered.Count / 2];
        }

        var unknown = Median(series[0]);
        var wrong = Median(series[1]);
        var unconfirmedPath = Median(series[2]);

        (unknown / wrong).ShouldBeInRange(0.7, 1.4);
        (unconfirmedPath / wrong).ShouldBeInRange(0.7, 1.4);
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
    public async Task A_known_and_an_unknown_address_cost_the_same_order_of_time()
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

        await Harness.RequestResetRawAsync(client, NewEmail());
        await Harness.RequestResetRawAsync(client, existing[samples]);

        async Task<double> Time(string email)
        {
            var started = Stopwatch.GetTimestamp();
            (await Harness.RequestResetRawAsync(client, email)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        var unknownTimings = new List<double>();
        var knownTimings = new List<double>();
        for (var i = 0; i < samples; i++)
        {
            if (i % 2 == 0)
            {
                unknownTimings.Add(await Time(NewEmail()));
                knownTimings.Add(await Time(existing[i]));
            }
            else
            {
                knownTimings.Add(await Time(existing[i]));
                unknownTimings.Add(await Time(NewEmail()));
            }
        }

        var unknown = unknownTimings.Order().ElementAt(samples / 2);
        var known = knownTimings.Order().ElementAt(samples / 2);

        (unknown / known).ShouldBeInRange(0.4, 2.5);
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingRunsAlone
{
    public const string Name = "timing parity";
}
