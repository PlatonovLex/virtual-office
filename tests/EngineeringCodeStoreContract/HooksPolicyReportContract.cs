using System;
using VirtualOffice.Api;

public sealed class HooksPolicyReportContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const string expected = "GitHub.com не предоставляет пользовательские серверные pre-receive hooks.";
        (int Approvals, bool DismissStale)[] cases = [(0, false), (0, true), (1, false), (1, true)];
        foreach (var (approvals, dismissStale) in cases)
        {
            var report = RepositoryPolicy.Describe(approvals, dismissStale);
            if (!report.Contains(expected, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"В отчёте отсутствует указание об ограничении pre-receive hooks (approvals={approvals}, dismissStale={dismissStale}).");
        }
    }
}
