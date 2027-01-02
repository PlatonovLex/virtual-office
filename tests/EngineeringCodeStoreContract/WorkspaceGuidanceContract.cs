using System;
using VirtualOffice.Api;

public sealed class WorkspaceGuidanceContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        bool[] flags = [false, true];
        foreach (var clean in flags)
        foreach (var merged in flags)
        {
            var interrupted = WorkspaceGuidance.Describe(interrupted: true, clean: clean, merged: merged);
            RequireText(interrupted, "Проверьте карантин", clean, merged, interrupted: true);
            RequireText(interrupted, "повторите подготовку", clean, merged, interrupted: true);
            if (interrupted.Contains("удал", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"При прерванной подготовке появилась подсказка об удалении (clean={clean}, merged={merged}).");
        }

        CheckReady(clean: false, merged: false, expected: "Сохраните изменения");
        CheckReady(clean: false, merged: true, expected: "Сохраните изменения");
        CheckReady(clean: true, merged: false, expected: "Дождитесь слияния");
        CheckReady(clean: true, merged: true, expected: "Копию можно удалить вручную");
    }

    private static void CheckReady(bool clean, bool merged, string expected)
    {
        var text = WorkspaceGuidance.Describe(interrupted: false, clean: clean, merged: merged);
        RequireText(text, expected, clean, merged, interrupted: false);
        if ((!clean || !merged) && text.Contains("удалить", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Подсказка разрешает преждевременное удаление копии (clean={clean}, merged={merged}).");
    }

    private static void RequireText(string text, string fragment, bool clean, bool merged, bool interrupted)
    {
        if (!text.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"В подсказке отсутствует «{fragment}» (interrupted={interrupted}, clean={clean}, merged={merged}).");
    }
}
