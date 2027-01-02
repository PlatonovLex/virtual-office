namespace VirtualOffice.Api;

// Read-only explanation in the workspace report. No filesystem operations.
public static class WorkspaceGuidance
{
    public static string Describe(bool interrupted, bool clean, bool merged)
    {
        if (interrupted)
            return "Подготовка прервана. Проверьте карантин и повторите подготовку рабочей копии.";

        if (!clean)
            return "В рабочей копии есть несохранённые изменения. Сохраните изменения перед очисткой.";

        if (!merged)
            return "Рабочая копия чистая. Дождитесь слияния перед очисткой.";

        return "Рабочая копия чистая, изменения слиты. Копию можно удалить вручную.";
    }
}
