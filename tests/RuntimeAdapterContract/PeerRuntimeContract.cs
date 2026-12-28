using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using VirtualOffice.Api;

// Contract-only checks. Never launch any real CLI: accepted paths are checked by prompt,
// timeout and parsers, and invalid paths must fail before execution in a synthetic directory.
internal static class PeerRuntimeContract
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "vo-peer-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var foxyCwd = Dir("foxy-workspace"); var foxyHome = Dir("foxy-config");
        var victorCwd = Dir("victor-workspace"); var victorHome = Dir("victor-home");
        File.WriteAllText(Path.Combine(foxyHome, ".credentials.json"), "fixture-only");
        File.WriteAllText(Path.Combine(victorHome, "auth.json"), "fixture-only");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VirtualOffice:FoxyClaude:Enabled"] = "true", ["VirtualOffice:FoxyClaude:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:FoxyClaude:WorkingDirectory"] = foxyCwd, ["VirtualOffice:FoxyClaude:ConfigDirectory"] = foxyHome,
            ["VirtualOffice:VictorCodex:Enabled"] = "true", ["VirtualOffice:VictorCodex:Executable"] = Environment.ProcessPath,
            ["VirtualOffice:VictorCodex:WorkingDirectory"] = victorCwd, ["VirtualOffice:VictorCodex:Home"] = victorHome
        }).Build();
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("FAIL peer runtime: " + label);
            Console.WriteLine("PASS peer runtime: " + label);
        }
        try
        {
            var foxy = ClaudeCodeRuntimeAdapter.TryCreate(config, foxy: true) ?? throw new Exception("Foxy fixture unavailable");
            var victor = CodexCliRuntimeAdapter.TryCreate(config, victor: true) ?? throw new Exception("Victor fixture unavailable");
            var session = Guid.NewGuid().ToString("D");
            AgentExecutionRequest Request(string id, IAgentExecutionAdapter adapter) => new("run", 1,
                new(id,id,"Developer","idle",adapter.Provider,[],null,adapter.Id,"ctx-" + id,"private-instructions"),
                new TaskView("task","private-title","private-owner-description","in_progress",id,"medium","","") with { ProjectId = "virtual-office", WorkspaceState = "ready" },
                new(id,"ctx-" + id,1,[new("entry","note","PRIVATE-HISTORY-NOT-REVIEW-EVIDENCE","",null,"manual",1)]), session);
            var fox = Request("foxy", foxy); var vic = Request("victor", victor);
            var foxyProposal = fox with { EngineeringDocumentContext = "GATEWAY-VERIFIED-CONTEXT" };
            var foxyRevision = foxyProposal with { IsEngineeringRevision = true, EngineeringDocumentContext = "VERIFIED-PRIOR-DOC\nVERIFIED-FINDINGS" };
            EngineeringPrReviewIdentity Identity(string author) => new(42,new('a',40),new('b',40),AuthorId: author);
            var foxyReviewer = fox with { EngineeringPrReview = Identity("victor"), EngineeringReviewContext = "# Actual exact document", IsConsultation = true };
            var victorReviewer = vic with { EngineeringPrReview = Identity("foxy"), EngineeringReviewContext = "# Actual exact document", IsConsultation = true };
            int Timeout(IAgentExecutionAdapter adapter, AgentExecutionRequest request) => (int)adapter.GetType().GetMethod("ExecutionTimeoutSeconds", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(adapter,[request])!;
            string Prompt(IAgentExecutionAdapter adapter, AgentExecutionRequest request) => (string)adapter.GetType().GetMethod("BuildPrompt",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[request])!;
            var proposalPrompt = Prompt(foxy,foxyProposal); var revisionPrompt = Prompt(foxy,foxyRevision);
            Check(proposalPrompt.Contains("FOXY_ENGINEERING_DOCUMENT_PROPOSAL_V1") && proposalPrompt.Contains("GATEWAY-VERIFIED-CONTEXT") && !proposalPrompt.Contains("PRIVATE-HISTORY"), "Foxy proposal uses selected data only");
            Check(revisionPrompt.Contains("FOXY_ENGINEERING_DOCUMENT_REVISION_V1") && revisionPrompt.Contains("VERIFIED-FINDINGS") && !revisionPrompt.Contains("private-title") && !revisionPrompt.Contains("PRIVATE-HISTORY"), "Foxy correction receives verified previous document/findings only");
            Check(Timeout(foxy,foxyProposal) == 85 && Timeout(foxy,foxyRevision) == 240 && Timeout(foxy,foxyReviewer) == 240 && Timeout(victor,victorReviewer) == 240 && Timeout(victor,vic) == 85, "bounded author, peer review and revision deadlines");
            foreach (var (adapter, req) in new (IAgentExecutionAdapter,AgentExecutionRequest)[] { (foxy,foxyReviewer), (victor,victorReviewer) })
            {
                var prompt = Prompt(adapter,req);
                Check(prompt.Contains("ENGINEERING_GITHUB_PR_REVIEW_V1") && prompt.Contains(new string('a',40)) && prompt.Contains("# Actual exact document") && prompt.Contains("3500") && !prompt.Contains("PRIVATE-HISTORY") && !prompt.Contains("private-title") && !prompt.Contains("private-owner-description"), "exact revision prompt excludes private task/history: " + req.Agent.Id);
                var selfReview = req with { EngineeringPrReview = Identity(req.Agent.Id) };
                Check(Timeout(adapter,selfReview) == 85 && (await adapter.ExecuteAsync(selfReview,default)).Outcome == "failed", "self-review refused before executable start: " + req.Agent.Id);
                Check((await adapter.ExecuteAsync(req with { EngineeringPrReview = Identity(req.Agent.Id) with { AuthorId = null } },default)).Outcome == "failed" &&
                    (await adapter.ExecuteAsync(req with { IsOwnerChat = true },default)).Outcome == "failed" &&
                    (await adapter.ExecuteAsync(req with { Context = req.Context with { ContextId = "foreign" } },default)).Outcome == "failed", "untrusted, owner or foreign-context review refused: " + req.Agent.Id);
            }
            Check((await foxy.ExecuteAsync(foxyProposal with { IsConsultation = true },default)).Outcome == "failed" &&
                (await foxy.ExecuteAsync(foxyProposal with { Task = foxyProposal.Task with { WorkspaceState = "blocked" } },default)).Outcome == "failed", "Foxy author wrong workspace/mode refused");

            string Claude(string answer) => JsonSerializer.Serialize(new { type="result", subtype="success", is_error=false, result=answer, session_id=session, num_turns=1, usage=new { input_tokens=9, output_tokens=2, cache_creation_input_tokens=0, cache_read_input_tokens=0 } });
            string L(object v) => JsonSerializer.Serialize(v) + "\n";
            string Codex(string answer, string itemType="agent_message") => L(new { type="thread.started", thread_id=session }) + L(new { type="turn.started" }) + L(new { type="item.completed", item=new { type=itemType,text=answer } }) + L(new { type="turn.completed", usage=new { input_tokens=10,cached_input_tokens=2,output_tokens=2 } });
            var parseClaudeDoc = typeof(ClaudeCodeRuntimeAdapter).GetMethod("ParseEngineeringDocumentResult", BindingFlags.Static|BindingFlags.NonPublic)!;
            AgentExecutionResult ClaudeDoc(string answer,bool revision=false,string employee="foxy") => (AgentExecutionResult)parseClaudeDoc.Invoke(null,[Claude(answer),"",0,session,employee,revision])!;
            var longDoc = JsonSerializer.Serialize(new { path="docs/github-publishing-policy.md", content=new string('x',19_999)+"\n" });
            Check(ClaudeDoc(longDoc,true) is { Outcome:"succeeded", SessionRef:var s, Output:var result } && s==session && result==longDoc && ClaudeDoc(longDoc).Outcome=="failed" && ClaudeDoc(longDoc,true,"steve").Outcome=="failed", "Foxy revision transports complete text, never clips and rejects wrong role/initial bound");
            var good = "{\"decision\":\"changes_requested\",\"summary\":\"Specific defect\",\"findings\":[\"Require exact checks.\"]}";
            var parseClaudeReview = typeof(ClaudeCodeRuntimeAdapter).GetMethod("ParseEngineeringReviewResult", BindingFlags.Static|BindingFlags.NonPublic)!;
            AgentExecutionResult FoxyReview(string answer) => (AgentExecutionResult)parseClaudeReview.Invoke(null,[Claude(answer),"",0,session,"foxy",true])!;
            var parseCodexReview = typeof(CodexCliRuntimeAdapter).GetMethod("ParseEngineeringReview", BindingFlags.Static|BindingFlags.NonPublic)!;
            AgentExecutionResult VictorReview(string answer,string itemType="agent_message") => (AgentExecutionResult)parseCodexReview.Invoke(null,[Codex(answer,itemType),"",0,session])!;
            Check(FoxyReview(good) is { Outcome:"succeeded", Output:var f } && f==good && VictorReview(good) is { Outcome:"succeeded", Output:var v } && v==good, "both native peers return structured independent verdict");
            foreach(var malformed in new[]{"not JSON", good.Replace("changes_requested","approve"),good.Replace("Specific defect",session),good[..^1]+",\"extra\":true}"})
                Check(FoxyReview(malformed).Outcome=="failed" && VictorReview(malformed).Outcome=="failed", "both peers reject invalid/contradictory/session-bearing verdicts");
            Check(VictorReview(good,"command_execution").Outcome=="failed", "Codex tool event cannot become review result");

            // Scoped code is its own protocol; it must not inherit Markdown handling or owner/chat mode.
            const string codePath = "frontend/tests/scoped-code-test.mjs";
            const string secondPath = "backend/ScopedCodeTest.cs";
            const string beforeText = "export const answer = 41;\n";
            var beforeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(beforeText))).ToLowerInvariant();
            var baseline = new[] { new EngineeringCodeBaseline(codePath,beforeHash,beforeText), new EngineeringCodeBaseline(secondPath,null,null) };
            string codeContext = JsonSerializer.Serialize(baseline,new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var foxCode = fox with { EngineeringCodeContext = codeContext };
            var vicCode = vic with { EngineeringCodeContext = codeContext };
            foreach (var (adapter, req) in new (IAgentExecutionAdapter,AgentExecutionRequest)[] { (foxy,foxCode), (victor,vicCode) })
            {
                var prompt = Prompt(adapter,req);
                Check(Timeout(adapter,req)==240 && prompt.Contains("ENGINEERING_SCOPED_CODE_PROPOSAL_V1") && prompt.Contains(codePath) &&
                    prompt.Contains(secondPath) && prompt.Contains(beforeHash) && prompt.Contains("export const answer = 41;") &&
                    prompt.Contains("private-title") && !prompt.Contains("PRIVATE-HISTORY") && !prompt.Contains("private-instructions") &&
                    !prompt.Contains("docs/github-publishing-policy.md"), "scoped source prompt and independent deadline: " + req.Agent.Id);
                foreach (var invalid in new[] { req with { IsOwnerChat=true },req with { IsConsultation=true },req with { IsProductPlanning=true },
                    req with { EngineeringDocumentContext="mixed" },req with { EngineeringReviewContext="mixed" },req with { IsEngineeringRevision=true },
                    req with { EngineeringPrReview=Identity("other") },req with { Task=req.Task with { WorkspaceState="blocked" } },
                    req with { Context=req.Context with { ContextId="foreign" } },req with { EngineeringCodeContext=codeContext.Replace(beforeHash,new string('0',64)) },
                    req with { EngineeringCodeContext=codeContext.Replace("\"path\":", "\"path\":\"arbitrary\",\"path\":") } })
                    Check(Timeout(adapter,invalid)!=240 || invalid.IsEngineeringRevision && invalid.EngineeringDocumentContext is not null,
                        "invalid scoped request never gets code deadline: " + req.Agent.Id);
                Check((await adapter.ExecuteAsync(req with { IsOwnerChat=true },default)).Outcome=="failed" &&
                    (await adapter.ExecuteAsync(req with { EngineeringDocumentContext="mixed" },default)).Outcome=="failed" &&
                    (await adapter.ExecuteAsync(req with { EngineeringCodeContext=codeContext.Replace(beforeHash,new string('0',64)) },default)).Outcome=="failed", "invalid code requests rejected before native process: " + req.Agent.Id);
            }
            var parseClaudeCode = typeof(ClaudeCodeRuntimeAdapter).GetMethod("ParseScopedCodeResult", BindingFlags.Static|BindingFlags.NonPublic)!;
            AgentExecutionResult FoxyCode(string answer,string employee="foxy",string? ctx=null) =>
                (AgentExecutionResult)parseClaudeCode.Invoke(null,[Claude(answer),"",0,session,employee,ctx??codeContext])!;
            var parseCodexCode = typeof(CodexCliRuntimeAdapter).GetMethod("ParseScopedCode", BindingFlags.Static|BindingFlags.NonPublic)!;
            AgentExecutionResult VictorCode(string answer,string itemType="agent_message",string? ctx=null) =>
                (AgentExecutionResult)parseCodexCode.Invoke(null,[Codex(answer,itemType),"",0,session,ctx??codeContext])!;
            string Code(string path,string content) => JsonSerializer.Serialize(new { changes = new[] { new { path,content } } });
            var code = JsonSerializer.Serialize(new { changes=new[] { new { path=codePath, content="export const answer = 42;\n" },
                new { path=secondPath,content="internal static class ScopedCodeTest {}\n" } } });
            Check(FoxyCode(code) is { Outcome:"succeeded", Output:var fc, Usage.TotalTokens:11 } && fc==code &&
                VictorCode(code) is { Outcome:"succeeded", Output:var vc, Usage.TotalTokens:12 } && vc==code,
                "both scoped-author transports preserve complete multi-file output and provider usage/session");
            var longEscapedCode=Code(codePath,"// "+new string('\u0436',8000)+"\n");
            Check(longEscapedCode.Length>14_000 && FoxyCode(longEscapedCode).Output==longEscapedCode && VictorCode(longEscapedCode).Output==longEscapedCode,
                "scoped source payload may exceed old Markdown JSON transport limit without clipping");
            foreach(var invalid in new[] { "not JSON", code+"\nextra", Code("frontend/tests/not-authorized.mjs","hello"),
                Code(codePath,beforeText), Code(codePath,""), Code(codePath,new string('x',12001)),
                Code(codePath,"// "+session.Replace("-","")), "{\"changes\":[{\"path\":\""+codePath+"\",\"content\":\"old\",\"content\":\"new\"}]}",
                "{\"changes\":[{\"path\":\""+codePath+"\",\"content\":\"// "+string.Concat(session.Select(c=>"\\u"+((int)c).ToString("x4")))+"\"}]}" })
                Check(FoxyCode(invalid).Outcome=="failed" && VictorCode(invalid).Outcome=="failed", "scoped proposal rejects invalid payload, no-op, excess limits or private handle");
            Check(FoxyCode(code,"steve").Outcome=="failed" && VictorCode(code,"command_execution").Outcome=="failed" &&
                FoxyCode(code,ctx:codeContext.Replace(beforeHash,new string('0',64))).Outcome=="failed" &&
                VictorCode(code,ctx:codeContext.Replace(beforeHash,new string('0',64))).Outcome=="failed", "wrong employee, tool event or corrupted preimage rejected");
            Check((await victor.ExecuteAsync(foxCode,default)).Outcome=="failed" &&
                (await foxy.ExecuteAsync(vicCode,default)).Outcome=="failed", "scoped code cannot switch author/provider or impersonate a colleague");
            var wrongNativeSession=Guid.NewGuid().ToString("D");
            var wrongFoxy=(AgentExecutionResult)parseClaudeCode.Invoke(null,[Claude(code),"",0,wrongNativeSession,"foxy",codeContext])!;
            var wrongVictor=(AgentExecutionResult)parseCodexCode.Invoke(null,[Codex(code),"",0,wrongNativeSession,codeContext])!;
            Check(wrongFoxy.Outcome=="failed" && wrongFoxy.SessionRef is null && wrongFoxy.Usage is null &&
                wrongVictor.Outcome=="failed" && wrongVictor.SessionRef is null && wrongVictor.Usage is null,
                "scoped code rejects wrong native session and never attributes unrelated tokens");
            var duplicateResponse=L(new { type="thread.started",thread_id=session })+L(new { type="turn.started" })+
                L(new { type="item.completed",item=new { type="agent_message",text=code } })+
                L(new { type="item.completed",item=new { type="agent_message",text=code } })+L(new { type="turn.completed" });
            Check(((AgentExecutionResult)parseCodexCode.Invoke(null,[duplicateResponse,"",0,session,codeContext])!).Outcome=="failed" &&
                ((AgentExecutionResult)parseClaudeCode.Invoke(null,[Claude(code).Replace("\"num_turns\":1","\"num_turns\":2"),"",0,session,"foxy",codeContext])!).Outcome=="failed",
                "scoped code rejects multiple model answers or turns");
        }
        finally
        {
            var resolved = Path.GetFullPath(root);
            if (Path.GetDirectoryName(resolved) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) && Path.GetFileName(resolved).StartsWith("vo-peer-contract-",StringComparison.Ordinal))
                Directory.Delete(resolved,true);
        }
    }
}
