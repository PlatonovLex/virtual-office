using System;
using VirtualOffice.Api;

public sealed class WorkspaceTerminalReportContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const int pr = 42;
        const string contract = "SyntheticWorkspaceContract";
        const string isolationLabel = "Изолированная среда";
        var commit = new string('a', 40);
        var expected = $"PR #{pr} · {commit} · Контракт: {contract}";

        var isolated = WorkspaceReport.Describe(commit, pr, contract, isolated: true);
        RequireEqual($"{expected} · {isolationLabel} · PASS", isolated, "отчёт для изолированной среды");

        var ordinary = WorkspaceReport.Describe(commit, pr, contract, isolated: false);
        RequireEqual(expected, ordinary, "отчёт без метки изоляции");

        // Exact matches above constrain the output to the supplied server-owned fields and fixed labels.
        if (isolated.Contains('\n') || isolated.Contains('\r') || ordinary.Contains('\n') || ordinary.Contains('\r'))
            throw new InvalidOperationException("Терминальный отчёт должен занимать одну строку.");
    }

    private static void RequireEqual(string expected, string actual, string scenario)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"Неожиданный формат терминального отчёта: {scenario}.");
    }
}
