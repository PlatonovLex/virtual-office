using System;
using VirtualOffice.Api;

public sealed class WorkspacePassReportContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const int pr = 42;
        const string contract = "SyntheticWorkspaceContract";
        var commit = new string('a', 40);
        var expected = $"PR #{pr} · {commit} · Контракт: {contract}";

        var isolated = WorkspaceReport.Describe(commit, pr, contract, isolated: true);
        if (!string.Equals(expected + " · Изолированная среда · PASS", isolated, StringComparison.Ordinal))
            throw new InvalidOperationException("Неожиданный формат отчёта подтверждённого изолированного запуска.");

        var ordinary = WorkspaceReport.Describe(commit, pr, contract, isolated: false);
        if (!string.Equals(expected, ordinary, StringComparison.Ordinal))
            throw new InvalidOperationException("Отчёт без изоляции должен содержать только номер PR, SHA и имя контракта.");
    }
}
