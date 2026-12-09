namespace Lab.TestSupport;

/// <summary>What a browser needs from a service before the React app can call it: a preflight that passes and headers it may read back.</summary>
public static class FrontContract
{
    public const string Origin = "http://localhost:5173";

    public static async Task AssertBrowserCanCallAsync(HttpClient service, string name, string path = "/health")
    {
        using var preflight = new HttpRequestMessage(HttpMethod.Options, path);
        preflight.Headers.Add("Origin", Origin);
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "content-type,idempotency-key,x-correlation-id");

        using var answer = await service.SendAsync(preflight);

        answer.IsSuccessStatusCode.ShouldBeTrue($"{name} must accept a preflight from {Origin}");
        answer.Headers.GetValues("Access-Control-Allow-Origin").ShouldContain(Origin, $"{name} must allow the front origin");
        string.Join(",", answer.Headers.GetValues("Access-Control-Allow-Headers")).ToLowerInvariant()
            .ShouldContain("idempotency-key", Case.Insensitive, $"{name} must allow the Idempotency-Key header");

        using var call = new HttpRequestMessage(HttpMethod.Get, path);
        call.Headers.Add("Origin", Origin);
        using var response = await service.SendAsync(call);

        string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers")).ToLowerInvariant()
            .ShouldContain("x-correlation-id", Case.Insensitive, $"{name} must let the front read the correlation id");
    }
}
