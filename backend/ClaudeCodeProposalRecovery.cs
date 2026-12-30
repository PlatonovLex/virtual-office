using System.Text.Json;

namespace VirtualOffice.Api;

/// <summary>
/// Read-only recovery of a single scoped Claude turn. The config directory, session,
/// time interval and original task must come from the service, never from a request.
/// The transcript is local evidence, not an authorization to apply or publish.
/// </summary>
internal static class ClaudeCodeProposalRecovery
{
    private const int MaxTranscript = 16 * 1024 * 1024;
    private const int MaxLine = 1024 * 1024;
    private static readonly JsonDocumentOptions Options = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    internal static async Task<string?> ReadAsync(string configDirectory, string sessionRef, string taskId,
        string title, string description, EngineeringCodeBaseline[] baselines,
        DateTimeOffset started, DateTimeOffset finished, CancellationToken ct)
    {
        if (!Guid.TryParseExact(sessionRef, "D", out var session) || session == Guid.Empty ||
            !Guid.TryParseExact(taskId, "N", out var task) || task == Guid.Empty ||
            finished <= started || finished - started > TimeSpan.FromSeconds(330) ||
            !EngineeringCodeGateway.ValidBaselines(baselines)) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var path = FindTranscript(configDirectory, session, ct);
            if (path is null) return null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var size = stream.Length;
            if (size is <= 0 or > MaxTranscript || path != FindTranscript(configDirectory, session, ct)) return null;
            var bytes = new byte[(int)size];
            try
            {
                await stream.ReadExactlyAsync(bytes, ct);
                if (stream.Length != size) return null;
                var prompt = CodeProposalProtocol.FormatPrompt(taskId, title, description, baselines);
                var answer = ReadTurn(bytes, sessionRef, prompt, started, finished, ct);
                return CodeProposalProtocol.TryReadResponse(answer, CodeProposalProtocol.BuildContext(baselines),
                    sessionRef, out var proposal) ? proposal : null;
            }
            finally { Array.Clear(bytes); }
        }
        // Do not send native paths, transcript fragments or provider handles to the caller.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or JsonException or InvalidOperationException or ArgumentException or NotSupportedException or FormatException
            or KeyNotFoundException)
        {
            return null;
        }
    }

    private static string? FindTranscript(string home, Guid session, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(home) || home.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.TrimEndingDirectorySeparator(home) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)) ||
            !RuntimeSlotPaths.SafeDirectory(home, false)) return null;
        var projects = Path.Combine(home, "projects");
        if (!RuntimeSlotPaths.SafeDirectory(projects, false)) return null;
        string? found = null;
        var count = 0;
        foreach (var folder in Directory.EnumerateDirectories(projects))
        {
            ct.ThrowIfCancellationRequested();
            if (++count > 128 || !RuntimeSlotPaths.SafeDirectory(folder, false)) return null;
            var file = Path.Combine(folder, session.ToString("D") + ".jsonl");
            if (!File.Exists(file)) continue;
            if (found is not null || (File.GetAttributes(file) &
                (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return null;
            found = file;
        }
        return found;
    }

    private static string? ReadTurn(ReadOnlyMemory<byte> bytes, string session, string prompt,
        DateTimeOffset started, DateTimeOffset finished, CancellationToken ct)
    {
        // Claude may split one reply across records. Only follow a unique, chronological
        // chain from this exact prompt through its attachments and identical request/message
        // IDs. Only the final text block may contribute bytes to the proposal.
        Guid? previous = null;
        var seen = new HashSet<Guid>();
        var last = started;
        string? request = null, message = null, answer = null;
        while (!bytes.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            var newline = bytes.Span.IndexOf((byte)'\n');
            var line = newline < 0 ? bytes : bytes[..newline];
            bytes = newline < 0 ? default : bytes[(newline + 1)..];
            if (line.Length > MaxLine) return null;
            if (line.IsEmpty) continue;
            using var doc = JsonDocument.Parse(line, Options);
            var record = doc.RootElement;
            var type = record.GetProperty("type").GetString();
            if (type is not ("user" or "attachment" or "assistant")) continue;
            if (!record.TryGetProperty("timestamp", out var time) || !time.TryGetDateTimeOffset(out var timestamp)) return null;
            if (timestamp < started || timestamp > finished) continue;
            if (timestamp < last || answer is not null || record.GetProperty("isSidechain").ValueKind != JsonValueKind.False ||
                !record.GetProperty("sessionId").ValueEquals(session) || !record.GetProperty("uuid").TryGetGuid(out var id) ||
                id == Guid.Empty || !seen.Add(id) || seen.Count > 32) return null;
            last = timestamp;
            if (previous is null)
            {
                if (type != "user") return null;
                var input = record.GetProperty("message");
                if (!input.GetProperty("role").ValueEquals("user") || !input.GetProperty("content").ValueEquals(prompt)) return null;
                previous = id;
                continue;
            }
            if (type == "user" || !record.GetProperty("parentUuid").TryGetGuid(out var parent) || parent != previous) return null;
            previous = id;
            if (type == "attachment" && request is null) continue;
            if (type != "assistant") return null;
            var reply = record.GetProperty("message");
            var requestId = record.GetProperty("requestId").GetString();
            var messageId = reply.GetProperty("id").GetString();
            if (!reply.GetProperty("role").ValueEquals("assistant") || !reply.GetProperty("type").ValueEquals("message") ||
                string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(messageId) ||
                request is not null && (request != requestId || message != messageId)) return null;
            request = requestId;
            message = messageId;
            var blocks = reply.GetProperty("content");
            if (blocks.GetArrayLength() != 1) return null;
            var block = blocks[0];
            switch (block.GetProperty("type").GetString())
            {
                case "thinking" or "redacted_thinking":
                    // Metadata only. Never materialize private block contents.
                    break;
                case "text" when reply.GetProperty("stop_reason").ValueEquals("end_turn"):
                    answer = block.GetProperty("text").GetString();
                    if (string.IsNullOrWhiteSpace(answer)) return null;
                    break;
                default:
                    return null;
            }
        }
        return answer;
    }
}
