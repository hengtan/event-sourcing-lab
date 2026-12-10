namespace Lab.TestSupport;

/// <summary>Skipped unless every named environment variable is set. For tests against a provider's own sandbox, which needs the user's own key.</summary>
public sealed class RequiresEnvFactAttribute : FactAttribute
{
    public RequiresEnvFactAttribute(params string[] variables)
    {
        foreach (var name in variables)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            {
                Skip = $"Sandbox not configured: set {name} to run this against the provider's own sandbox.";
                return;
            }
        }
    }
}
