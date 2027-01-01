namespace VirtualOffice.Api;

// Called once per earlier revision before publication, after ancestry, message,
// identity and tree format checks. The tip is independently checked against exact bytes.
// readBlob takes a blob object ID and returns its bounded UTF-8 text or null on error.
// Tree format: "100644 blob <40 lowercase hex>\t<path>\0" per regular file.
public static class PublicationHistory
{
    private const string BlobPrefix = "100644 blob ";

    public static async Task<bool> AcceptsAsync(string pinnedTree, string tree, EngineeringCodeChange[] changes,
        Func<string, Task<string?>> readBlob)
    {
        if (!PriorCodeTree(pinnedTree, tree, changes, out var changedBlobIds))
            return false;

        foreach (var blobId in changedBlobIds)
        {
            var content = await readBlob(blobId);
            if (content is null || !EngineeringCodeGateway.TryCodeBytes(content, out _, out _))
                return false;
        }
        return true;
    }

    // Each historical commit must have precisely the initial changed path set.
    // The SHA list comes from durable review evidence and is never read from HEAD.
    private static bool PriorCodeTree(string pinnedTree, string tree, EngineeringCodeChange[] changes,
        out List<string> changedBlobIds)
    {
        changedBlobIds = new List<string>(changes.Length);
        var expected = changes.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        var pinned = pinnedTree.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\t');
            var name = entry[(separator + 1)..];
            if (expected.Remove(name))
            {
                if (separator != BlobPrefix.Length + 40 ||
                    !entry.StartsWith(BlobPrefix, StringComparison.Ordinal) || pinned.Contains(entry))
                    return false;

                var blobId = entry[BlobPrefix.Length..separator];
                if (blobId.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
                    return false;
                changedBlobIds.Add(blobId);
            }
            else if (!pinned.Remove(entry)) return false;
        }
        var replaced = changes.Where(c => c.BeforeSha256 is not null).Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
        return expected.Count == 0 && replaced.SetEquals(pinned.Select(e => e[(e.IndexOf('\t') + 1)..]));
    }
}
