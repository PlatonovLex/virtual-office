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
        Check(Parse(stream, id).Outcome == "succeeded", "exact resume");
        Check(Parse(stream, wrong).Outcome == "failed", "mismatched resume rejected");
        Check(Parse(start + Item("command_execution", "fake command") + Item("agent_message", "answer") + end).Outcome == "failed", "tool activity rejected");
        Check(Parse(start + Item("agent_message", "answer")).Outcome == "failed", "partial stream rejected");
        Check(Parse(start + Item("agent_message", " ") + end).Outcome == "failed", "empty result rejected");
        Check(Parse(start + Item("agent_message", "answer") + end + "\n" + end).Outcome == "failed", "duplicate turn completion rejected");
        Check(Parse("malformed").Outcome == "failed", "invalid JSONL");
        Check(Parse("", id, 1, "rate limit SECRET").Outcome == "quota" && !Parse("", id, 1, "rate limit SECRET").Output.Contains("SECRET"), "quota and safe error");
        Check(Parse("", id, 1, "session not found").Outcome == "unavailable", "missing session, no silent replacement");
    }
}
