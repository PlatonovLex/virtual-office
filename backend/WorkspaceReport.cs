namespace VirtualOffice.Api;

// Display-only. The gateway checks the run, SHA, job, step and exact signals before
// constructing this input. The report never grants QA or publication authority.
public static class WorkspaceReport
{
    public static string Describe(string commit, int pr, string contract, bool isolated) =>
        $"PR #{pr} · {commit} · Контракт: {contract}" +
        (isolated ? " · Изолированная среда · PASS" : "");
}
