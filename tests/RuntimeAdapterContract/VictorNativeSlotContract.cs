using System.Reflection;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

internal static class VictorNativeSlotContract
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "vo-victor-slot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var victorCwd = Dir("victor-workspace");
        var victorHome = Dir("victor-home");
        var annaCwd = Dir("anna-workspace");
        var annaHome = Dir("anna-home");
        var kittyCwd = Dir("kitty-workspace");
        var kittyHome = Dir("kitty-home");
        var steveCwd = Dir("steve-workspace");
        var samCwd = Dir("sam-workspace");
        var samHome = Dir("sam-config");
        var auth = Path.Combine(victorHome, "auth.json");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VirtualOffice:Claude:Enabled"] = "true", ["VirtualOffice:Claude:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:Claude:WorkingDirectory"] = steveCwd,
            ["VirtualOffice:Codex:Enabled"] = "true", ["VirtualOffice:Codex:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:Codex:WorkingDirectory"] = annaCwd, ["VirtualOffice:Codex:Home"] = annaHome,
            ["VirtualOffice:KittyCodex:Enabled"] = "true", ["VirtualOffice:KittyCodex:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:KittyCodex:WorkingDirectory"] = kittyCwd, ["VirtualOffice:KittyCodex:Home"] = kittyHome,
            ["VirtualOffice:SamClaude:Enabled"] = "true", ["VirtualOffice:SamClaude:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:SamClaude:WorkingDirectory"] = samCwd, ["VirtualOffice:SamClaude:ConfigDirectory"] = samHome,
            ["VirtualOffice:VictorCodex:Enabled"] = "true", ["VirtualOffice:VictorCodex:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:VictorCodex:WorkingDirectory"] = victorCwd, ["VirtualOffice:VictorCodex:Home"] = victorHome
        }).Build();
        void Check(bool ok, string message)
        {
            if (!ok) throw new Exception("FAIL Victor native slot: " + message);
            Console.WriteLine("PASS Victor native slot: " + message);
        }
        try
        {
            File.WriteAllText(Path.Combine(annaHome, "auth.json"), "fixture");
            File.WriteAllText(Path.Combine(kittyHome, "auth.json"), "fixture");
            File.WriteAllText(Path.Combine(samHome, ".credentials.json"), "fixture");
            bool PriorAvailable() => CodexCliRuntimeAdapter.TryCreate(config) is not null &&
                ClaudeCodeRuntimeAdapter.TryCreate(config) is not null &&
                CodexCliRuntimeAdapter.TryCreate(config, kitty: true) is not null &&
                ClaudeCodeRuntimeAdapter.TryCreate(config, sam: true) is not null;
            Check(CodexCliRuntimeAdapter.TryCreate(config, victor: true) is null && PriorAvailable(),
                "no independent login disables Victor only");
            File.WriteAllText(auth, "SYNTHETIC-METADATA-ONLY");
            var adapter = CodexCliRuntimeAdapter.TryCreate(config, victor: true) ?? throw new Exception("Victor fixture unavailable");
            Check(adapter.Id == "codex-cli-victor-v1" && !adapter.IsSimulation && PriorAvailable() &&
                CodexCliRuntimeAdapter.TryCreate(config, kitty: true, victor: true) is null,
                "unique fifth native runtime; ambiguous slot flags rejected");
            foreach (var peer in new[] { annaHome, kittyHome, samHome, steveCwd, annaCwd, kittyCwd, samCwd })
            {
                config["VirtualOffice:VictorCodex:WorkingDirectory"] = peer;
                Check(CodexCliRuntimeAdapter.TryCreate(config, victor: true) is null && PriorAvailable(),
                    "Victor cannot share a peer workspace or native home; earlier slots remain available");
            }
            config["VirtualOffice:VictorCodex:WorkingDirectory"] = victorCwd;
            config["VirtualOffice:VictorCodex:Home"] = kittyHome;
            Check(CodexCliRuntimeAdapter.TryCreate(config, victor: true) is null && PriorAvailable(), "Victor cannot borrow Kitty login");
            var nested = Dir(Path.Combine("anna-home", "nested"));
            File.WriteAllText(Path.Combine(nested, "auth.json"), "fixture");
            config["VirtualOffice:VictorCodex:Home"] = nested;
            Check(CodexCliRuntimeAdapter.TryCreate(config, victor: true) is null && PriorAvailable(), "nested peer home rejected");
            config["VirtualOffice:VictorCodex:Home"] = victorHome;
            AgentExecutionRequest request = new("fixture", 1,
                new("victor", "Виктор", "Developer", "idle", adapter.Provider, [], null, adapter.Id, "victor-context", "fixture role"),
                new("task", "fixture", "developer planning", "backlog", "victor", "medium", "", ""),
                new("victor", "victor-context", 2,
                [new("e1", "note", "VICTOR-OWN-MARKER", "", null, "manual", 1),
                 new("e2", "checkpoint", "DEMO-EXCLUDED-MARKER", "", null, "scripted-demo", 2)]), null);
            async Task<bool> Fails(AgentExecutionRequest r) => (await adapter.ExecuteAsync(r, default)).Outcome == "failed";
            Check(await Fails(request with { Agent = request.Agent with { Id = "kitty" } }) &&
                await Fails(request with { Agent = request.Agent with { RuntimeId = "codex-cli-kitty-v1" } }) &&
                await Fails(request with { Context = request.Context with { AgentId = "anna" } }) &&
                await Fails(request with { Context = request.Context with { ContextId = "anna-context" } }) &&
                await Fails(request with { Task = request.Task with { AssigneeId = "foxy" } }) &&
                await Fails(request with { IsProductPlanning = true }) &&
                await Fails(request with { SessionRef = "invalid" }),
                "foreign employee, runtime, context, task, planning and resume fail before executable start");
            var prompt = (string)typeof(CodexCliRuntimeAdapter).GetMethod("BuildPrompt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [request])!;
            Check(prompt.Contains("Ты Виктор, разработчик") && prompt.Contains("Контекст Виктора") &&
                prompt.Contains("VICTOR-OWN-MARKER") && !prompt.Contains("DEMO-EXCLUDED-MARKER") &&
                prompt.Contains("без действий в репозитории") && prompt.Contains("отдельный инженерный workflow") &&
                prompt.Contains("OFFICE_CONSULTATION") && !prompt.Contains("victor (разработчик)"),
                "developer text-only prompt, own non-demo context, no self consultation");
            var document = request with {
                Task = request.Task with { ProjectId = "virtual-office", WorkspaceState = "ready", Status = "in_progress" },
                EngineeringDocumentContext = "SELECTED-GATEWAY-DOC-CONTEXT\nGitHub read and isolated clone measured. Push not tested."
            };
            var documentPrompt = (string)typeof(CodexCliRuntimeAdapter).GetMethod("BuildPrompt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [document])!;
            Check(documentPrompt.Contains("VICTOR_ENGINEERING_DOCUMENT_PROPOSAL_V1") &&
                documentPrompt.Contains("docs/github-publishing-policy.md") && documentPrompt.Contains("SELECTED-GATEWAY-DOC-CONTEXT") &&
                documentPrompt.Contains("developer planning") && documentPrompt.Contains("10000") && documentPrompt.Contains("14000") &&
                documentPrompt.Contains("branch protection") && documentPrompt.Contains("не подтверждают права записи") &&
                documentPrompt.Contains("Не вызывай инструменты, не читай и не меняй файлы") &&
                !documentPrompt.Contains("VICTOR-OWN-MARKER") && !documentPrompt.Contains("DEMO-EXCLUDED-MARKER") &&
                !documentPrompt.Contains("OFFICE_CONSULTATION"),
                "trusted engineering document prompt sends only selected gateway data and task; no tools, consultations or full private notes");
            var revision = document with { IsEngineeringRevision = true, EngineeringDocumentContext = "VERIFIED-PREVIOUS-DOC\nVERIFIED-FINDINGS\n" + new string('x', 26000) };
            var revisionPrompt = (string)typeof(CodexCliRuntimeAdapter).GetMethod("BuildPrompt", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [revision])!;
            Check(revisionPrompt.Contains("VICTOR_ENGINEERING_DOCUMENT_REVISION_V1") && revisionPrompt.Contains("VERIFIED-PREVIOUS-DOC") &&
                revisionPrompt.Contains("VERIFIED-FINDINGS") && revisionPrompt.Contains("20000") && revisionPrompt.Contains("40000") &&
                revisionPrompt.Contains("vo/task-") && !revisionPrompt.Contains("developer planning") &&
                !revisionPrompt.Contains("VICTOR-OWN-MARKER") && !revisionPrompt.Contains("OFFICE_CONSULTATION"),
                "revision prompt contains only verified prior document/findings, exact path and no private task or office notes");
            Check(await Fails(revision with { EngineeringDocumentContext = null }) &&
                await Fails(revision with { EngineeringDocumentContext = new string('x', 28001) }) && await Fails(revision with { IsOwnerChat = true }),
                "revision accepts no unbounded context or owner chat fallback");
            var claimedType = typeof(AgentExecutionRequest).Assembly.GetType("VirtualOffice.Api.ClaimedRun")!;
            var deadline = typeof(RuntimeOrchestrator).GetMethod("ExecutionDeadlineSeconds", BindingFlags.Static | BindingFlags.NonPublic)!;
            int Outer(AgentExecutionRequest r) => (int)deadline.Invoke(null, [Activator.CreateInstance(claimedType,
                new RuntimeRunView("run","work","task","victor",adapter.Id,1,1,"running","",null,null,null,null),r),adapter])!;
            Check(Outer(revision)==245 && Outer(document)==90 && Outer(request)==90, "bounded 240s plus grace for revision only");
            Check(await Fails(document with { IsOwnerChat = true }) &&
                await Fails(document with { IsConsultation = true }) &&
                await Fails(document with { IsProductPlanning = true }) &&
                await Fails(document with { EngineeringDocumentContext = " " }) &&
                await Fails(document with { EngineeringDocumentContext = new string('x', 8001) }) &&
                await Fails(document with { Agent = document.Agent with { Role = "Architect" } }) &&
                await Fails(document with { Task = document.Task with { ProjectId = null } }) &&
                await Fails(document with { Task = document.Task with { ProjectId = "other" } }) &&
                await Fails(document with { Task = document.Task with { WorkspaceState = "not_prepared" } }) &&
                await Fails(document with { Task = document.Task with { Status = "backlog" } }) &&
                await Fails(document with { Task = document.Task with { TeamWorkId = "other" } }),
                "document mode rejects unrelated, unprepared, out-of-bounds and text-chat requests before executable start");
            foreach (var peer in new[] { (Adapter: CodexCliRuntimeAdapter.TryCreate(config)!, Employee: "anna"),
                                         (Adapter: CodexCliRuntimeAdapter.TryCreate(config, kitty: true)!, Employee: "kitty") })
            {
                var wrongDoc = document with {
                    Agent = document.Agent with { Id = peer.Employee, RuntimeId = peer.Adapter.Id, ContextId = "other-context" },
                    Task = document.Task with { AssigneeId = peer.Employee },
                    Context = document.Context with { AgentId = peer.Employee, ContextId = "other-context" }
                };
                Check((await peer.Adapter.ExecuteAsync(wrongDoc, default)).Outcome == "failed",
                    "document mode cannot be executed by a separately bound non-Victor slot");
            }
            Check((await adapter.ExecuteAsync(request with { EngineeringReviewContext = "# Review doc", IsConsultation = true }, default)).Outcome == "failed",
                "Victor cannot impersonate independent Steve review");
            File.Delete(auth);
            Check((await adapter.ExecuteAsync(request, default)).Outcome == "unavailable" && PriorAvailable(),
                "removed credential marker fails before invocation, no fallback");
            File.WriteAllText(auth, "fixture");
            File.WriteAllText(Path.Combine(victorCwd, "accidental-file"), "fixture");
            Check((await adapter.ExecuteAsync(request, default)).Outcome == "unavailable", "nonempty Victor conversation workspace fails before invocation");
            Console.WriteLine("PASS Victor adapter contract; no real CLI, provider or production DB used.");
        }
        finally
        {
            // Only the exact GUID-named fixture directory just created above is removed.
            var resolvedRoot = Path.GetFullPath(root);
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (Path.GetDirectoryName(resolvedRoot) == parent && Path.GetFileName(resolvedRoot).StartsWith("vo-victor-slot-", StringComparison.Ordinal))
                Directory.Delete(resolvedRoot, recursive: true);
        }
    }
}
