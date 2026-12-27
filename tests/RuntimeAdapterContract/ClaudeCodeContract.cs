using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

internal static class ClaudeCodeContract
{
    public static async Task RunAsync()
    {
        const string expected = "21c7e26b-aacb-4b31-8be1-27736e56ff62";
        const string other = "62c7e26b-aacb-4b31-8be1-27736e56ff62";
        var method = typeof(ClaudeCodeRuntimeAdapter).GetMethod("ParseResult", BindingFlags.Static | BindingFlags.NonPublic)!;
        AgentExecutionResult Parse(string stdout, int exitCode = 0, string stderr = "") =>
            (AgentExecutionResult)method.Invoke(null, [stdout, stderr, exitCode, expected])!;
        string Json(string result = "technical analysis", string session = expected, bool isError = false, string subtype = "success", int turns = 1) =>
            JsonSerializer.Serialize(new { type = "result", subtype, is_error = isError, result, session_id = session, num_turns = turns });
        var passes = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("FAIL Claude contract: " + label);
            Console.WriteLine("PASS Claude contract: " + label); passes++;
        }
        var ok = Parse(Json("analysis " + expected));
        Check(ok.Outcome == "succeeded" && ok.SessionRef == expected && !ok.Output.Contains(expected) && ok.Output.Contains("[session]"), "success, exact session, handle redaction");
        var consultation = Parse(Json("analysis\nOFFICE_CONSULTATION: {\"to\":\"anna\",\"question\":\"А как проверить?\"}"));
        Check(consultation.Outcome == "succeeded" && consultation.Output == "analysis" &&
            consultation.Consultation == new ConsultationProposal("anna", "А как проверить?"), "strict optional consultation envelope");
        Check(Parse(Json("analysis\nOFFICE_CONSULTATION: {\"to\":\"steve\",\"question\":\"self\"}")).Consultation is null &&
            Parse(Json("analysis\nOFFICE_CONSULTATION: {\"to\":\"unknown\",\"question\":\"unknown\"}")).Consultation is null &&
            Parse(Json("analysis\nOFFICE_CONSULTATION: {\"to\":\"anna\",\"question\":\"question\",\"action\":\"delete\"}")).Consultation is null &&
            Parse(Json("analysis\nOFFICE_CONSULTATION: invalid json")).Consultation is null &&
            Parse(Json("Я обсужу это с Анной.")).Consultation is null, "reject invalid/self/unknown/extra-action/natural-language proposals");
        Check(Parse(Json(session: other)).Outcome == "failed", "wrong session rejected");
        Check(Parse(Json(session: "bad-session")).Outcome == "failed", "malformed session rejected");
        Check(Parse(Json(turns: 2)).Outcome == "failed", "multiple turns rejected");
        Check(Parse(Json(result: " ")).Outcome == "failed", "empty output rejected");
        Check(Parse(Json(result: new string('x', 5000))).Output.Length <= 4000, "bounded successful output");
        Check(Parse("not JSON").Outcome == "failed" && Parse("[]").Outcome == "failed", "malformed response rejected");
        var auth = Parse(Json("Failed to authenticate. API Error: 401 OAuth access token has expired. TEST_PRIVATE_ERROR", isError: true), 1);
        Check(auth.Outcome == "unavailable" && !auth.Output.Contains("TEST_PRIVATE_ERROR") && auth.SessionRef is null, "expired token normalized without raw data");
        Check(Parse(Json("usage limit reached TEST_PRIVATE_ERROR", isError: true), 1).Outcome == "quota", "quota normalized");
        Check(Parse(Json("raw-provider-error", subtype: "error_max_budget_usd"), 1).Outcome == "quota", "budget normalized");
        Check(Parse(Json("timed out", isError: true), 1).Outcome == "timeout", "timeout normalized");
        var missingSession = Parse("", 1, "No conversation found with session ID " + expected);
        Check(missingSession.Outcome == "unavailable" && missingSession.SessionRef is null && !missingSession.Output.Contains(expected), "missing native session classified without leaking handle or falling back");
        Check(Parse(Json(), 1).Outcome == "failed", "nonzero exit never success");
        Check(Parse(Json(subtype: "error_max_turns")).Outcome == "failed", "incomplete result not success");
        var dir = Path.Combine(Path.GetTempPath(), "vo-claude-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VirtualOffice:Claude:Enabled"] = "true",
                ["VirtualOffice:Claude:Executable"] = Environment.ProcessPath,
                ["VirtualOffice:Claude:WorkingDirectory"] = dir
            }).Build();
            var adapter = ClaudeCodeRuntimeAdapter.TryCreate(config);
            Check(adapter is not null && adapter.Id == "claude-code-sonnet-v1" && !adapter.IsSimulation, "explicit configured native adapter; no process launched at registration");
            config["VirtualOffice:Claude:Enabled"] = "false";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config) is null, "disabled by default / explicit toggle");
            config["VirtualOffice:Claude:Enabled"] = "true";
            File.WriteAllText(Path.Combine(dir, "fixture.txt"), "fixture");
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config) is null, "non-empty workspace rejected");
            File.Delete(Path.Combine(dir, "fixture.txt"));
            var agent = new AgentView("steve", "Steve", "Tech Lead", "idle", ClaudeCodeRuntimeAdapter.ProviderLabel, [], null,
                ClaudeCodeRuntimeAdapter.AdapterId, "context-steve", "Analyze technical design.");
            var task = new TaskView("t", "Technical task", "description", "backlog", "steve", "medium", "", "");
            var context = new AgentContextView("steve", "context-steve", 0, []);
            var request = new AgentExecutionRequest("run", 1, agent, task, context, null);
            Check((await adapter!.ExecuteAsync(request with { Agent = agent with { Id = "victor" } }, default)).Outcome == "failed", "wrong employee rejected before process launch");
            Check((await adapter.ExecuteAsync(request with { Context = context with { AgentId = "kitty" } }, default)).Outcome == "failed", "foreign context rejected before process launch");
            Check((await adapter.ExecuteAsync(request with { SessionRef = "not-a-uuid" }, default)).Outcome == "failed", "bad stored session rejected without silently starting another");
        }
        finally { Directory.Delete(dir); }
        Console.WriteLine($"PASS {passes} Claude CLI contract groups; parser/config and preflight only, no real process launched.");
    }
}
