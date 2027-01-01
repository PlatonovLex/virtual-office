using System;
using VirtualOffice.Api;

public sealed class TestedBranchAuditContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        Check(passed: true, taskId: new string('a', 32), expectedStatus: "CI PASS", unexpectedStatus: "CI FAIL");
        Check(passed: false, taskId: new string('b', 32), expectedStatus: "CI FAIL", unexpectedStatus: "CI PASS");
    }

    private static void Check(bool passed, string taskId, string expectedStatus, string unexpectedStatus)
    {
        const string authorId = "audit-fixture-author";
        var commit = new string('c', 40);
        var actual = PublicationAudit.Tested(taskId, authorId, commit, passed);
        string[] expected =
        [
            expectedStatus,
            $"Сотрудник: {authorId}.",
            $"Задача: {taskId}.",
            $"SHA: {commit}.",
            $"Ветка: vo/task-{taskId}."
        ];

        foreach (var detail in expected)
        {
            if (!actual.Contains(detail, StringComparison.Ordinal))
                throw new InvalidOperationException($"Запись {expectedStatus} не содержит ожидаемый фрагмент «{detail}».");
        }

        if (actual.Contains(unexpectedStatus, StringComparison.Ordinal))
            throw new InvalidOperationException($"Запись {expectedStatus} содержит противоположный результат CI.");
    }
}
