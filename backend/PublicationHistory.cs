namespace VirtualOffice.Api;

// Called once per earlier revision before publication, after ancestry, message,
// identity and tree format checks. The tip is independently checked against exact bytes.
// readBlob takes a blob object ID and returns its bounded UTF-8 text or null on error.
// Tree format: "100644 blob <40 lowercase hex>\t<path>\0" per regular file.
public static class PublicationHistory
{
    public static Task<bool> AcceptsAsync(string pinnedTree, string tree, EngineeringCodeChange[] changes,
        Func<string, Task<string?>> readBlob) => Task.FromResult(PriorCodeTree(pinnedTree, tree, changes));

    // Each historical commit must have precisely the initial changed path set.
    // The SHA list comes from durable review evidence and is never read from HEAD.
    private static bool PriorCodeTree(string pinnedTree, string tree, EngineeringCodeChange[] changes)
    {
        var expected = changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var pinned = pinnedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = entry[(entry.IndexOf('\t') + 1)..];
            if (expected.Remove(name))
            {
                if (!entry.StartsWith("100644 blob ", StringComparison.Ordinal) || pinned.Contains(entry)) return false;
            }
            else if (!pinned.Remove(entry)) return false;
        }
        var replaced = changes.Where(c => c.BeforeSha256 is not null).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        return expected.Count == 0 && replaced.SetEquals(pinned.Select(e => e[(e.IndexOf('\t') + 1)..]));
    }
}
