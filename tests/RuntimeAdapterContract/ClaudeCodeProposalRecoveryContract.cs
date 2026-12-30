using System.Reflection;
using System.Text.Json;
using VirtualOffice.Api;

internal static class ClaudeCodeProposalRecoveryContract
{
    // Synthetic transcript only. Never read a real provider directory, session or database.
    internal static async Task RunAsync()
    {
        var assembly = typeof(AgentExecutionRequest).Assembly;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var format = assembly.GetType("VirtualOffice.Api.CodeProposalProtocol")!.GetMethod("FormatPrompt", flags)!;
        var read = assembly.GetType("VirtualOffice.Api.ClaudeCodeProposalRecovery")!.GetMethod("ReadAsync", flags)!;
        var home = Directory.CreateTempSubdirectory("vo-claude-recovery-");
        try
        {
            var dir = home.CreateSubdirectory("projects").CreateSubdirectory("slot");
            var session = Guid.NewGuid().ToString("D");
            var task = Guid.NewGuid().ToString("N");
            var path = Path.Combine(dir.FullName, session + ".jsonl");
            var started = DateTimeOffset.UtcNow;
            var finished = started.AddSeconds(20);
            var promptId = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();
            var partId = Guid.NewGuid();
            const string source = "frontend/example.js";
            const string title = "Тест";
            const string description = "Preserve the original source scope.";
            EngineeringCodeBaseline[] files = [new(source, null, null)];
            var prompt = (string)format.Invoke(null, [task, title, description, files])!;
            var proposal = JsonSerializer.Serialize(new { changes = new[] { new { path = source, content = "let x = 1;\n" } } });
            var framed = "```json\n" + proposal + "\n```";
            var user = new { type = "user", sessionId = session, timestamp = started.AddSeconds(1), uuid = promptId,
                isSidechain = false, message = new { role = "user", content = prompt } };
            var attachment = new { type = "attachment", parentUuid = promptId, uuid = attachmentId, sessionId = session,
                timestamp = started.AddSeconds(2), isSidechain = false };
            object Reply(Guid parent, Guid id, string text, string kind = "text", string requestId = "request",
                string messageId = "message", int second = 12, string? sessionId = null, bool side = false, string stop = "end_turn") =>
                new { type = "assistant", parentUuid = parent, uuid = id, requestId, timestamp = started.AddSeconds(second),
                    sessionId = sessionId ?? session, isSidechain = side,
                    message = new { role = "assistant", type = "message", stop_reason = stop, id = messageId,
                        content = new[] { new { type = kind, text } } } };
            var part = Reply(attachmentId, partId, "", "redacted_thinking", second: 8);
            var final = Reply(partId, Guid.NewGuid(), framed);
            Task<string?> Read(string? directory = null, string? expectedSession = null, string? expectedTask = null,
                string? expectedDescription = null, EngineeringCodeBaseline[]? expectedFiles = null) =>
                (Task<string?>)read.Invoke(null, [directory ?? home.FullName, expectedSession ?? session, expectedTask ?? task,
                    title, expectedDescription ?? description, expectedFiles ?? files, started, finished, CancellationToken.None])!;
            string Lines(params object[] events) => string.Join("\n", events.Select(e => JsonSerializer.Serialize(e)));
            int count = 0;
            void Check(bool ok, string reason)
            {
                if (!ok) throw new Exception("FAIL Claude proposal recovery: " + reason);
                count++;
            }
            Check(await Read() is null, "missing native file");
            var good = Lines(user, attachment, part, final);
            File.WriteAllText(path, good);
            Check(await Read() == proposal, "one bounded answer with attachment and split records");
            Check(await Read(expectedDescription: "modified") is null && await Read(expectedTask: Guid.NewGuid().ToString("N")) is null &&
                await Read(expectedFiles: [new("backend/Example.cs", null, null)]) is null, "exact task, title and baseline");
            Check(await Read(expectedSession: "../unexpected") is null &&
                await Read(directory: Path.Combine(home.FullName, "projects", "..")) is null, "unsafe path");
            var duplicate = home.CreateSubdirectory("projects").CreateSubdirectory("other");
            var otherPath = Path.Combine(duplicate.FullName, session + ".jsonl");
            File.Copy(path, otherPath);
            Check(await Read() is null, "ambiguous file");
            File.Delete(otherPath);
            File.WriteAllText(path, Lines(user, Reply(promptId, Guid.NewGuid(), proposal)));
            Check(await Read() == proposal, "direct complete answer");
            foreach (var invalid in new[] {
                "{}", "{", good + "\n{", good.Replace("\"type\":\"user\"", "\"type\":\"assistant\",\"type\":\"user\""),
                Lines(user, user, attachment, part, final), Lines(user, attachment, part, final, final),
                Lines(user, attachment, part), Lines(user, attachment, final), Lines(user, part, final),
                Lines(user, attachment, part, Reply(partId, Guid.NewGuid(), framed, requestId: "other")),
                Lines(user, attachment, part, Reply(partId, Guid.NewGuid(), framed, messageId: "other")),
                Lines(user, attachment, part, Reply(partId, Guid.NewGuid(), framed, second: 7)),
                Lines(user, attachment, part, Reply(partId, Guid.NewGuid(), framed, second: 21)),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed, sessionId: Guid.NewGuid().ToString("D"))),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed, side: true)),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed, stop: "max_tokens")),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed, kind: "tool_use")),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed.Replace(source, "frontend/other.js"))),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed.Replace("let x = 1;", session))),
                Lines(user, Reply(promptId, Guid.NewGuid(), framed + "\nextra")),
                new string(' ', 1024 * 1024 + 1) + good
            })
            {
                File.WriteAllText(path, invalid);
                Check(await Read() is null, "ambiguous, malformed, unrelated, invalid or unsafe evidence");
            }
            Console.WriteLine($"PASS {count} synthetic Claude proposal recovery checks.");
        }
        finally { home.Delete(recursive: true); }
    }
}
