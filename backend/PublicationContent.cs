namespace VirtualOffice.Api;

// Additional policy for new proposals and corrections, never for reading historical snapshots.
// The gateway independently enforces byte, credential, path and revision checks.
public static class PublicationContent
{
    public static bool Allows(string content)
    {
        if (string.IsNullOrEmpty(content))
            return false;

        foreach (var character in content)
        {
            if (character != '\u200B' && !char.IsWhiteSpace(character))
                return true;
        }

        return false;
    }
}
