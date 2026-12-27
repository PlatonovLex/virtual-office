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
        string WithUsage(string body, string usage) => body[..^1] + ",\"usage\":" + usage + "}";
        const string reported = "{\"input_tokens\":5,\"output_tokens\":2,\"cache_read_input_tokens\":7,\"cache_creation_input_tokens\":3}";
        Check(Parse(WithUsage(Json(), reported)).Usage == new AgentTokenUsage(5, 2, 7, 3, null, 17), "native Claude usage includes uncached input, reads, writes and output exactly once");
        Check(ok.Usage is null && Parse(WithUsage(Json(), "{}" )).Usage is null &&
            Parse(WithUsage(Json(), "\"malformed\"")).Outcome == "succeeded", "missing and malformed usage never invents counts or invalidates answer");
        Check(Parse(WithUsage(Json(), "{\"input_tokens\":5,\"output_tokens\":2}")).Usage ==
            new AgentTokenUsage(5, 2, null, null, null, null), "partial usage preserves known components without invented cache counters");
        Check(Parse(WithUsage(Json(), "{\"input_tokens\":0,\"output_tokens\":0,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0}")).Usage ==
            new AgentTokenUsage(0, 0, 0, 0, null, 0), "explicit zero preserved");
        Check(Parse(WithUsage(Json(), "{\"input_tokens\":-1,\"output_tokens\":\"2\",\"cache_read_input_tokens\":1.5,\"cache_creation_input_tokens\":true}")).Usage is null, "invalid counters rejected without casting or rounding");
        Check(Parse(WithUsage(Json(), "{\"input_tokens\":9223372036854775807,\"output_tokens\":1,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0}")).Usage ==
            new AgentTokenUsage(long.MaxValue, 1, 0, 0, null, null), "overflow invalidates only normalized total");
        var usageQuota = Parse(WithUsage(Json("rate limit", isError: true), reported), 1);
        Check(usageQuota.Outcome == "quota" && usageQuota.Usage?.TotalTokens == 17 && usageQuota.SessionRef is null, "reported usage retained on provider error without session leakage");
        Check(Parse(WithUsage(Json(session: other), reported)).Usage is null, "wrong session usage not attributed");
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
        var budget = Parse(Json("raw-provider-error", subtype: "error_max_budget_usd"), 1);
        Check(budget.Outcome == "budget" && budget.SessionRef is null && !budget.Output.Contains("raw-provider-error"),
            "local budget normalized distinctly from upstream quota without leaking raw data");
        Check(Parse(Json("Budget limit reached", isError: true), 1).Outcome == "budget" &&
              Parse(Json("rate limit reached", isError: true), 1).Outcome == "quota" &&
              Parse(Json("API Error: 429", isError: true), 1).Outcome == "quota", "budget text, explicit API status and real quota distinguished");
        Check(Parse(WithUsage(Json(subtype: "error_max_budget_usd"), reported), 1).Usage?.TotalTokens == 17 &&
              Parse(WithUsage(Json(subtype: "error_max_budget_usd"), "{\"input_tokens\":0,\"output_tokens\":0,\"cache_read_input_tokens\":0,\"cache_creation_input_tokens\":0}"), 1).Usage is null,
              "local budget failure preserves positive reported usage but zero-only usage is unknown");
        Check(Parse(WithUsage(Json(subtype: "error_max_budget_usd"), "{\"input_tokens\":0}"), 1).Usage is null &&
              Parse(WithUsage(Json(subtype: "error_max_budget_usd", session: other), reported), 1).Usage is null,
            "partial zero-only or wrong-session failure usage never attributed");
        Check(Parse(WithUsage(Json("raw-provider-error", isError: true), "{\"input_tokens\":429,\"output_tokens\":403}"), 1).Outcome == "failed" &&
              Parse(Json("native failure 628feed0-429a-4a01-9401-27736e56ff62", isError: true), 1).Outcome == "failed" &&
              Parse(Json("error with token count 4290", isError: true), 1).Outcome == "failed", "unrelated metrics, handles and numbers cannot masquerade as error statuses");
        Check(Parse(Json("analysis of subscription rate limit", subtype: "error_max_turns"), 1).Outcome == "failed" &&
              Parse(Json("analysis of usage limit"), 1).Outcome == "failed" &&
              Parse("{\"result\":\"hit your limit 429\"", 1).Outcome == "failed", "failed answer prose or malformed JSON does not become a quota diagnostic");
        Check(Parse(Json(subtype: "error_during_execution")[..^1] + ",\"errors\":[\"API Error: 429\"]}", 1).Outcome == "quota",
            "recognized terminal errors array can identify upstream status");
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
            Check(adapter is not null && adapter.Id == "claude-code-sonnet-v1" && !adapter.IsSimulation && adapter.MaxBudgetUsd == 1.00m,
                "explicit configured native adapter; liberal $1 default; no process launched at registration");
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "2.50";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 2.50m, "owner can configure a bounded budget per invocation");
            var invalidBudgets = new[] { "", "NaN", "Infinity", "0", "-1", "0.001", "1.001", "10.01", "2,50", "1e0" };
            Check(invalidBudgets.All(b => { config["VirtualOffice:Claude:MaxBudgetUsd"] = b; return ClaudeCodeRuntimeAdapter.TryCreate(config) is null; }),
                "explicit invalid or unlimited budget disables slot instead of silently changing ceiling");
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "0.01";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 0.01m, "minimum valid ceiling");
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "10.00";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 10.00m, "maximum valid ceiling");
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "1.00";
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
