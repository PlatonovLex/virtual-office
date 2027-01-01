using System;
using System.Threading.Tasks;
using VirtualOffice.Api;

public sealed class PriorCommitContentContract : IBacklogContract
{
    public void Verify(OfficeStore store, EngineeringProject project, Func<OfficeStore> reopen)
    {
        const string firstPath = "frontend/first.js";
        const string secondPath = "frontend/second.js";
        const string tipContent = "export const value = 3;\n";
        if (!EngineeringCodeGateway.TryCodeBytes(tipContent, out _, out var tipSha) || tipSha is null)
            throw new InvalidOperationException("Expected valid synthetic tip content.");

        var firstOid = new string('a', 40);
        var secondOid = new string('b', 40);
        var unchangedEntry = $"100644 blob {new string('c', 40)}\tfrontend/unchanged.js\0";
        var tree = $"100644 blob {firstOid}\t{firstPath}\0" +
            $"100644 blob {secondOid}\t{secondPath}\0" + unchangedEntry;
        EngineeringCodeChange[] changes =
        [
            new(firstPath, null, tipContent, tipSha),
            new(secondPath, null, tipContent, tipSha)
        ];

        Check(true, "export const value = 2;\n", "valid earlier content");
        Check(false, null, "missing earlier blob");
        var forbidden = string.Concat("// gh", "p_", new string('x', 36), "\n");
        Check(false, forbidden, "forbidden marker in earlier blob");

        void Check(bool expected, string? secondContent, string scenario)
        {
            var readFirst = false;
            var readSecond = false;
            Task<string?> ReadBlob(string oid)
            {
                if (oid == firstOid)
                {
                    readFirst = true;
                    return Task.FromResult<string?>("export const value = 1;\n");
                }
                if (oid == secondOid)
                {
                    readSecond = true;
                    return Task.FromResult(secondContent);
                }
                throw new InvalidOperationException("History validation requested an unexpected blob.");
            }

            var actual = PublicationHistory.AcceptsAsync(unchangedEntry, tree, changes, ReadBlob)
                .GetAwaiter().GetResult();
            if (actual != expected || !readSecond || (expected && !readFirst))
                throw new InvalidOperationException($"Prior commit content check failed for {scenario}.");
        }
    }
}
