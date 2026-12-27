// Local CLI fixture only. No tools, shell, sockets, credentials or provider access.
using System.Text.Json;
Console.InputEncoding = System.Text.Encoding.UTF8;
Console.OutputEncoding = System.Text.Encoding.UTF8;

var prompt = await Console.In.ReadToEndAsync();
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
    var codexOutcome = prompt.Contains("ANNA-QA-QUOTA") ? "quota" : "success";
    await File.AppendAllTextAsync(Path.Combine(AppContext.BaseDirectory, "codex-fixture.ndjson"),
        JsonSerializer.Serialize(new { thread, resume = resumeAt >= 0, safe, own = prompt.Contains("ANNA-QA-PRIVATE"),
            other = prompt.Contains("STEVE-QA-PRIVATE"), consultation = prompt.Contains("адресная консультация") }) + Environment.NewLine);
    if (!safe || prompt.Contains("STEVE-QA-PRIVATE")) { Console.Error.WriteLine("Fixture rejected invocation"); return 4; }
    if (codexOutcome == "quota") { Console.Error.WriteLine("rate limit 429"); return 1; }
    void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
    Emit(new { type = "thread.started", thread_id = thread });
    Emit(new { type = "turn.started" });
    Emit(new { type = "item.completed", item = new { id = "m1", type = "agent_message", text = "ANNA-QA-ANSWER: synthetic architecture consultation; no AI contacted." } });
    Emit(new { type = "turn.completed", usage = new { input_tokens = 1, output_tokens = 1 } });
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
var taskMarkers = new[] { "[qa-consultation]", "[qa-claude-success]", "[qa-claude-second]", "[qa-claude-quota]", "[qa-claude-error]", "[qa-claude-echo-session]", "[qa-claude-slow]" };
// Fixture markers are in task titles; success outputs and seeded context are marker-free.
var fixture = taskMarkers.FirstOrDefault(prompt.Contains) ?? "unknown";
var safeFlags = Has("--print") && Value("--output-format") == "json" && Value("--model") == "claude-sonnet-4-6" &&
    Value("--tools") == "" && Value("--setting-sources") == "" && Has("--strict-mcp-config") &&
    Value("--disallowedTools") == "mcp__*" &&
    (Value("--mcp-config") ?? "").Contains("mcpServers") && Has("--disable-slash-commands") && Has("--no-chrome") &&
    Value("--permission-mode") == "dontAsk" && Value("--max-turns") == "1" &&
    Value("--max-budget-usd") == "0.10" && (Value("--settings") ?? "").Contains("disableAllHooks") &&
    !Has("--dangerously-skip-permissions") && !Has("--allow-dangerously-skip-permissions") &&
    !string.IsNullOrEmpty(Value("--system-prompt")) && (initial is null) != (resume is null) && Guid.TryParse(session, out _);
var observation = new
{
    fixture, session, first = initial is not null, resume = resume is not null, safeFlags,
    ownsMarker = prompt.Contains("STEVE-QA-PRIVATE-CONTEXT-91725"),
    otherMarker = prompt.Contains("KITTY-QA-PRIVATE-CONTEXT-91725"),
    priorRealCheckpoint = prompt.Contains("QA fixture output: simulated Claude Code reply."),
    annaAnswer = prompt.Contains("ANNA-QA-ANSWER"),
    promptLength = prompt.Length,
    // No prompt text, credentials or external process info are retained.
    argsCount = args.Length,
    pid = Environment.ProcessId,
    cwd = Environment.CurrentDirectory
};
await File.AppendAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixture-log.ndjson"), JsonSerializer.Serialize(observation) + Environment.NewLine);
if (!safeFlags || fixture == "unknown" || observation.otherMarker)
{
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = "Fixture rejected unexpected CLI request", session_id = session, num_turns = 1 }));
    return 4;
}
if (fixture == "[qa-claude-slow]")
    await Task.Delay(TimeSpan.FromSeconds(8)); // bounded lifetime if the disposable API is killed abruptly
if (fixture == "[qa-claude-quota]")
{
    Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = "You've reached your usage limit. Try again later.", session_id = session, num_turns = 1 }));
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
Console.WriteLine(JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result, session_id = session, num_turns = 1 }));
return 0;
