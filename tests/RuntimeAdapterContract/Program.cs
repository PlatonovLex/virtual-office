using System.Net;
using System.Text;
using System.Text.Json;
using VirtualOffice.Api;

// No actual provider or credential: every request terminates in the in-process handler.
var agent = new AgentView("victor", "Виктор", "Developer", "idle", "Test provider", ["C#"], "t1",
    OpenAiCompatibleRuntimeAdapter.AdapterId, "ctx-victor", "Выполняй только текстовый анализ.");
var task = new TaskView("t1", "Проверить API", "Тестовый запрос", "in_progress", agent.Id, "normal", "", "");
var context = new AgentContextView(agent.Id, agent.ContextId, 1,
    [new("e1", "note", "Сохранить контракт", "", task.Id, "manual", 1)]);
var request = new AgentExecutionRequest("run-1", 1, agent, task, context, null);
var endpoint = new Uri("https://example.invalid/v1/chat/completions");
var passes = 0;
const string fakeKey = "mock-only-not-a-real-key";

void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
}
void Pass(string name) { passes++; Console.WriteLine("PASS " + name); }
async Task<(AgentExecutionResult Result, MockHandler Handler)> Run(HttpStatusCode code, string body,
    AgentExecutionRequest? input = null, TimeSpan? delay = null, TimeSpan? timeout = null)
{
    var handler = new MockHandler(async (msg, token) =>
    {
        if (delay.HasValue) await Task.Delay(delay.Value, token);
        return new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    });
    using var client = new HttpClient(handler);
    var adapter = new OpenAiCompatibleRuntimeAdapter(client, endpoint, "fixed-test-model", fakeKey, "Test provider", timeout);
    var result = await adapter.ExecuteAsync(input ?? request, CancellationToken.None);
    return (result, handler);
}

const string good = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"Текстовый результат\"}}]}";
var ok = await Run(HttpStatusCode.OK, good);
Check(ok.Result.Outcome == "succeeded" && ok.Result.Output == "Текстовый результат" && ok.Result.SessionRef is null, "text-only stateless result");
Check(ok.Handler.Calls == 1 && ok.Handler.Url == endpoint && ok.Handler.Method == HttpMethod.Post && ok.Handler.Authorization == "Bearer " + fakeKey, "exact configured endpoint and auth");
using (var payload = JsonDocument.Parse(ok.Handler.Body!))
{
    var root = payload.RootElement;
    Check(root.GetProperty("model").GetString() == "fixed-test-model", "configured model is immutable");
    Check(root.GetProperty("stream").GetBoolean() == false && root.GetProperty("max_tokens").GetInt32() == 1024, "bounded text request");
    Check(!root.TryGetProperty("tools", out _) && !root.TryGetProperty("tool_choice", out _), "no tools advertised");
    Check(!ok.Handler.Body!.Contains(fakeKey, StringComparison.Ordinal), "credential not in body");
    var msgs = root.GetProperty("messages");
    Check(msgs.GetArrayLength() == 2 && msgs[0].GetProperty("role").GetString() == "system" &&
          msgs[1].GetProperty("content").GetString()!.Contains("Сохранить контракт"), "selected employee context only");
}
Pass("success / fixed endpoint / fixed model / bounded prompt / no tools");
var longEntries = Enumerable.Range(1, 24).Select(i => new AgentContextEntryView($"entry-{i}", "note",
    $"MARKER-{i}: " + new string('x', 3000), "", task.Id, "manual", i)).ToArray();
var bounded = await Run(HttpStatusCode.OK, good, request with { Context = context with { Revision = 24, Entries = longEntries } });
using (var payload = JsonDocument.Parse(bounded.Handler.Body!))
{
    var text = payload.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
    Check(text.Contains("MARKER-24:") && !text.Contains("MARKER-1:") && text.Length < 17_000, "newest context prioritized");
}
Pass("bounded context preserves newest checkpoints");

foreach (var (badRequest, label) in new[]
{
    (request with { Agent = agent with { RuntimeId = "demo-script-v1" } }, "runtime binding"),
    (request with { Context = context with { AgentId = "anna" } }, "cross-employee context"),
    (request with { Context = context with { ContextId = "unrelated" } }, "context ID mismatch"),
    (request with { Task = task with { AssigneeId = "sam" } }, "task assignee mismatch"),
    (request with { SessionRef = "session-for-different-provider" }, "native session unsupported")
})
{
    var result = await Run(HttpStatusCode.OK, good, badRequest);
    Check(result.Result.Outcome != "succeeded" && result.Handler.Calls == 0, label);
    Pass("reject before transport: " + label);
}
foreach (var (code, outcome) in new[]
{
    (HttpStatusCode.TooManyRequests, "quota"), (HttpStatusCode.Unauthorized, "unavailable"),
    (HttpStatusCode.Forbidden, "unavailable"), (HttpStatusCode.ServiceUnavailable, "unavailable"),
    (HttpStatusCode.RequestTimeout, "timeout"), (HttpStatusCode.BadRequest, "failed"),
    (HttpStatusCode.Redirect, "failed")
})
{
    var result = await Run(code, "private-provider-error-body");
    Check(result.Result.Outcome == outcome && result.Handler.Calls == 1 && !result.Result.Output.Contains("private-provider-error-body"), "normalized non-success " + code);
    Pass("normalized HTTP " + (int)code + " → " + outcome + " / no retry");
}
foreach (var (body, label) in new[]
{
    ("not json", "malformed JSON"), ("{}", "missing choices"),
    ("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"partial\"}}]}", "truncated response"),
    ("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"pretend\",\"tool_calls\":[{}]}}]}", "unsupported tool call"),
    ("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":null}}]}", "empty text")
})
{
    var result = await Run(HttpStatusCode.OK, body);
    Check(result.Result.Outcome == "failed" && result.Handler.Calls == 1, label);
    Pass("reject result: " + label);
}
var oversized = await Run(HttpStatusCode.OK, new string('x', 1_100_000));
Check(oversized.Result.Outcome == "failed", "bounded response"); Pass("bounded response");
var timeoutResult = await Run(HttpStatusCode.OK, good, delay: TimeSpan.FromSeconds(1), timeout: TimeSpan.FromMilliseconds(20));
Check(timeoutResult.Result.Outcome == "timeout" && timeoutResult.Handler.Calls == 1, "deadline / no retry"); Pass("deadline / no retry");
using (var client = new HttpClient(new MockHandler((_, _) => throw new InvalidOperationException("should not send"))))
{
    try { _ = new OpenAiCompatibleRuntimeAdapter(client, new Uri("http://example.invalid/v1/chat/completions"), "model", fakeKey); throw new Exception("FAIL HTTP endpoint accepted"); }
    catch (ArgumentException) { Pass("HTTPS only"); }
}
Console.WriteLine($"PASS {passes} adapter contract groups; all HTTP mocked; no real provider contacted.");
await ClaudeCodeContract.RunAsync();
CodexCliContract.Run();
await FourNativeSlotsContract.RunAsync();
await VictorNativeSlotContract.RunAsync();
await PeerRuntimeContract.RunAsync();
await ClaudeCodeProposalRecoveryContract.RunAsync();

sealed class MockHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    public int Calls { get; private set; }
    public Uri? Url { get; private set; }
    public HttpMethod? Method { get; private set; }
    public string? Authorization { get; private set; }
    public string? Body { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++; Url = request.RequestUri; Method = request.Method; Authorization = request.Headers.Authorization?.ToString();
        Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        return await respond(request, cancellationToken);
    }
}
