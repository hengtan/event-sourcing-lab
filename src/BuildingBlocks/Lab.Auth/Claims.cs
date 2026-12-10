namespace Lab.Auth;

public static class LabRoles
{
    public const string Customer = "customer";
    public const string Service = "service";
}

public static class LabClaims
{
    public const string Subject = "sub";
    public const string Role = "role";
}

public static class LabPolicies
{
    public const string Authenticated = "lab-authenticated";
}
