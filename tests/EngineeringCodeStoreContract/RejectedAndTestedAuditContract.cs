using System;
using VirtualOffice.Api;

public sealed class RejectedAndTestedAuditContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const string taskId = "0123456789abcdef0123456789abcdef";
        const string authorId = "audit-fixture-author";
        const string safeReason = "Проверка ветки не пройдена.";
        var commit = new string('a', 40);

        var rejected = PublicationAudit.Rejected(taskId, authorId, safeReason);
        RequireText("Rejected", rejected, authorId, taskId, $"vo/task-{taskId}", safeReason);

        // The formatter receives the already sanitized reason, without the raw provider detail.
        var omittedMarker = string.Concat("gh", "p_", new string('x', 36));
        RequireAbsent("Rejected", rejected, omittedMarker);

        var passed = PublicationAudit.Tested(taskId, authorId, commit, passed: true);
        RequireText("Tested PASS", passed, authorId, taskId, commit, "CI PASS");
        RequireAbsent("Tested PASS", passed, "CI FAIL");

        var failed = PublicationAudit.Tested(taskId, authorId, commit, passed: false);
        RequireText("Tested FAIL", failed, authorId, taskId, commit, "CI FAIL");
        RequireAbsent("Tested FAIL", failed, "CI PASS");
    }

    private static void RequireText(string scenario, string actual, params string[] expected)
    {
        foreach (var detail in expected)
        {
            if (!actual.Contains(detail, StringComparison.Ordinal))
                throw new InvalidOperationException($"Запись {scenario} не содержит ожидаемый фрагмент «{detail}».");
        }
    }

    private static void RequireAbsent(string scenario, string actual, string unexpected)
    {
        if (actual.Contains(unexpected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Запись {scenario} содержит недопустимый фрагмент.");
    }
}
