using System.Reflection;
using System.Text.Json;
using VirtualOffice.Api;

internal static class CodexCliContract
{
    public static void Run()
    {
        const string id = "21c7e26b-aacb-4b31-8be1-27736e56ff62";
        const string wrong = "62c7e26b-aacb-4b31-8be1-27736e56ff62";
        var method = typeof(CodexCliRuntimeAdapter).GetMethod("Parse", BindingFlags.Static | BindingFlags.NonPublic)!;
        string Line(object value) => JsonSerializer.Serialize(value);
        string start = Line(new { type = "thread.started", thread_id = id }) + "\n" + Line(new { type = "turn.started" }) + "\n";
        string Item(string type, string text) => Line(new { type = "item.completed", item = new { type, text } }) + "\n";
        string end = Line(new { type = "turn.completed" });
        AgentExecutionResult Parse(string stream, string? prior = null, int exit = 0, string stderr = "") =>
            (AgentExecutionResult)method.Invoke(null, [stream, stderr, exit, prior])!;
        void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL Codex contract: " + label); Console.WriteLine("PASS Codex contract: " + label); }
        var stream = start + Item("reasoning", "PRIVATE_REASONING") + Item("agent_message", "Answer " + id) + end;
        var first = Parse(stream);
        Check(first.Outcome == "succeeded" && first.SessionRef == id && !first.Output.Contains(id) && !first.Output.Contains("PRIVATE_REASONING"), "native thread and only final agent text");
        const string reportedEnd = "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":11,\"cached_input_tokens\":4,\"output_tokens\":5,\"reasoning_output_tokens\":2}}";
        var reportedStream = start + Item("agent_message", "Answer") + reportedEnd;
        Check(Parse(reportedStream).Usage == new AgentTokenUsage(11, 5, 4, null, 2, 16), "native Codex usage never double counts cache or reasoning subsets");
        Check(first.Usage is null && Parse(start + Item("agent_message", "answer") + "{\"type\":\"turn.completed\",\"usage\":null}").Usage is null, "missing/malformed usage stays unknown");
        Check(Parse(start + Item("agent_message", "answer") + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":7,\"output_tokens\":0,\"cached_input_tokens\":8,\"reasoning_output_tokens\":-1}}").Usage ==
            new AgentTokenUsage(7, 0, null, null, null, 7), "invalid subsets ignored without double counting; explicit zero retained");
        Check(Parse(start + Item("agent_message", "answer") + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":7,\"output_tokens\":\"5\"}}").Usage ==
            new AgentTokenUsage(7, null, null, null, null, null), "partial usage retained when total unavailable");
        Check(Parse(start + Item("agent_message", "answer") + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":9223372036854775807,\"output_tokens\":1}}").Usage ==
            new AgentTokenUsage(long.MaxValue, 1, null, null, null, null), "total overflow never invalidates answer or raw counts");
        var failedWithUsage = Parse(start + "{\"type\":\"turn.failed\",\"error\":\"rate limit\",\"usage\":{\"input_tokens\":11,\"output_tokens\":5}}", id, 1);
        Check(failedWithUsage.Outcome == "quota" && failedWithUsage.Usage?.TotalTokens == 16, "reported failure usage retained independently of text acceptance");
        Check(Parse(reportedStream, wrong).Usage is null && Parse(reportedStream + "\n" + reportedEnd).Usage is null &&
            Parse(start + Item("agent_message", "partial")).Usage is null, "wrong sessions, ambiguous streams and incomplete turns do not report usage");
        Check(Parse(stream, id).Outcome == "succeeded", "exact resume");
        Check(Parse(stream, wrong).Outcome == "failed", "mismatched resume rejected");
        Check(Parse(start + Item("command_execution", "fake command") + Item("agent_message", "answer") + end).Outcome == "failed", "tool activity rejected");
        Check(Parse(start + Item("agent_message", "answer")).Outcome == "failed", "partial stream rejected");
        Check(Parse(start + Item("agent_message", " ") + end).Outcome == "failed", "empty result rejected");
        Check(Parse(start + Item("agent_message", "answer") + end + "\n" + end).Outcome == "failed", "duplicate turn completion rejected");
        Check(Parse("malformed").Outcome == "failed", "invalid JSONL");
        Check(Parse("", id, 1, "rate limit SECRET").Outcome == "quota" && !Parse("", id, 1, "rate limit SECRET").Output.Contains("SECRET"), "quota and safe error");
        Check(Parse("", id, 1, "session not found").Outcome == "unavailable", "missing session, no silent replacement");

        // A trusted engineering request preserves complete structured transport at a different
        // bound. Store validation/approval is intentionally a separate contract, not a CLI action.
        var documentMethod = typeof(CodexCliRuntimeAdapter).GetMethod("ParseEngineeringDocument", BindingFlags.Static | BindingFlags.NonPublic)!;
        AgentExecutionResult ParseDocument(string input, string? prior = null, int exit = 0, string stderr = "") =>
            (AgentExecutionResult)documentMethod.Invoke(null, [input, stderr, exit, prior])!;
        var longContents = "# Publishing policy\n" + new string('a', 9975) + "\nTAIL";
        var documentJson = "  " + Line(new { path = "docs/github-publishing-policy.md", content = longContents }) + "  ";
        var documentStream = start + Item("reasoning", "PRIVATE_REASONING") + Item("agent_message", documentJson) + reportedEnd;
        var documentResult = ParseDocument(documentStream, id);
        Check(documentResult.Outcome == "succeeded" && documentResult.Output == documentJson && documentResult.Output.Length > 4000 &&
            documentResult.SessionRef == id && documentResult.Usage?.TotalTokens == 16 && documentResult.Consultation is null,
            "engineering document transport keeps exact complete large JSON, native session and usage without clipping");
        Check(Parse(documentStream, id).Output.Length <= 4000, "ordinary text transport remains clipped");
        Check(ParseDocument(start + Item("agent_message", new string('X', 14000)) + reportedEnd, id).Output.Length == 14000,
            "engineering transport exact 14000-character maximum");
        var oversized = ParseDocument(start + Item("agent_message", new string('X', 14001)) + reportedEnd, id);
        Check(oversized.Outcome == "failed" && oversized.Usage?.TotalTokens == 16 && oversized.Output.Length < 4000 && oversized.SessionRef is null,
            "oversize engineering output fails safely without a new session or losing measured token usage");
        Check(ParseDocument(start + Item("agent_message", documentJson + id) + reportedEnd).Outcome == "failed" &&
            ParseDocument(documentStream, wrong).Outcome == "failed", "engineering session echo and wrong resume fail closed");
        Check(ParseDocument(start + Item("agent_message", "{}") + Item("agent_message", documentJson) + reportedEnd).Outcome == "failed" &&
            ParseDocument(start + Item("command_execution", "fixture") + Item("agent_message", documentJson) + reportedEnd).Outcome == "failed" &&
            ParseDocument(start + Item("agent_message", documentJson)).Outcome == "failed", "engineering transport rejects duplicate final answers, tools and incomplete turns");

        var revisionMethod = typeof(CodexCliRuntimeAdapter).GetMethod("ParseEngineeringRevision", BindingFlags.Static | BindingFlags.NonPublic)!;
        AgentExecutionResult ParseRevision(string input, string? prior = null) =>
            (AgentExecutionResult)revisionMethod.Invoke(null, [input, "", 0, prior])!;
        var revisionJson = Line(new { path = "docs/github-publishing-policy.md", content = new string('a', 19_999) + "\n" });
        var revisionStream = start + Item("agent_message", revisionJson) + reportedEnd;
        Check(ParseRevision(revisionStream, id) is { Outcome: "succeeded", Output: var revisionOutput } && revisionOutput == revisionJson &&
              ParseDocument(revisionStream, id).Outcome == "failed", "revision-only expanded transport preserves full 20000-character document without raising initial JSON cap");
        Check(ParseRevision(start + Item("agent_message", new string('X', 40_000)) + reportedEnd, id).Output.Length == 40_000 &&
              ParseRevision(start + Item("agent_message", new string('X', 40_001)) + reportedEnd, id) is { Outcome: "failed", Usage.TotalTokens: 16, Output: var revisionFailure } &&
              revisionFailure.Contains("40000") && revisionFailure.Length < 500,
              "exact revision-only 40000 JSON limit, larger output diagnosed without payload exposure");
        Check(ParseRevision(revisionStream, wrong).Outcome == "failed" &&
              ParseRevision(start + Item("agent_message", revisionJson + id) + reportedEnd, id).Outcome == "failed" &&
              ParseRevision(start + Item("command_execution", "fixture") + Item("agent_message", revisionJson) + reportedEnd, id).Outcome == "failed" &&
              ParseRevision(start + Item("agent_message", "{}") + Item("agent_message", revisionJson) + reportedEnd, id).Outcome == "failed",
              "larger revision transport preserves session/tool/duplicate guards");

        // Exercise the actual store's decoder, not just the native JSONL transport.
        // The historical failure was here, with valid 10806-char decoded Markdown.
        var proposalParser = typeof(OfficeStore).GetMethod("TryParseEngineeringDocumentProposal", BindingFlags.Static | BindingFlags.NonPublic)!;
        var run = new RuntimeRunView("run", "work", "task", "victor", "codex-cli-victor-v1", 1, 1, "running", "", null, null, null, id);
        (bool Accepted, bool TooLarge) Decode(string content, bool revision)
        {
            var json = JsonSerializer.Serialize(new { path = "docs/github-publishing-policy.md", content },
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            object?[] args = [json, run, id, null, revision, false];
            return ((bool)proposalParser.Invoke(null, args)!, (bool)args[5]!);
        }
        Check(Decode(new string('я', 10806), true) == (true, false) &&
            Decode(new string('я', 10806), false) == (false, true) &&
            Decode(new string('я', 20_000), true) == (true, false) &&
            Decode(new string('я', 20_001), true) == (false, true),
            "actual store parser accepts historical 10806-char and maximum 20000-char revisions, preserves initial bound, diagnoses overflow");
        Check(Decode(new string('x', 12000) + id, true) == (false, false) &&
            Decode(new string('x', 12000) + "github_pat_fixture", true) == (false, false),
            "expanded revision decoder still rejects native session IDs and obvious credentials");
    }
}
