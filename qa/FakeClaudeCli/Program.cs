// Local CLI fixture only. No tools, shell, sockets, credentials or provider access.
using System.Text.Json;
Console.InputEncoding = System.Text.Encoding.UTF8;
Console.OutputEncoding = System.Text.Encoding.UTF8;

var prompt = await Console.In.ReadToEndAsync();
if (prompt.StartsWith("ENGINEERING_SCOPED_CODE_PROPOSAL_V1\n", StringComparison.Ordinal))
{
    // Dedicated scoped-code fixture: verify exact selected data and isolated CLI flags, never execute source.
    bool codex = args.FirstOrDefault() == "exec";
    string? Arg(string flag) { var i = Array.IndexOf(args, flag); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
    var codeSession = Arg("--resume") ?? Arg("--session-id") ?? Arg("resume") ?? Guid.NewGuid().ToString("D");
    var author = codex ? "victor" : "foxy";
    var safe = Guid.TryParse(codeSession, out _) && Path.GetFileName(Environment.CurrentDirectory) == author + "-cwd" &&
        (codex ? Path.GetFileName(Environment.GetEnvironmentVariable("CODEX_HOME")) == "victor-home" &&
            args.Contains("--json") && args.Contains("read-only") && args.Contains("approval_policy=\"never\"") &&
            args.Contains("features.shell_tool=false") && args.Contains("mcp_servers={}") && args.Contains("web_search=\"disabled\"")
          : Path.GetFileName(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")) == "foxy-config" &&
            args.Contains("--print") && Arg("--tools") == "" && Arg("--setting-sources") == "" &&
            args.Contains("--strict-mcp-config") && Arg("--max-turns") == "1" && Arg("--permission-mode") == "dontAsk" &&
            (Arg("--system-prompt") ?? "").Contains("No tool calls"));
    bool verified = false;
    string codeFixture = "unknown";
    try
    {
        using var json = JsonDocument.Parse(prompt.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1]);
        var files = json.RootElement.GetProperty("files").EnumerateArray().ToArray();
        var title = json.RootElement.GetProperty("task").GetProperty("title").GetString()!;
        codeFixture = title.Contains("[wrong-path]", StringComparison.Ordinal) ? "wrong-path" : title.Contains("[tamper]", StringComparison.Ordinal) ? "tamper" : "success";
        var original = "export const original = 1;\n";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original))).ToLowerInvariant();
        verified = files.Length == 2 && files[0].GetProperty("path").GetString() == "frontend/example.js" &&
            files[0].GetProperty("content").GetString() == original && files[0].GetProperty("beforeSha256").GetString() == hash &&
            files[1].GetProperty("path").GetString() == "frontend/tests/new.mjs" && files[1].GetProperty("content").ValueKind == JsonValueKind.Null &&
            files[1].GetProperty("beforeSha256").ValueKind == JsonValueKind.Null && !prompt.Contains("PRIVATE-SCOPE-FIXTURE");
    }
    catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
    await File.AppendAllTextAsync(Path.Combine(AppContext.BaseDirectory, "code-fixture.ndjson"), JsonSerializer.Serialize(new { author, safe, verified, fixture = codeFixture, session = codeSession }) + Environment.NewLine);
    if (!safe || !verified) { Console.Error.WriteLine("Scoped fixture rejected identity or source evidence"); return 4; }
    var output = JsonSerializer.Serialize(new { changes = new[] {
        new { path = codeFixture == "wrong-path" ? "frontend/not-allowed.js" : "frontend/example.js", content = "export const original = 2;\n" },
        new { path = "frontend/tests/new.mjs", content = "export const fixture = true;\n" }
    } });
    if (codex)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { type = "thread.started", thread_id = codeSession }));
        Console.WriteLine(JsonSerializer.Serialize(new { type = "turn.started" }));
        Console.WriteLine(JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = output } }));
        Console.WriteLine(JsonSerializer.Serialize(new { type = "turn.completed", usage = new { input_tokens = 12, output_tokens = 7, cached_input_tokens = 2 } }));
    }
    // Real Foxy returned the entire JSON object inside one Markdown block.
    else Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = "```json\n" + output + "\n```", session_id = codeSession, num_turns = 1,
        usage = new { input_tokens = 12, output_tokens = 7, cache_creation_input_tokens = 0, cache_read_input_tokens = 0 } }));
    return 0;
}
if (args.FirstOrDefault() == "exec")
{
    // Mock Codex JSONL protocol, shares only this disposable executable.
    var resumeAt = Array.IndexOf(args, "resume");
    var thread = resumeAt >= 0 ? args[resumeAt + 1] : Guid.NewGuid().ToString("D");
    var safe = args.Contains("--json") && args.Contains("read-only") && args.Contains("approval_policy=\"never\"") &&
        args.Contains("features.shell_tool=false") && args.Contains("mcp_servers={}") &&
        args.Contains("gpt-6.2-sol") && !args.Contains("--last") && !args.Contains("--yolo") &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_HOME")) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
    // Distinguish current assignment from the employee's persisted private context.
    // Synthetic team markers are never taken from history or emitted in checkpoints.
    var assignment = prompt.Split("Контекст Анны (DEMO исключено):", 2, StringSplitOptions.None)[0];
    var team = new[] { "[qa-team-success]", "[qa-team-quota]", "[qa-team-crash]" }.FirstOrDefault(assignment.Contains);
    var kitty = Path.GetFileName(Environment.GetEnvironmentVariable("CODEX_HOME")) == "kitty-home";
    var victor = Path.GetFileName(Environment.GetEnvironmentVariable("CODEX_HOME")) == "victor-home";
    var poStage = prompt.Contains("PRODUCT_WORKFLOW_PO_STAGE");
    var poRevisionStage = prompt.Contains("PRODUCT_WORKFLOW_REVISION_ROUND");
    var poRevisionFixture = new[] { "[qa-revision-approve]", "[qa-revision-repeat]", "[qa-revision-invalid-pm]", "[qa-revision-crash]", "[qa-revision-budget]", "[qa-revision-quota]", "[qa-revision-recover-later]" }.FirstOrDefault(assignment.Contains);
    var revisionFinal = assignment.Contains("QA-STEVE-REVISION-FINAL");
    var poRevisionPlan = assignment.Contains("QA-STEVE-REVISION-");
    var poFixture = new[] { "[qa-product-approve]", "[qa-product-revise]", "[qa-product-invalid-po]", "[qa-product-invalid-pm]", "[qa-product-crash]" }.FirstOrDefault(prompt.Contains);
    var kittyOwn = prompt.Contains("QA-KITTY-OWN-PRIVATE-829");
    var kittyOther = prompt.Contains("QA-SAM-OWN-PRIVATE-829") || prompt.Contains("ANNA-QA-PRIVATE") || prompt.Contains("STEVE-QA-PRIVATE");
    var victorOwn = prompt.Contains("VICTOR-QA-PRIVATE-829");
    var victorOther = prompt.Contains("QA-KITTY-OWN-PRIVATE-829") || prompt.Contains("ANNA-QA-PRIVATE") ||
        prompt.Contains("STEVE-QA-PRIVATE") || prompt.Contains("QA-SAM-OWN-PRIVATE-829") || prompt.Contains("VICTOR-DEMO-EXCLUDED");
    var victorEngineeringDocument = prompt.StartsWith("Ты Виктор, разработчик Virtual Office.\nVICTOR_ENGINEERING_DOCUMENT_PROPOSAL_V1", StringComparison.Ordinal);
    var documentFixture = new[] { "[qa-doc-malformed]", "[qa-doc-wrong-path]", "[qa-doc-oversize]", "[qa-doc-tool]", "[qa-doc-duplicate]", "[qa-doc-slow]", "[qa-doc-prose]", "[qa-doc-failed]", "[qa-doc-duplicate-field]" }
        .FirstOrDefault(assignment.Contains);
    var victorPrompt = prompt.Contains("Ты Виктор, разработчик") &&
        (victorEngineeringDocument ? prompt.Contains("docs/github-publishing-policy.md") && prompt.Contains("Выбранный контекст инженерного предложения:") &&
             prompt.Contains("branch protection") && prompt.Contains("не подтверждают права записи") && !prompt.Contains("OFFICE_CONSULTATION")
             : prompt.Contains("Контекст Виктора")) && prompt.Contains("без действий в репозитории");
    var codexOutcome = team == "[qa-team-quota]" || prompt.Contains("ANNA-QA-QUOTA") ? "quota" : "success";
    await File.AppendAllTextAsync(Path.Combine(AppContext.BaseDirectory, "codex-fixture.ndjson"),
        JsonSerializer.Serialize(new { thread, resume = resumeAt >= 0, safe, own = prompt.Contains("ANNA-QA-PRIVATE"),
            other = prompt.Contains("STEVE-QA-PRIVATE"), consultation = prompt.Contains("адресная консультация"),
            team, teamPlan = assignment.Contains("STEVE-TEAM-QA-PLAN"), userBrief = assignment.Contains("TEAM-QA-USER-BRIEF"),
            kitty, poStage, productFixture = poFixture, kittyOwn, kittyOther, victor, victorOwn, victorOther, victorPrompt, victorEngineeringDocument, documentFixture,
            revisionStage = poRevisionStage, revisionFixture = poRevisionFixture, revisionFinal, revisionPlan = poRevisionPlan,
            cwd = Environment.CurrentDirectory, pid = Environment.ProcessId }) + Environment.NewLine);
    if (!safe || prompt.Contains("STEVE-QA-PRIVATE")) { Console.Error.WriteLine("Fixture rejected invocation"); return 4; }
    if ((poStage && (!kitty || poFixture is null)) || (kitty && (!kittyOwn || kittyOther)))
    { Console.Error.WriteLine("Fixture rejected product identity or private context"); return 4; }
    if (victorEngineeringDocument && !victor || victor && ((victorEngineeringDocument ? victorOwn : !victorOwn) || victorOther || !victorPrompt || poStage || !string.Equals(Path.GetFileName(Environment.CurrentDirectory), "victor-cwd", StringComparison.Ordinal)))
    { Console.Error.WriteLine("Fixture rejected Victor identity or private context"); return 4; }
    if (codexOutcome == "quota") { Console.Error.WriteLine("rate limit 429"); return 1; }
    if (victorEngineeringDocument && documentFixture == "[qa-doc-failed]") { Console.Error.WriteLine("Synthetic CLI failure"); return 4; }
    if (team == "[qa-team-crash]") await Task.Delay(TimeSpan.FromSeconds(8));
    if (victorEngineeringDocument && documentFixture == "[qa-doc-slow]") await Task.Delay(TimeSpan.FromSeconds(8));
    void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
    Emit(new { type = "thread.started", thread_id = thread });
    Emit(new { type = "turn.started" });
    var responseText = poStage && poRevisionStage ?
        ((poRevisionFixture is "[qa-revision-repeat]" or "[qa-revision-recover-later]") && !revisionFinal
            ? "{\"decision\":\"revise\",\"reason\":\"QA-REVISION-SECOND-REJECT: Clarify acceptance tests.\"}"
            : "{\"decision\":\"approve\",\"reason\":\"Synthetic product acceptance; revised plan reviewed.\"}") : poStage ? poFixture switch
    {
        "[qa-product-revise]" => "{\"decision\":\"revise\",\"reason\":\"Synthetic request to clarify scope.\"}",
        "[qa-product-invalid-po]" => "{\"decision\":\"approve\",\"reason\":\"Synthetic\",\"override\":true}",
        _ => "{\"decision\":\"approve\",\"reason\":\"Synthetic product acceptance; no actual AI.\"}"
    } : kitty ? "KITTY-QA-ANSWER: synthetic product discussion; no actual AI." :
        victor ? "VICTOR-QA-ANSWER: synthetic developer discussion; no files edited and no actual AI." :
        team is not null ? "ANNA-TEAM-QA-REVIEW: synthetic design critique; no AI contacted." :
            "ANNA-QA-ANSWER: synthetic architecture consultation; no AI contacted.";
    if (victorEngineeringDocument)
    {
        var contents = "# GitHub publishing policy\n\nSynthetic QA proposal only. GitHub branch rules and write permission are not verified.\n\n" +
            new string('A', 5000) + "\n\nEXACT-DOC-TAIL\n";
        var valid = JsonSerializer.Serialize(new { path = "docs/github-publishing-policy.md", content = contents });
        responseText = documentFixture switch
        {
            "[qa-doc-malformed]" => valid[..^10],
            "[qa-doc-wrong-path]" => JsonSerializer.Serialize(new { path = "../outside.md", content = contents }),
            "[qa-doc-oversize]" => new string('X', 14001),
            "[qa-doc-prose]" => "Here is the document:\n" + valid,
            "[qa-doc-duplicate-field]" => valid[..^1] + ",\"path\":\"docs/github-publishing-policy.md\"}",
            _ => valid
        };
        if (documentFixture == "[qa-doc-tool]") Emit(new { type = "item.completed", item = new { id = "tool", type = "command_execution" } });
        if (documentFixture == "[qa-doc-duplicate]") Emit(new { type = "item.completed", item = new { id = "duplicate", type = "agent_message", text = "{}" } });
    }
    Emit(new { type = "item.completed", item = new { id = "m1", type = "agent_message",
        text = responseText } });
    // The native CLI returns cumulative session counters, including on resume.
    var turns = File.ReadLines(Path.Combine(AppContext.BaseDirectory,"codex-fixture.ndjson"))
        .Count(line => line.Contains(thread,StringComparison.Ordinal));
    Emit(new { type = "turn.completed", usage = new { input_tokens = 11*turns, cached_input_tokens = 4*turns,
        output_tokens = 5*turns, reasoning_output_tokens = 2*turns } });
    return 0;
}
string? Value(string key)
{
    var at = Array.IndexOf(args, key);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
bool Has(string key) => args.Contains(key);
var initial = Value("--session-id");
var resume = Value("--resume");
var session = initial ?? resume ?? "missing";
var taskMarkers = new[] { "[qa-consultation]", "[qa-claude-success]", "[qa-claude-second]", "[qa-claude-quota]", "[qa-claude-budget]", "[qa-claude-budget-zero]", "[qa-claude-error]", "[qa-claude-echo-session]", "[qa-claude-slow]" };
// Fixture markers are in task titles; success outputs and seeded context are marker-free.
var teamAssignment = prompt.Split("Контекст только Стива (история из демонстрации исключена):", 2, StringSplitOptions.None)[0];
var teamMarker = new[] { "[qa-team-success]", "[qa-team-quota]", "[qa-team-crash]" }.FirstOrDefault(teamAssignment.Contains);
var sam = Path.GetFileName(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")) == "sam-config";
var foxy = Path.GetFileName(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")) == "foxy-config";
var foxyOwn = prompt.Contains("FOXY-QA-OWN-829");
var foxyOther = prompt.Contains("SAM-QA-PRIVATE-FOXY-TEST") || prompt.Contains("STEVE-QA-PRIVATE-FOXY-TEST") || prompt.Contains("FOXY-DEMO-EXCLUDED");
var foxyPrompt = prompt.Contains("Контекст только Фокси") && (Value("--system-prompt") ?? "").Contains("Ты Фокси, разработчик");
var engineeringReview = !sam && !foxy && prompt.Contains("ENGINEERING_DOCUMENT_REVIEW_V1");
var reviewFixture = engineeringReview ? new[] { "[qa-review-changes]", "[qa-review-malformed]", "[qa-review-oversize]",
    "[qa-review-slow]", "[qa-review-quota]", "[qa-review-bad-fields]" }.FirstOrDefault(teamAssignment.Contains) ?? "[qa-review-approve]" : null;
var reviewShaValid = false;
var reviewDocLength = 0;
var reviewExactTail = false;
if (engineeringReview)
{
    try
    {
        var lines = prompt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var markerIndex = Array.IndexOf(lines, "ENGINEERING_DOCUMENT_REVIEW_V1");
        using var data = JsonDocument.Parse(lines[markerIndex + 1]);
        var doc = data.RootElement.GetProperty("content").GetString()!;
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(doc))).ToLowerInvariant();
        reviewShaValid = markerIndex >= 0 && reviewDocLength == 0 && data.RootElement.GetProperty("path").GetString() == "docs/github-publishing-policy.md" &&
            data.RootElement.GetProperty("sha256").GetString() == sha;
        reviewDocLength = doc.Length;
        reviewExactTail = doc.EndsWith("\n\nEXACT-DOC-TAIL\n", StringComparison.Ordinal);
    }
    catch (Exception error) when (error is JsonException or IndexOutOfRangeException or InvalidOperationException or KeyNotFoundException or ArgumentNullException) { }
}
var pmStage = prompt.Contains("PRODUCT_WORKFLOW_PM_STAGE");
var revisionStage = prompt.Contains("PRODUCT_WORKFLOW_REVISION_STAGE");
var revisionReviewStage = prompt.Contains("PRODUCT_WORKFLOW_REVISION_ROUND");
var structuredFixture = new[] { "[qa-pm-long]", "[qa-pm-malformed]", "[qa-pm-prose]", "[qa-pm-duplicate]", "[qa-pm-invalid-task]", "[qa-pm-oversize]", "[qa-pm-legacy]" }.FirstOrDefault(teamAssignment.Contains);
var revisionFixture = new[] { "[qa-revision-approve]", "[qa-revision-repeat]", "[qa-revision-invalid-pm]", "[qa-revision-crash]", "[qa-revision-budget]", "[qa-revision-quota]", "[qa-revision-recover-later]" }.FirstOrDefault(teamAssignment.Contains);
var revisionFeedback = teamAssignment.Contains("Synthetic request to clarify scope.");
var revisionNextFeedback = teamAssignment.Contains("QA-REVISION-SECOND-REJECT: Clarify acceptance tests.");
var revisionPlan = teamAssignment.Contains("QA-STEVE-REVISION-");
bool RoundMarker(int round) => teamAssignment.Contains($"PRODUCT_WORKFLOW_REVISION_ROUND {round}\n") ||
    teamAssignment.Contains($"PRODUCT_WORKFLOW_REVISION_ROUND {round}\r\n");
var productFixture = new[] { "[qa-product-approve]", "[qa-product-revise]", "[qa-product-invalid-po]", "[qa-product-invalid-pm]", "[qa-product-crash]" }.FirstOrDefault(prompt.Contains);
var samOwn = prompt.Contains("QA-SAM-OWN-PRIVATE-829");
var samOther = prompt.Contains("QA-KITTY-OWN-PRIVATE-829") || prompt.Contains("STEVE-QA-PRIVATE") || prompt.Contains("ANNA-QA-PRIVATE");
var fixture = foxy ? "[qa-foxy-chat]" : engineeringReview ? reviewFixture! : sam ? (pmStage ? productFixture ?? "unknown" : "[qa-sam-chat]") : teamMarker ?? taskMarkers.FirstOrDefault(prompt.Contains) ?? "unknown";
var budgetArgument = Value("--max-budget-usd");
var budgetSafe = decimal.TryParse(budgetArgument, System.Globalization.NumberStyles.AllowDecimalPoint,
    System.Globalization.CultureInfo.InvariantCulture, out var budgetAmount) && budgetAmount is >= 0.01m and <= 10.00m &&
    budgetArgument == budgetAmount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
var safeFlags = Has("--print") && Value("--output-format") == "json" && Value("--model") == "claude-sonnet-4-6" &&
    Value("--tools") == "" && Value("--setting-sources") == "" && Has("--strict-mcp-config") &&
    Value("--disallowedTools") == "mcp__*" &&
    (Value("--mcp-config") ?? "").Contains("mcpServers") && Has("--disable-slash-commands") && Has("--no-chrome") &&
    Value("--permission-mode") == "dontAsk" && Value("--max-turns") == "1" &&
    budgetSafe && (Value("--settings") ?? "").Contains("disableAllHooks") &&
    !Has("--dangerously-skip-permissions") && !Has("--allow-dangerously-skip-permissions") &&
    !string.IsNullOrEmpty(Value("--system-prompt")) && (initial is null) != (resume is null) && Guid.TryParse(session, out _);
var observation = new
{
    fixture, session, first = initial is not null, resume = resume is not null, safeFlags, budgetArgument,
    ownsMarker = prompt.Contains("STEVE-QA-PRIVATE-CONTEXT-91725"),
    otherMarker = prompt.Contains("KITTY-QA-PRIVATE-CONTEXT-91725"),
    priorRealCheckpoint = prompt.Contains("QA fixture output: simulated Claude Code reply."),
    annaAnswer = prompt.Contains("ANNA-QA-ANSWER"),
    team = teamMarker,
    teamReview = teamAssignment.Contains("ANNA-TEAM-QA-REVIEW"),
    userBrief = teamAssignment.Contains("TEAM-QA-USER-BRIEF"),
    teamOther = prompt.Contains("ANNA-QA-PRIVATE"),
    sam, pmStage, productFixture, samOwn, samOther, foxy, foxyOwn, foxyOther, foxyPrompt,
    revisionStage, revisionReviewStage, revisionFixture, revisionFeedback, revisionNextFeedback, revisionPlan, structuredFixture,
    engineeringReview, reviewFixture, reviewShaValid, reviewDocLength, reviewExactTail,
    poApproved = teamAssignment.Contains("Synthetic product acceptance"),
    promptLength = prompt.Length,
    // No prompt text, credentials or external process info are retained.
    argsCount = args.Length,
    pid = Environment.ProcessId,
    cwd = Environment.CurrentDirectory
};
await File.AppendAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixture-log.ndjson"), JsonSerializer.Serialize(observation) + Environment.NewLine);
if (!safeFlags || fixture == "unknown" || observation.otherMarker || (teamMarker is not null && observation.teamOther) ||
    (engineeringReview && (!reviewShaValid || reviewDocLength == 0 || reviewDocLength > 10000 ||
        !(Value("--system-prompt") ?? "").Contains("инженерное ревью"))))
{
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = "Fixture rejected unexpected CLI request", session_id = session, num_turns = 1 }));
    return 4;
}
if ((pmStage && (!sam || productFixture is null || !observation.poApproved)) || (sam && (!samOwn || samOther)))
{
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = "Fixture rejected product identity or private context", session_id = session, num_turns = 1 }));
    return 4;
}
if (foxy && (!foxyOwn || foxyOther || !foxyPrompt || pmStage ||
    Path.GetFileName(Environment.CurrentDirectory) != "foxy-cwd"))
{
    Console.Error.WriteLine("Fixture rejected Foxy context or identity");
    return 4;
}
if (sam && pmStage && productFixture == "[qa-product-crash]") await Task.Delay(TimeSpan.FromSeconds(8));
if (sam && pmStage && revisionReviewStage && revisionFixture == "[qa-revision-crash]") await Task.Delay(TimeSpan.FromSeconds(8));
if (revisionStage && !sam) await Task.Delay(TimeSpan.FromMilliseconds(600));
if (fixture == "[qa-claude-slow]")
    await Task.Delay(TimeSpan.FromSeconds(8)); // bounded lifetime if the disposable API is killed abruptly
if (fixture == "[qa-review-slow]") await Task.Delay(TimeSpan.FromSeconds(8));
if (teamMarker == "[qa-team-success]" && !observation.teamReview)
    await Task.Delay(TimeSpan.FromMilliseconds(1800)); // expose running state for duplicate/guard assertions
if (fixture is "[qa-claude-quota]" or "[qa-review-quota]" ||
    (revisionStage && !sam && revisionFixture == "[qa-revision-quota]" && RoundMarker(1)))
{
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = "You've reached your usage limit. Try again later.", session_id = session, num_turns = 1,
        usage = new { input_tokens = 5, output_tokens = 2 } }));
    return 1;
}
if ((fixture is "[qa-claude-budget]" or "[qa-claude-budget-zero]") ||
    (revisionStage && !sam && ((revisionFixture == "[qa-revision-budget]" && RoundMarker(1)) ||
        (revisionFixture == "[qa-revision-recover-later]" && RoundMarker(2)))))
{
    var zero = fixture == "[qa-claude-budget-zero]";
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_max_budget_usd", is_error = true,
        result = "Fixture local budget reached; no accepted result.", session_id = session, num_turns = 1,
        usage = new { input_tokens = zero ? 0 : 2, output_tokens = zero ? 0 : 1677,
            cache_creation_input_tokens = zero ? 0 : 20405, cache_read_input_tokens = 0 } }));
    return 1;
}
if (fixture == "[qa-claude-error]")
{
    Console.Error.WriteLine("QA fake unexpected failure");
    return 7;
}
var result = fixture == "[qa-claude-echo-session]" ? $"Fake output with session identifier {session}" : "QA fixture output: simulated Claude Code reply. No actual model was contacted.";
if (fixture == "[qa-consultation]")
    result = "QA: нужна архитектурная консультация.\nOFFICE_CONSULTATION: {\"to\":\"anna\",\"question\":\"Как проверить ограничение доступа в изолированном QA?\"}";
if (teamMarker is not null)
    result = observation.teamReview ? "STEVE-TEAM-QA-FINAL: synthetic revised technical plan; no AI contacted." :
        "STEVE-TEAM-QA-PLAN: synthetic technical plan; no AI contacted.";
if (revisionStage && !sam)
    result = revisionNextFeedback ? "QA-STEVE-REVISION-FINAL: refined acceptance tests, from latest PO feedback." :
        "QA-STEVE-REVISION-SCOPE: refined scope, from latest PO feedback.";
if (sam) result = pmStage ? productFixture == "[qa-product-invalid-pm]" || (revisionReviewStage && revisionFixture == "[qa-revision-invalid-pm]")
    ? "{\"tasks\":[{\"title\":\"Valid first\",\"description\":\"Fixture\",\"assigneeId\":\"victor\",\"priority\":\"medium\"},{\"title\":\"Invalid second\",\"description\":\"Fixture\",\"assigneeId\":\"sam\",\"priority\":\"high\"}]}"
    : "{\"tasks\":[{\"title\":\"Synthetic backlog task A\",\"description\":\"Verify synthetic requirement A.\",\"assigneeId\":\"victor\",\"priority\":\"high\"},{\"title\":\"Synthetic backlog task B\",\"description\":\"Verify synthetic requirement B.\",\"assigneeId\":\"luis\",\"priority\":\"medium\"}]}"
    : "SAM-QA-ANSWER: synthetic planning discussion; no actual AI.";
if (sam && pmStage && structuredFixture is not null)
{
    string[] assignees = ["victor", "steve", "anna", "foxy", "squirry", "luis"];
    var tasks = assignees.Select((assignee, i) => new {
        title = $"Structured task {(structuredFixture == "[qa-pm-duplicate]" && i == 5 ? 1 : i + 1)}",
        description = $"Acceptance criteria {i + 1}: " + new string((char)('A' + i), 800) + $" EXACT-TAIL-{i + 1}",
        assigneeId = structuredFixture == "[qa-pm-invalid-task]" && i == 5 ? "sam" : assignee,
        priority = i % 2 == 0 ? "high" : "medium"
    }).ToArray();
    var complete = "```json\n" + JsonSerializer.Serialize(new { tasks }) + "\n```";
    result = structuredFixture switch {
        "[qa-pm-malformed]" => complete[..^20],
        "[qa-pm-prose]" => "Prose outside the structured answer.\n" + complete,
        "[qa-pm-oversize]" => new string('X', 12001),
        _ => complete
    };
    if (structuredFixture == "[qa-pm-legacy]")
    {
        // Reproduce a native session transcript and the old public 4k checkpoint, only in
        // this isolated fake provider's dedicated cwd/config pair (never a real session).
        var config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!;
        var cwd = Environment.CurrentDirectory;
        var project = System.Text.RegularExpressions.Regex.Replace(Path.GetFullPath(cwd), "[^A-Za-z0-9]", "-");
        var directory = Path.Combine(config, "projects", project);
        Directory.CreateDirectory(directory);
        const string clipMarker = "\u2026 [\u0441\u043e\u043a\u0440\u0430\u0449\u0435\u043d\u043e]";
        result = complete[..(4000 - clipMarker.Length)] + clipMarker;
        var record = new {
            type = "assistant", isSidechain = false, entrypoint = "sdk-cli", userType = "external",
            uuid = Guid.NewGuid().ToString("D"), requestId = "req_QA123", timestamp = DateTime.UtcNow.ToString("O"),
            sessionId = session, cwd,
            message = new { type = "message", role = "assistant", id = "msg_QA123", model = "claude-sonnet-4-6",
                stop_reason = "end_turn", content = new[] { new { type = "text", text = complete } } }
        };
        await File.WriteAllTextAsync(Path.Combine(directory, session + ".jsonl"), JsonSerializer.Serialize(record) + "\n");
    }
}
if (foxy) result = "FOXY-QA-ANSWER: synthetic peer developer discussion; no source edits or actual model.";
if (engineeringReview)
    result = reviewFixture switch {
        "[qa-review-changes]" => JsonSerializer.Serialize(new { decision = "changes_requested", summary = "Synthetic Steve review: changes required.", findings = new[] { "Describe actual GitHub settings as unverified.", "Clarify direct push restrictions." } }),
        "[qa-review-malformed]" => "{\"decision\":\"approve\",\"summary\":\"Incomplete",
        "[qa-review-oversize]" => new string('X', 3501),
        "[qa-review-bad-fields]" => "{\"decision\":\"approve\",\"summary\":\"Synthetic review\",\"findings\":[],\"action\":\"push\"}",
        _ => JsonSerializer.Serialize(new { decision = "approve", summary = "Synthetic Steve review: approved local document; GitHub settings and publication not verified.", findings = Array.Empty<string>() })
    };
Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result, session_id = session, num_turns = 1,
    usage = new { input_tokens = 5, cache_read_input_tokens = 7, cache_creation_input_tokens = 3, output_tokens = 2 } }));
return 0;
