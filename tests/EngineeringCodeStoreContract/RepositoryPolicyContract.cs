using System;
using VirtualOffice.Api;

public sealed class RepositoryPolicyContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        Check(0, false, "GitHub не требует APPROVED", "не включён и требует отдельной настройки");
        Check(0, true, "GitHub не требует APPROVED", "При изменении diff GitHub автоматически сбрасывает устаревшие одобрения");
        Check(1, false, "GitHub требует APPROVED", "не включён и требует отдельной настройки");
        Check(1, true, "GitHub требует APPROVED", "При изменении diff GitHub автоматически сбрасывает устаревшие одобрения");
    }

    private static void Check(int approvals, bool dismissStale, string expectedReview, string expectedReset)
    {
        var actual = RepositoryPolicy.Describe(approvals, dismissStale);
        string[] expected =
        [
            $"Число обязательных одобрений GitHub: {approvals}.",
            expectedReview,
            "COMMENT и внутреннее ревью сервиса не засчитываются как APPROVED",
            expectedReset,
            "Для v1 branch protection",
            "Для v2 ограничения записи по веткам и субъектам задаются явно",
            "GitHub не назначает создателю ветки исключительное право записи автоматически"
        ];
        foreach (var fragment in expected)
        {
            if (!actual.Contains(fragment, StringComparison.Ordinal))
                throw new InvalidOperationException($"В отчёте отсутствует «{fragment}» (approvals={approvals}, dismissStale={dismissStale}).");
        }

        var oppositeReview = approvals == 0 ? "GitHub требует APPROVED" : "GitHub не требует APPROVED";
        var oppositeReset = dismissStale ? "Автосброс устаревших одобрений не включён" : "автоматически сбрасывает устаревшие одобрения";
        if (actual.Contains(oppositeReview, StringComparison.Ordinal) || actual.Contains(oppositeReset, StringComparison.Ordinal))
            throw new InvalidOperationException($"Отчёт содержит противоречивое описание правил (approvals={approvals}, dismissStale={dismissStale}).");
    }
}
