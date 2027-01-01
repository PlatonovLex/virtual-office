namespace VirtualOffice.Api;

// Called inside the publication transaction with verified IDs and a sanitized error.
public static class PublicationAudit
{
    // Server-owned inputs only. No source, runner output or arbitrary provider text.
    public static string Rejected(string taskId, string authorId, string safeReason) =>
        $"{safeReason} Сотрудник: {authorId}. Задача: {taskId}. Ветка: vo/task-{taskId}.";

    public static string Tested(string taskId, string authorId, string commit, bool passed) =>
        $"CI {(passed ? "PASS" : "FAIL")}. Сотрудник: {authorId}. Задача: {taskId}. SHA: {commit}. Ветка: vo/task-{taskId}.";

    public static string Describe(string taskId, string authorId, string? commit, int? verifiedPr, string? error)
    {
        var result = verifiedPr is int number
            ? $"PR #{number} опубликован. Коммит {commit} ожидает независимого ревью."
            : error ?? "Публикация не подтверждена.";
        var commitDetail = verifiedPr is null && commit is not null ? $" SHA: {commit}." : "";
        return $"{result} Сотрудник: {authorId}. Задача: {taskId}. Ветка: vo/task-{taskId}.{commitDetail}";
    }
}
