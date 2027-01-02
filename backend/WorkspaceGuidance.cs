namespace VirtualOffice.Api;

// Read-only explanation in the workspace report. No filesystem operations.
public static class WorkspaceGuidance
{
    public static string Describe(bool interrupted,bool clean,bool merged) =>
        interrupted ? "Подготовка прервана." : "Проверьте состояние рабочей копии.";
}
