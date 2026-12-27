using System.Net;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;
using VirtualOffice.Api;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://127.0.0.1:5187");

var localBackendPath = Path.Combine(builder.Environment.ContentRootPath, "backend");
var backendPath = File.Exists(Path.Combine(localBackendPath, "VirtualOffice.Api.csproj"))
    ? localBackendPath : builder.Environment.ContentRootPath;
var siblingFrontend = Path.Combine(backendPath, "..", "frontend");

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);
builder.Services.AddSignalR();
builder.Services.AddSingleton<IAgentRuntimeAdapter, DeterministicDemoAdapter>();
builder.Services.AddSingleton<IAgentExecutionAdapter, DeterministicExecutionAdapter>();
builder.Services.AddSingleton(sp => new ClaudeRuntimeCapability(ClaudeCodeRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton(sp => new CodexRuntimeCapability(CodexCliRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>())));
builder.Services.AddSingleton<RuntimeOrchestrator>();
builder.Services.AddHostedService<RuntimeOrchestrator>(sp => sp.GetRequiredService<RuntimeOrchestrator>());
var managedInstance = builder.Configuration["VirtualOffice:ManagedHost:Instance"];
var shutdownRequest = builder.Configuration["VirtualOffice:ManagedHost:ShutdownFile"];
if (!string.IsNullOrWhiteSpace(managedInstance) && !string.IsNullOrWhiteSpace(shutdownRequest) && Path.IsPathFullyQualified(shutdownRequest))
    builder.Services.AddHostedService(sp => new ManagedHostShutdown(shutdownRequest, sp.GetRequiredService<RuntimeOrchestrator>(),
        sp.GetRequiredService<IHostApplicationLifetime>(), sp.GetRequiredService<ILogger<ManagedHostShutdown>>()));
builder.Services.AddSingleton(sp =>
{
    var path = builder.Configuration["VirtualOffice:DbPath"]
        ?? Path.Combine(backendPath, "data", "virtual-office.db");
    var schema = Path.Combine(AppContext.BaseDirectory, "schema.sql");
    return new OfficeStore(Path.GetFullPath(path), schema, sp.GetRequiredService<IAgentRuntimeAdapter>());
});

var app = builder.Build();
// Resolve immediately so migrations and the single-instance lock happen before HTTP starts.
var store = app.Services.GetRequiredService<OfficeStore>();
var runtime = app.Services.GetRequiredService<RuntimeOrchestrator>();

app.Use(async (context, next) =>
{
    try { await next(); }
    catch (OfficeApiException error) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = error.Status;
        await context.Response.WriteAsJsonAsync(new { error = error.Message });
    }
});

// Live operations require local, same-origin JSON requests. The UI has no authorization cookies;
// direct loopback API clients may omit Origin, but browser cross-site requests are rejected.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/runtime/claude") || context.Request.Path.StartsWithSegments("/api/runtime/codex") ||
        context.Request.Path.StartsWithSegments("/api/chat") ||
        (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/api/consultations")))
        RequireLocalLiveRequest(context);
    await next();
});

var frontendPath = Path.GetFullPath(builder.Configuration["VirtualOffice:FrontendPath"]
    ?? siblingFrontend);
if (Directory.Exists(frontendPath))
{
    var files = new PhysicalFileProvider(frontendPath);
    app.Lifetime.ApplicationStopped.Register(files.Dispose);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files, OnPrepareResponse = context =>
        context.Context.Response.Headers.CacheControl = "no-cache" });
}
else
{
    app.MapGet("/", () => Results.Ok(new { name = "Virtual Office", mode = "demo", office = "/api/office" }));
}

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", mode = "demo", build = "V7.1", managedInstance, pid = Environment.ProcessId }));
app.MapGet("/api/office", () => store.Snapshot());
app.MapPost("/api/chat/{agentId}", async (string agentId, OwnerChatRequest request, CancellationToken cancellationToken) =>
    Results.Ok(await runtime.ChatAsync(agentId, request, cancellationToken)));
app.MapPost("/api/consultations", async (ProposeConsultationRequest request, IHubContext<OfficeHub> hub) =>
{
    var result = store.ProposeConsultation(request);
    await Notify(hub, app.Logger);
    return Results.Ok(result);
});
app.MapPost("/api/consultations/{id}/approve", async (string id, IHubContext<OfficeHub> hub) =>
{
    var result = store.DecideConsultation(id, true);
    await Notify(hub, app.Logger);
    return Results.Ok(result);
});
app.MapPost("/api/consultations/{id}/decline", async (string id, IHubContext<OfficeHub> hub) =>
{
    var result = store.DecideConsultation(id, false);
    await Notify(hub, app.Logger);
    return Results.Ok(result);
});
app.MapPost("/api/consultations/{id}/continue", async (string id, IHubContext<OfficeHub> hub) =>
{
    var result = store.ContinueConsultation(id);
    await Notify(hub, app.Logger);
    return Results.Ok(result);
});
app.MapGet("/api/agents/{id}/context", (string id) => store.Context(id));
app.MapPost("/api/agents/{id}/context", async (string id, AppendContextRequest request, IHubContext<OfficeHub> hub) =>
{
    var context = store.AppendContext(id, request);
    await Notify(hub, app.Logger);
    return Results.Ok(context);
});
app.MapGet("/api/work-items", () => store.WorkItems());
app.MapPost("/api/work-items", async (QueueWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.QueueWork(request);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/work-items/{id}/claim", async (string id, ClaimWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.ClaimWork(id, request);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/work-items/{id}/complete", async (string id, FinishWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.FinishWork(id, request, blocked: false);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/work-items/{id}/block", async (string id, FinishWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.FinishWork(id, request, blocked: true);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/work-items/{id}/retry", async (string id, RetryWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.RetryWork(id, request);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/work-items/{id}/handoff", async (string id, HandoffWorkRequest request, IHubContext<OfficeHub> hub) =>
{
    var item = store.HandoffWork(id, request);
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapGet("/api/runtime", () => runtime.Snapshot());
app.MapPost("/api/runtime/start", async (IHubContext<OfficeHub> hub) =>
{
    var snapshot = runtime.SetEnabled(true);
    await Notify(hub, app.Logger);
    return Results.Ok(snapshot);
});
app.MapPost("/api/runtime/stop", async (IHubContext<OfficeHub> hub) =>
{
    var snapshot = runtime.SetEnabled(false);
    await Notify(hub, app.Logger);
    return Results.Ok(snapshot);
});
app.MapPost("/api/runtime/step", async (RuntimeStepRequest? request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.StepAsync(request?.WorkItemId, cancellationToken))));
app.MapPost("/api/runtime/claude/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindClaude(request.AgentId);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/claude/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ClaudeStepAsync(request.WorkItemId, cancellationToken))));
app.MapPost("/api/runtime/codex/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindCodex(request.AgentId);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/codex/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.CodexStepAsync(request.WorkItemId, cancellationToken))));
app.MapPost("/api/runtime/demo-scenario", async (IHubContext<OfficeHub> hub) =>
{
    var item = store.CreateRuntimeDemoScenario();
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/tasks", async (CreateTaskRequest request, IHubContext<OfficeHub> hub) =>
{
    var task = store.CreateTask(request);
    await Notify(hub, app.Logger);
    return Results.Json(task, statusCode: StatusCodes.Status201Created);
});
app.MapPost("/api/tasks/{id}/status", async (string id, ChangeTaskStatusRequest request, IHubContext<OfficeHub> hub) =>
{
    var task = store.ChangeStatus(id, request.Status);
    await Notify(hub, app.Logger);
    return Results.Ok(task);
});
app.MapPost("/api/messages", async (CreateMessageRequest request, IHubContext<OfficeHub> hub) =>
{
    var message = store.CreateMessage(request);
    await Notify(hub, app.Logger);
    return Results.Json(message, statusCode: StatusCodes.Status201Created);
});
app.MapPost("/api/demo/step", async (IHubContext<OfficeHub> hub) =>
{
    store.DemoStep();
    await Notify(hub, app.Logger);
    return Results.Ok(store.Snapshot());
});
app.MapHub<OfficeHub>("/hubs/office");
app.Run();

static async Task Notify(IHubContext<OfficeHub> hub, ILogger logger)
{
    // Notifications are best-effort; SQLite is authoritative and clients can reload.
    try { await hub.Clients.All.SendAsync("office.changed"); }
    catch (Exception error) { logger.LogWarning(error, "Office notification failed after commit."); }
}

static void RequireLocalLiveRequest(HttpContext context)
{
    var request = context.Request;
    var remote = context.Connection.RemoteIpAddress;
    if (remote is not null && remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
    static bool IsLocalHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out var parsed) && IPAddress.IsLoopback(parsed));
    if (remote is null || !IPAddress.IsLoopback(remote) || !IsLocalHost(request.Host.Host))
        throw new OfficeApiException(403, "Live API доступен только с локального адреса.");

    var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
    if (fetchSite is "cross-site" or "same-site")
        throw new OfficeApiException(403, "Live API требует запрос с того же origin.");

    var origins = request.Headers.Origin;
    if (origins.Count > 0)
    {
        var port = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        if (origins.Count != 1 || !Uri.TryCreate(origins[0], UriKind.Absolute, out var origin) ||
            string.IsNullOrEmpty(origin.Host) || !IsLocalHost(origin.Host) ||
            !string.Equals(origin.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(origin.Host.Trim('[', ']'), request.Host.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase) ||
            origin.Port != port || origin.AbsolutePath != "/" || !string.IsNullOrEmpty(origin.UserInfo) ||
            !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment))
            throw new OfficeApiException(403, "Live API требует запрос с того же origin.");
    }
    if (!request.HasJsonContentType())
        throw new OfficeApiException(415, "Live API требует Content-Type: application/json.");
}

public sealed class OfficeHub : Hub { }
