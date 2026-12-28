using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

internal static class FourNativeSlotsContract
{
    public static async Task RunAsync()
    {
        // A disposable tree. Credential files below contain exactly a fixture marker, never an auth value.
        var root = Path.Combine(Path.GetTempPath(), "vo-native-slots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var directories = new List<string>();
        string Dir(string name)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            directories.Add(path);
            return path;
        }
        var steveCwd = Dir("steve-workspace");
        var annaCwd = Dir("anna-workspace");
        var annaHome = Dir("anna-home");
        var kittyCwd = Dir("kitty-workspace");
        var kittyHome = Dir("kitty-home");
        var samCwd = Dir("sam-workspace");
        var samHome = Dir("sam-config");
        var samCr = Path.Combine(samHome, ".credentials.json");
        var kittyCr = Path.Combine(kittyHome, "auth.json");
        string? transcript = null;
        var fakeExe = Environment.ProcessPath!;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VirtualOffice:Claude:Enabled"] = "true", ["VirtualOffice:Claude:Executable"] = fakeExe,
            ["VirtualOffice:Claude:WorkingDirectory"] = steveCwd,
            ["VirtualOffice:Codex:Enabled"] = "true", ["VirtualOffice:Codex:Executable"] = fakeExe,
            ["VirtualOffice:Codex:WorkingDirectory"] = annaCwd, ["VirtualOffice:Codex:Home"] = annaHome,
            ["VirtualOffice:KittyCodex:Enabled"] = "true", ["VirtualOffice:KittyCodex:Executable"] = fakeExe,
            ["VirtualOffice:KittyCodex:WorkingDirectory"] = kittyCwd, ["VirtualOffice:KittyCodex:Home"] = kittyHome,
            ["VirtualOffice:SamClaude:Enabled"] = "true", ["VirtualOffice:SamClaude:Executable"] = fakeExe,
            ["VirtualOffice:SamClaude:WorkingDirectory"] = samCwd, ["VirtualOffice:SamClaude:ConfigDirectory"] = samHome
        }).Build();
        var count = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception("FAIL four native slots: " + label);
            count++;
            Console.WriteLine("PASS four native slots: " + label);
        }
        try
        {
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config)?.Id == "claude-code-sonnet-v1" &&
                  CodexCliRuntimeAdapter.TryCreate(config)?.Id == "codex-cli-v1" &&
                  ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is null &&
                  CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is null,
                  "existing bindings available, optional slots without independent file login unavailable");
            File.WriteAllText(samCr, "SYNTHETIC-METADATA-FIXTURE");
            File.WriteAllText(kittyCr, "SYNTHETIC-METADATA-FIXTURE");
            var sam = ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) ?? throw new Exception("Sam fixture failed configuration.");
            var kitty = CodexCliRuntimeAdapter.TryCreate(config, kitty: true) ?? throw new Exception("Kitty fixture failed configuration.");
            Check(sam.Id == "claude-code-sam-sonnet-v1" && kitty.Id == "codex-cli-kitty-v1" &&
                  !sam.IsSimulation && !kitty.IsSimulation, "four unique native runtime ids; fixture auth marker contents not parsed");
            Check(sam.MaxBudgetUsd == 1.00m && ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 1.00m,
                "both Claude slots default independently to liberal $1 per-run estimate");
            config["VirtualOffice:Claude:PrReviewTimeoutSeconds"] = "invalid";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config) is null && ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is not null,
                "invalid Steve PR review timeout never disables Sam's independent slot");
            config["VirtualOffice:Claude:PrReviewTimeoutSeconds"] = "240";
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "2.50";
            config["VirtualOffice:SamClaude:MaxBudgetUsd"] = "1.25";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 2.50m &&
                  ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true)?.MaxBudgetUsd == 1.25m,
                "Steve and Sam budgets configurable separately without changing their runtime bindings");
            config["VirtualOffice:SamClaude:MaxBudgetUsd"] = "0";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is null &&
                  ClaudeCodeRuntimeAdapter.TryCreate(config)?.MaxBudgetUsd == 2.50m,
                "invalid Sam budget never disables or changes Steve");
            config["VirtualOffice:SamClaude:MaxBudgetUsd"] = "1.25";
            config["VirtualOffice:Claude:MaxBudgetUsd"] = "1.00";
            config["VirtualOffice:SamClaude:WorkingDirectory"] = steveCwd;
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is null &&
                  ClaudeCodeRuntimeAdapter.TryCreate(config) is not null, "optional Sam cannot share Steve workspace or disable Steve");
            config["VirtualOffice:SamClaude:WorkingDirectory"] = samCwd;
            config["VirtualOffice:KittyCodex:Home"] = annaHome;
            File.WriteAllText(Path.Combine(annaHome, "auth.json"), "SYNTHETIC-ANNA-FIXTURE");
            Check(CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is null && CodexCliRuntimeAdapter.TryCreate(config) is not null,
                "Kitty cannot share Anna login or disable Anna");
            config["VirtualOffice:KittyCodex:Home"] = kittyHome;
            config["VirtualOffice:KittyCodex:WorkingDirectory"] = samCwd;
            Check(CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is null && ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is null,
                "invalid overlap between optional slots fails closed for both");
            config["VirtualOffice:KittyCodex:WorkingDirectory"] = kittyCwd;
            var descendant = Dir(Path.Combine("anna-home", "sub"));
            File.WriteAllText(Path.Combine(descendant, "auth.json"), "SYNTHETIC-NESTED-FIXTURE");
            config["VirtualOffice:KittyCodex:Home"] = descendant;
            Check(CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is null, "nested native home rejected, not just equal paths");
            config["VirtualOffice:KittyCodex:Home"] = kittyHome;
            config["VirtualOffice:SamClaude:Enabled"] = "false";
            Check(ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is null && CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is not null,
                "Sam explicit availability toggle independent of Kitty");
            config["VirtualOffice:SamClaude:Enabled"] = "true";

            AgentExecutionRequest Request(string employee, IAgentExecutionAdapter adapter) =>
                new("fixture", 1,
                    new AgentView(employee, employee, "role", "idle", adapter.Provider, [], null, adapter.Id, "context-" + employee, "fixture role instruction"),
                    new TaskView("task", "fixture", "fixture assignment", "backlog", employee, "medium", "", ""),
                    new AgentContextView(employee, "context-" + employee, 2,
                    [new("e1", "checkpoint", "PRIVATE-OWN-" + employee, "", null, "manual", 1),
                     new("e2", "checkpoint", "DEMO-MUST-NOT-ENTER-NATIVE-PROMPT", "", null, "scripted-demo", 2)]), null);
            var samRequest = Request("sam", sam);
            var kittyRequest = Request("kitty", kitty);
            Check((await sam.ExecuteAsync(kittyRequest, default)).Outcome == "failed" &&
                (await kitty.ExecuteAsync(samRequest, default)).Outcome == "failed", "cross-employee runtime rejected before executable start");
            Check((await sam.ExecuteAsync(samRequest with { Context = kittyRequest.Context }, default)).Outcome == "failed" &&
                (await kitty.ExecuteAsync(kittyRequest with { Context = samRequest.Context }, default)).Outcome == "failed",
                "foreign persisted context rejected before executable start");
            Check((await sam.ExecuteAsync(samRequest with { SessionRef = "invalid" }, default)).Outcome == "failed" &&
                (await kitty.ExecuteAsync(kittyRequest with { SessionRef = "invalid" }, default)).Outcome == "failed",
                "invalid resume never replaced by a fresh native session");
            foreach (var (employee, native) in new (string, IAgentExecutionAdapter)[] { ("sam",sam), ("kitty",kitty), ("anna",CodexCliRuntimeAdapter.TryCreate(config)!) })
            {
                var r = Request(employee,native);
                Check((await native.ExecuteAsync(r with { Agent = r.Agent with { Role = "Tech Lead" }, Task = r.Task with { ProjectId = "virtual-office", Status = "review" },
                        EngineeringReviewContext = "# Review doc", IsConsultation = true }, default)).Outcome == "failed",
                    "engineering document review rejected by non-Steve native adapter before invocation");
            }
            string Prompt(Type type, AgentExecutionRequest r) => (string)type.GetMethod("BuildPrompt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [r])!;
            var samPrompt = Prompt(typeof(ClaudeCodeRuntimeAdapter), samRequest);
            var kittyPrompt = Prompt(typeof(CodexCliRuntimeAdapter), kittyRequest);
            Check(samPrompt.Contains("Контекст только Сэма") && samPrompt.Contains("PRIVATE-OWN-sam") && !samPrompt.Contains("DEMO-MUST") &&
                !samPrompt.Contains("PRIVATE-OWN-kitty") && kittyPrompt.Contains("Контекст Китти") && kittyPrompt.Contains("PRIVATE-OWN-kitty") &&
                !kittyPrompt.Contains("DEMO-MUST") && !kittyPrompt.Contains("PRIVATE-OWN-sam"), "employee-specific prompt and live-only context history");

            var parse = typeof(ClaudeCodeRuntimeAdapter).GetMethod("ParseResultForEmployee", BindingFlags.Static | BindingFlags.NonPublic)!;
            const string session = "21c7e26b-aacb-4b31-8be1-27736e56ff62";
            AgentExecutionResult Parse(string to, bool consultation) => (AgentExecutionResult)parse.Invoke(null,
            [JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false,
                result = "analysis\nOFFICE_CONSULTATION: {\"to\":\"" + to + "\",\"question\":\"test question\"}",
                session_id = session, num_turns = 1 }), "", 0, session, "sam", consultation, false])!;
            Check(Parse("steve", false).Consultation == new ConsultationProposal("steve", "test question") &&
                Parse("sam", false).Consultation is null && Parse("steve", true).Consultation is null,
                "strict Sam proposal supports Steve, rejects self and never nests consultation stages");
            AgentExecutionResult ParsePlan(string text, bool plan, string employee = "sam", bool consulting = true) =>
                (AgentExecutionResult)parse.Invoke(null,
                    [JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false,
                        result = text, session_id = session, num_turns = 1,
                        usage = new { input_tokens = 1, output_tokens = 2500, cache_read_input_tokens = 2, cache_creation_input_tokens = 3 } }),
                        "", 0, session, employee, consulting, plan])!;
            const string marker = "… [сокращено]";
            var text = "{\"plan\":\"" + new string('x', 4200) + session + "\"}";
            var sanitized = text.Replace(session, "[session]");
            var clipped = sanitized[..(4000 - marker.Length)] + marker;
            Check(ParsePlan(text, true) is { Outcome: "succeeded", Consultation: null, Output: var full } && full == sanitized &&
                ParsePlan(text, false).Output == clipped && ParsePlan(new string('x', 12000), true).Output.Length == 12000,
                "trusted PM response preserves all sanitized text within bound; other response limits unchanged");
            Check(ParsePlan(new string('x', 12001), true) is { Outcome: "failed", SessionRef: null, Usage.TotalTokens: 2506 } &&
                ParsePlan(text, true, "steve").Outcome == "failed" && ParsePlan(text, true, consulting: false).Outcome == "failed",
                "oversized structured response rejected, real usage survives; scope only Sam plan stage");
            Check((await sam.ExecuteAsync(samRequest with { IsProductPlanning = true }, default)).Outcome == "failed" &&
                (await sam.ExecuteAsync(samRequest with { IsProductPlanning = true, IsConsultation = true, IsOwnerChat = true }, default)).Outcome == "failed",
                "structured PM flag outside consultation stage rejected before invocation");

            // One exact disposable session transcript, synthetic records only. No provider call.
            var cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(samCwd));
            var projects = Dir(Path.GetRelativePath(root, Path.Combine(samHome, "projects")));
            var project = Dir(Path.GetRelativePath(root, Path.Combine(projects, Regex.Replace(cwd, "[^A-Za-z0-9]", "-"))));
            transcript = Path.Combine(project, session + ".jsonl");
            var run = new RuntimeRunView("run", "work", "task", "sam", sam.Id, 1, 1, "succeeded",
                "2026-12-27T12:00:00.1234567+04:00", "2026-12-27T12:00:10.0000000+04:00", null, clipped, session);
            var recover = typeof(ClaudeCodeRuntimeAdapter).GetMethod("RecoverProductOutput", BindingFlags.Instance | BindingFlags.NonPublic)!;
            string? Recover(RuntimeRunView r) => (string?)recover.Invoke(sam, [r]);
            string Row(string response, string nativeSession = session, string? nativeCwd = null,
                string timestamp = "2026-12-27T08:00:05Z", string model = ClaudeCodeRuntimeAdapter.Model,
                string messageId = "msg_fixture001", string requestId = "req_fixture001", string blockType = "text",
                string stop = "end_turn") => JsonSerializer.Serialize(new
                {
                    type = "assistant", isSidechain = false, entrypoint = "sdk-cli", userType = "external", uuid = Guid.NewGuid().ToString("D"),
                    requestId, timestamp, sessionId = nativeSession, cwd = nativeCwd ?? cwd,
                    message = new { type = "message", role = "assistant", id = messageId, model, stop_reason = stop,
                        content = new[] { new { type = blockType, text = response } } }
                });
            void Rows(params string[] rows) => File.WriteAllLines(transcript, rows);
            var good = Row(text);
            Rows(Row("thinking", blockType: "thinking"), good, good);
            Check(Recover(run) == sanitized, "one exact clipped legacy PM result verified read-only; duplicate identical final allowed");
            Check(Recover(run with { Output = "wrong prefix" + marker }) is null && Recover(run with { Status = "failed" }) is null &&
                Recover(run with { AgentId = "steve" }) is null && Recover(run with { SessionRef = "invalid" }) is null &&
                Recover(run with { FinishedAt = "2026-12-27T12:00:01+04:00" }) is null,
                "stored prefix, employee, native handle, status and run interval must match");
            Rows(Row(text, nativeSession: Guid.NewGuid().ToString("D")));
            Check(Recover(run) is null, "wrong record session rejected");
            Rows(Row(text, nativeCwd: steveCwd));
            Check(Recover(run) is null, "wrong record cwd rejected");
            Rows(Row(text, model: "different-model"));
            Check(Recover(run) is null, "wrong record model rejected");
            Rows(Row(text, timestamp: "2026-12-27T08:00:11Z"));
            Check(Recover(run) is null, "out-of-run native record rejected");
            Rows(good, Row(text + "conflicting suffix"));
            Check(Recover(run) is null, "same-prefix conflicting full messages rejected");
            Rows(good, Row(text, messageId: "msg_fixture002"));
            Check(Recover(run) is null, "ambiguous native message handles rejected");
            Rows(good, Row(text, blockType: "tool_use"));
            Check(Recover(run) is null, "native tools reject result");
            Rows(Row(text + new string('x', 12000)));
            Check(Recover(run) is null, "oversized native text rejected");
            Rows(Row(text, stop: "max_tokens"));
            Check(Recover(run) is null, "incomplete native message rejected");
            using (var oversized = File.Create(transcript)) oversized.SetLength(16L * 1024 * 1024 + 1);
            Check(Recover(run) is null, "oversized transcript rejected before parsing");
            File.Delete(transcript);
            Check(Recover(run) is null, "missing exact transcript rejected without searching other sessions");
            File.Delete(samCr);
            File.Delete(kittyCr);
            Check((await sam.ExecuteAsync(samRequest, default)).Outcome == "unavailable" &&
                (await kitty.ExecuteAsync(kittyRequest, default)).Outcome == "unavailable",
                "login removal after registration blocks native execution without fallback");
        }
        finally
        {
            if (transcript is not null && File.Exists(transcript)) File.Delete(transcript);
            foreach (var file in new[] { samCr, kittyCr, Path.Combine(annaHome, "auth.json"), Path.Combine(annaHome, "sub", "auth.json") })
                if (File.Exists(file)) File.Delete(file);
            foreach (var directory in directories.AsEnumerable().Reverse()) Directory.Delete(directory);
            Directory.Delete(root);
        }
        Console.WriteLine($"PASS {count} distinct native slots contract groups; no CLI process or model launched.");
    }
}
