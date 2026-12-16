using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lab.Auth;
using Lab.SharedKernel;
using Lab.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.BuildingBlocks.Tests;

public sealed record FrameworkProbeRequest(string Name, long Amount);

public sealed class FrameworkProblemsTests
{
    private static async Task<T> WithHostAsync<T>(Func<HttpClient, TokenIssuer, Task<T>> act, string environment = "Production")
    {
        var app = ServiceHost.Build([$"--environment={environment}"], (_, _) => { }, a =>
            {
                a.MapGet("/mine", () => Results.Ok(new { ok = true })).RequireCustomer();
                a.MapGet("/staff", () => Results.Ok(new { ok = true })).RequireStaff();
                a.MapGet("/only-get", () => Results.Ok(new { ok = true })).AllowAnonymous();
                a.MapPost("/probe", (FrameworkProbeRequest body) => Results.Ok(body)).AllowAnonymous();
                a.MapGet("/own-problem", () => Error.NotFound("probe.not_found", "No probe here.").ToProblem()).AllowAnonymous();
                a.MapGet("/throws", IResult () => throw new InvalidOperationException("secret internal detail")).AllowAnonymous();
                a.MapGet("/bare-gone", () => Results.StatusCode(StatusCodes.Status410Gone)).AllowAnonymous();
                a.MapGet("/relayed", (HttpContext http) =>
                {
                    http.RelayAsIs();
                    return Results.StatusCode(StatusCodes.Status404NotFound);
                }).AllowAnonymous();
            },
            new HostOverrides(
                Config: new Dictionary<string, string?> { ["Auth:SigningKey"] = new string('k', 64) },
                WebHost: w => w.UseUrls("http://127.0.0.1:0")));
        await using (app)
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            try
            {
                return await act(client, app.Services.GetRequiredService<TokenIssuer>());
            }
            finally
            {
                await app.StopAsync();
            }
        }
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Problem)> ProblemOf(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe("application/problem+json");
        var body = await response.Content.ReadAsStringAsync();
        body.ShouldNotBeNullOrWhiteSpace();
        return (response, JsonDocument.Parse(body).RootElement.Clone());
    }

    private static void ShouldBeProblem(JsonElement problem, int status, string code)
    {
        problem.GetProperty("status").GetInt32().ShouldBe(status);
        problem.GetProperty("title").GetString().ShouldBe(code);
        problem.GetProperty("detail").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_missing_token_is_a_401_problem_that_keeps_the_bearer_challenge()
    {
        var (response, problem) = await WithHostAsync(async (client, _) => await ProblemOf(await client.GetAsync(new Uri("/mine", UriKind.Relative))));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().ShouldStartWith("Bearer");
        ShouldBeProblem(problem, 401, FrameworkProblems.UnauthorizedCode);
    }

    [Fact]
    public async Task A_valid_token_without_the_role_is_a_403_problem()
    {
        var (response, problem) = await WithHostAsync(async (client, issuer) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/staff", UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Issue(Guid.NewGuid().ToString(), LabRoles.Customer, TimeSpan.FromMinutes(5)).Value);
            return await ProblemOf(await client.SendAsync(request));
        });

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        ShouldBeProblem(problem, 403, FrameworkProblems.ForbiddenCode);
    }

    [Fact]
    public async Task An_unknown_route_is_a_404_problem()
    {
        var (response, problem) = await WithHostAsync(async (client, _) => await ProblemOf(await client.GetAsync(new Uri("/nowhere", UriKind.Relative))));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        ShouldBeProblem(problem, 404, FrameworkProblems.NotFoundCode);
    }

    [Fact]
    public async Task A_method_the_route_does_not_take_is_a_405_problem_with_the_allow_header()
    {
        var (response, problem) = await WithHostAsync(async (client, _) =>
            await ProblemOf(await client.DeleteAsync(new Uri("/only-get", UriKind.Relative))));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldContain("GET");
        ShouldBeProblem(problem, 405, FrameworkProblems.MethodNotAllowedCode);
    }

    [Fact]
    public async Task A_body_in_another_media_type_is_a_415_problem()
    {
        var (response, problem) = await WithHostAsync(async (client, _) =>
            await ProblemOf(await client.PostAsync(new Uri("/probe", UriKind.Relative), new StringContent("name=x", Encoding.UTF8, "text/plain"))));

        response.StatusCode.ShouldBe(HttpStatusCode.UnsupportedMediaType);
        ShouldBeProblem(problem, 415, FrameworkProblems.UnsupportedMediaTypeCode);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task A_body_that_does_not_bind_is_a_400_problem_in_every_environment(string environment)
    {
        var (response, problem) = await WithHostAsync(async (client, _) =>
            await ProblemOf(await client.PostAsync(new Uri("/probe", UriKind.Relative), Json("[null, null]"))), environment);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        ShouldBeProblem(problem, 400, FrameworkProblems.BadRequestCode);
    }

    [Fact]
    public async Task A_problem_the_service_wrote_keeps_its_own_code()
    {
        var (response, problem) = await WithHostAsync(async (client, _) => await ProblemOf(await client.GetAsync(new Uri("/own-problem", UriKind.Relative))));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        ShouldBeProblem(problem, 404, "probe.not_found");
        problem.GetProperty("detail").GetString().ShouldBe("No probe here.");
    }

    [Fact]
    public async Task A_bare_status_with_no_named_code_still_gets_a_stable_one()
    {
        var (response, problem) = await WithHostAsync(async (client, _) => await ProblemOf(await client.GetAsync(new Uri("/bare-gone", UriKind.Relative))));

        response.StatusCode.ShouldBe(HttpStatusCode.Gone);
        ShouldBeProblem(problem, 410, "http.410");
    }

    [Fact]
    public async Task A_relayed_response_leaves_exactly_as_it_came()
    {
        var (status, body, type) = await WithHostAsync(async (client, _) =>
        {
            var response = await client.GetAsync(new Uri("/relayed", UriKind.Relative));
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Content.Headers.ContentType);
        });

        status.ShouldBe(HttpStatusCode.NotFound);
        body.ShouldBeEmpty();
        type.ShouldBeNull();
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task An_exception_no_handler_claims_is_a_500_problem_with_the_stable_code(string environment)
    {
        var (response, problem) = await WithHostAsync(async (client, _) =>
            await ProblemOf(await client.GetAsync(new Uri("/throws", UriKind.Relative))), environment);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        ShouldBeProblem(problem, 500, FrameworkProblems.ServerErrorCode);
        problem.GetRawText().ShouldNotContain("secret internal detail");
    }
}
