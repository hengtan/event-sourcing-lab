namespace Lab.Auth;

public static class LabRoles
{
    public const string Customer = "customer";
    public const string Service = "service";
    public const string Operator = "operator";
    public const string Admin = "admin";
}

public static class LabClaims
{
    public const string Subject = "sub";
    public const string Role = "role";
    public const string Tenant = "tenant";
}

public static class LabPolicies
{
    public const string Authenticated = "lab-authenticated";
    public const string Staff = "lab-staff";
    public const string TenantAdmin = "lab-tenant-admin";
}
