namespace VirtualOffice.Api;

// Explanatory text only. Enforcement uses the authenticated GitHub checks.
public static class RepositoryPolicy
{
    public static string Describe(int approvals, bool dismissStale)
    {
        var review = approvals > 0
            ? "GitHub требует APPROVED от ревьюеров с подходящими правами."
            : "GitHub не требует APPROVED по этому правилу.";
        var stale = dismissStale
            ? "При изменении diff GitHub автоматически сбрасывает устаревшие одобрения."
            : "Автосброс устаревших одобрений не включён и требует отдельной настройки.";

        return $"Число обязательных одобрений GitHub: {approvals}. {review} " +
            "COMMENT и внутреннее ревью сервиса не засчитываются как APPROVED в GitHub. " +
            $"{stale} " +
            "Для v1 branch protection может обеспечить публикацию через PR и защиту main. " +
            "При нулевом пороге GitHub не обеспечивает обязательное формальное одобрение по этому правилу. " +
            "Для v2 ограничения записи по веткам и субъектам задаются явно. " +
            "GitHub не назначает создателю ветки исключительное право записи автоматически. " +
            "GitHub.com не предоставляет пользовательские серверные pre-receive hooks.";
    }
}
