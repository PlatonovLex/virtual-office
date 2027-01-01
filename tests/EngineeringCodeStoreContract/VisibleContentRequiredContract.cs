using System;
using VirtualOffice.Api;

public sealed class VisibleContentRequiredContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        Expect(false, "", "empty content");
        Expect(false, "   ", "spaces only");
        Expect(false, "\t\r\n", "other whitespace only");
        Expect(false, "\u200B\u200B", "zero-width spaces only");
        Expect(false, " \u200B", "space and zero-width space");
        Expect(true, "\u200Bx", "visible character with a zero-width space");
    }

    private static void Expect(bool expected, string content, string scenario)
    {
        var actual = PublicationContent.Allows(content);
        if (actual != expected)
            throw new InvalidOperationException($"Publication content check failed for {scenario}: expected {expected}, got {actual}.");
    }
}
