namespace VirtualOffice.Api;

// Explanatory text only. Enforcement uses the authenticated GitHub checks.
public static class RepositoryPolicy
{
    public static string Describe(int approvals,bool dismissStale) =>
        $"Число обязательных одобрений GitHub: {approvals}.";
}
