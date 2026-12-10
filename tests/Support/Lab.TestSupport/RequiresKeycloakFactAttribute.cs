namespace Lab.TestSupport;

public sealed class RequiresKeycloakFactAttribute : FactAttribute
{
    public const string Variable = "LAB_KEYCLOAK_URL";

    public RequiresKeycloakFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
        {
            Skip = $"Set {Variable} (for example http://localhost:8180) with Keycloak running: make up-identity.";
        }
    }

    public static string BaseUrl => Environment.GetEnvironmentVariable(Variable)!.TrimEnd('/');

    public static string Authority => BaseUrl + "/realms/lab";

    public static async Task<string> TokenAsync(string username)
    {
        using var http = new HttpClient();
        var response = await http.PostAsync(Authority + "/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "lab-web",
            ["username"] = username,
            ["password"] = "demo-password-123",
        }));
        response.EnsureSuccessStatusCode();
        using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("access_token").GetString()!;
    }
}
