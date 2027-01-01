namespace VirtualOffice.Api;

// Called inside the publication transaction with verified IDs and a sanitized error.
public static class PublicationAudit
{
    public static string Describe(string taskId, string authorId, string? commit, int? verifiedPr, string? error) =>
        verifiedPr is int number ? $"PR #{number} опубликован. Коммит {commit} ожидает независимого ревью." :
            error ?? "Публикация не подтверждена.";
}
