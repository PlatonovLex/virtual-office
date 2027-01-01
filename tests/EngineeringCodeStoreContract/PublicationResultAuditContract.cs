using System;
using VirtualOffice.Api;

public sealed class PublicationResultAuditContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const string authorId = "audit-fixture-author";
        const string taskId = "0123456789abcdef0123456789abcdef";
        const string reason = "Проверка ветки не пройдена.";
        var commit = new string('a', 40);

        var published = PublicationAudit.Describe(taskId, authorId, commit, 42, null);
        Check("успех", published, "PR #42", commit);

        var rejected = PublicationAudit.Describe(taskId, authorId, null, null, reason);
        Check("отказ с причиной", rejected, reason);

        var rejectedWithoutReason = PublicationAudit.Describe(taskId, authorId, null, null, null);
        Check("отказ без причины", rejectedWithoutReason, "Публикация не подтверждена.");
        if (rejectedWithoutReason.Contains("null", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Запись об отказе без причины содержит литерал null.");

        static void Check(string scenario, string actual, params string[] expectedDetails)
        {
            if (!actual.Contains(authorId, StringComparison.Ordinal) ||
                !actual.Contains(taskId, StringComparison.Ordinal))
                throw new InvalidOperationException($"Запись аудита ({scenario}) должна содержать ID сотрудника и задачи.");

            foreach (var detail in expectedDetails)
            {
                if (!actual.Contains(detail, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Запись аудита ({scenario}) не содержит ожидаемую деталь: {detail}");
            }
        }
    }
}
