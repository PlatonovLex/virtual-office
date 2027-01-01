using System;
using VirtualOffice.Api;

public sealed class AuditBranchWithCommitContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const string taskId = "fedcba98765432100123456789abcdef";
        const string authorId = "audit-fixture-author";
        const string reason = "Проверка ветки не пройдена.";
        var commit = new string('a', 40);

        var published = PublicationAudit.Describe(taskId, authorId, commit, 42, null);
        Check("успех", published, "PR #42 опубликован.", $"Коммит {commit} ожидает независимого ревью.");

        var rejectedWithCommit = PublicationAudit.Describe(taskId, authorId, commit, null, reason);
        Check("отказ с SHA", rejectedWithCommit, reason, $"SHA: {commit}.");

        var rejectedWithoutCommit = PublicationAudit.Describe(taskId, authorId, null, null, reason);
        Check("отказ без SHA", rejectedWithoutCommit, reason);
        if (rejectedWithoutCommit.Contains("SHA", StringComparison.OrdinalIgnoreCase) ||
            rejectedWithoutCommit.Contains("null", StringComparison.OrdinalIgnoreCase) ||
            rejectedWithoutCommit.Contains(commit, StringComparison.Ordinal))
            throw new InvalidOperationException("Запись об отказе без коммита содержит поле SHA или значение коммита.");

        static void Check(string scenario, string actual, params string[] details)
        {
            RequireText(scenario, actual, $"Сотрудник: {authorId}.");
            RequireText(scenario, actual, $"Задача: {taskId}.");
            RequireText(scenario, actual, $"Ветка: vo/task-{taskId}.");
            foreach (var detail in details)
                RequireText(scenario, actual, detail);
        }
    }

    private static void RequireText(string scenario, string actual, string expected)
    {
        if (!actual.Contains(expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Запись аудита ({scenario}) не содержит ожидаемый фрагмент «{expected}».");
    }
}
