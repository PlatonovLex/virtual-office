using System.Net;
using System.Text.Json;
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
builder.Services.AddSingleton(sp => new KittyCodexRuntimeCapability(CodexCliRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), kitty: true)));
builder.Services.AddSingleton(sp => new LuisCodexRuntimeCapability(CodexCliRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), luis: true)));
builder.Services.AddSingleton(sp => new SquirryCodexRuntimeCapability(CodexCliRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), squirry: true)));
builder.Services.AddSingleton(sp => new VictorCodexRuntimeCapability(CodexCliRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), victor: true)));
builder.Services.AddSingleton(sp => new SamClaudeRuntimeCapability(ClaudeCodeRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), sam: true)));
builder.Services.AddSingleton(sp => new FoxyClaudeRuntimeCapability(ClaudeCodeRuntimeAdapter.TryCreate(sp.GetRequiredService<IConfiguration>(), foxy: true)));
builder.Services.AddSingleton(sp => new EngineeringSettings(sp.GetRequiredService<IConfiguration>(), backendPath));
builder.Services.AddSingleton(sp => new EngineeringProjectRegistry(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration()));
builder.Services.AddSingleton(sp => new GitHubPullRequestGateway(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration()));
builder.Services.AddSingleton(sp => new GitRepositoryGateway(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration()));
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<IConfiguration>();
    var dbPath = Path.GetFullPath(settings["VirtualOffice:DbPath"] ?? Path.Combine(backendPath, "data", "virtual-office.db"));
    return new EngineeringWorkspaceProvisioner(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration(),
        sp.GetRequiredService<GitRepositoryGateway>(), Path.GetDirectoryName(dbPath)!);
});
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<IConfiguration>();
    var dbPath = Path.GetFullPath(settings["VirtualOffice:DbPath"] ?? Path.Combine(backendPath, "data", "virtual-office.db"));
    return new EngineeringDocumentGateway(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration(),
        sp.GetRequiredService<GitRepositoryGateway>(), Path.GetDirectoryName(dbPath)!);
});
builder.Services.AddSingleton(sp =>
{
    var settings = sp.GetRequiredService<IConfiguration>();
    var dbPath = Path.GetFullPath(settings["VirtualOffice:DbPath"] ?? Path.Combine(backendPath, "data", "virtual-office.db"));
    return new EngineeringCodeGateway(sp.GetRequiredService<EngineeringSettings>().RequireConfiguration(),
        sp.GetRequiredService<GitRepositoryGateway>(), Path.GetDirectoryName(dbPath)!);
});
builder.Services.AddSingleton<RuntimeOrchestrator>();
builder.Services.AddHostedService<RuntimeOrchestrator>(sp => sp.GetRequiredService<RuntimeOrchestrator>());
builder.Services.AddHostedService<EngineeringReviewWorker>();
builder.Services.AddHostedService<EngineeringPublicationWorker>();
builder.Services.AddHostedService<EngineeringPrReviewWorker>();
builder.Services.AddHostedService<EngineeringBacklogWorker>();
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
    if (context.Request.Path.StartsWithSegments("/api/engineering") ||
        context.Request.Path.StartsWithSegments("/api/team-work") ||
        context.Request.Path.StartsWithSegments("/api/usage"))
    {
        context.Response.Headers.CacheControl = "no-store";
        RequireLocalLiveRequest(context, !HttpMethods.IsGet(context.Request.Method));
    }
    else if (context.Request.Path.StartsWithSegments("/api/runtime/claude") || context.Request.Path.StartsWithSegments("/api/runtime/codex") ||
        context.Request.Path.StartsWithSegments("/api/runtime/kitty-codex") || context.Request.Path.StartsWithSegments("/api/runtime/sam-claude") ||
        context.Request.Path.StartsWithSegments("/api/runtime/luis-codex") ||
        context.Request.Path.StartsWithSegments("/api/runtime/squirry-codex") ||
        context.Request.Path.StartsWithSegments("/api/runtime/victor-codex") || context.Request.Path.StartsWithSegments("/api/runtime/foxy-claude") ||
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

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", mode = "demo", build = "V8.32", managedInstance, pid = Environment.ProcessId }));
app.MapGet("/api/office", () => store.Snapshot());
app.MapGet("/api/usage", (string? period) => store.ReportUsage(period));
// The bounded discussion is launched only by an explicit local JSON POST.
// The server fixes the order and identities; GETs are read-only. No repository
// access, engineering acceptance or additional calls are implied by this route.
app.MapGet("/api/team-work/capabilities", () => runtime.TeamCapability());
app.MapGet("/api/team-work/product-capabilities", () => runtime.ProductCapability());
app.MapGet("/api/team-work/revision-capabilities", () => runtime.RevisionCapability());
app.MapGet("/api/team-work/pm-recovery-capabilities", () => runtime.PmRecoveryCapability());
app.MapGet("/api/team-work", () => store.TeamWorks());
app.MapGet("/api/team-work/{id}", (string id) => store.TeamWork(id));
app.MapGet("/api/team-work/{id}/product-review", (string id) => store.ProductWork(id));
app.MapPost("/api/team-work/{id}/product-review", async (string id, JsonElement request, CancellationToken cancellationToken) =>
{
    // The caller authorizes only the fixed, bounded workflow. No caller-supplied prompt, model, tool or recipient.
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Any())
        throw new OfficeApiException(400, "Ожидается пустой JSON-объект.");
    return Results.Ok(await runtime.ProductWorkAsync(id, cancellationToken));
});
app.MapPost("/api/team-work/{id}/product-revision", async (string id, JsonElement request, CancellationToken cancellationToken) =>
{
    // Strict scope: no caller-supplied instructions or recipients, and no ambiguous replay key.
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != 2 ||
        !request.TryGetProperty("clientId", out var clientId) || clientId.ValueKind != JsonValueKind.String ||
        !Guid.TryParseExact(clientId.GetString(), "D", out var clientGuid) || clientGuid == Guid.Empty ||
        !request.TryGetProperty("expectedRound", out var expectedRound) || expectedRound.ValueKind != JsonValueKind.Number ||
        !expectedRound.TryGetInt32(out var round) || round < 0)
        throw new OfficeApiException(400, "Укажите clientId (UUID) и expectedRound (номер предыдущего раунда).");
    return Results.Ok(await runtime.ProductRevisionAsync(id, new ProductRevisionRequest(clientGuid.ToString("D"), round), cancellationToken));
});
app.MapPost("/api/team-work/{id}/recover-pm", async (string id, JsonElement request, CancellationToken cancellationToken) =>
{
    // Only the existing round can be recovered; the caller cannot supply any result,
    // native session, payload, filesystem path, provider or task definition.
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != 1 ||
        !request.TryGetProperty("expectedRound", out var expectedRound) || expectedRound.ValueKind != JsonValueKind.Number ||
        !expectedRound.TryGetInt32(out var round) || round <= 0)
        throw new OfficeApiException(400, "Укажите expectedRound — номер текущего раунда доработки.");
    return Results.Ok(await runtime.RecoverPmAsync(id, round, cancellationToken));
});
app.MapPost("/api/team-work", async (TeamWorkRequest request, CancellationToken cancellationToken) =>
    Results.Ok(await runtime.TeamWorkAsync(request, cancellationToken)));
app.MapGet("/api/engineering/backlog", () =>
{
    var cycle=store.LatestBacklog();
    return Results.Ok(new { cycle, stopping=store.QueueStopping(cycle?.Series), pickup=store.Pickup() });
});
app.MapGet("/api/engineering/backlog/reports", () =>
    Results.Text(store.DeliveryReports(),"text/plain; charset=utf-8"));
app.MapPost("/api/engineering/backlog/pickup", (JsonElement request,EngineeringWorkspaceProvisioner workspaces,
    EngineeringCodeGateway code,GitHubPullRequestGateway github) =>
{
    var fields=ReadEngineeringFields(request,"mode","revision");
    var enable=fields["mode"] switch {"on"=>true,"off"=>false,_=>throw new OfficeApiException(400,"Неверный режим.")};
    if(enable && (!workspaces.Enabled || !runtime.CodePublicationCapability(code,github).Available ||
       !runtime.CodeQaCapability(github).Available || !runtime.AcceptanceCapability(github).Available ||
       !runtime.AnalystAvailable)) throw new OfficeApiException(409,"Проверьте доступность команды и публикации.");
    return Results.Ok(store.SetPickup(enable,fields["revision"]));
});
app.MapPost("/api/engineering/backlog/resume", async (JsonElement request, EngineeringProjectRegistry projects,
    GitHubPullRequestGateway github, CancellationToken ct) =>
{
    var id=ReadEngineeringFields(request,"cycle")["cycle"];
    var last=store.LatestBacklog();
    if(last?.Followup?.Cycle==id) return Results.Ok(last);
    if(last is {Phase:"blocked",TaskId:not null} && last.Id==id &&
        await store.ReviewRepairAsync(last,projects.Get("virtual-office"),github,ct) is {} resumed)
        return Results.Ok(resumed);
    return Results.Ok(store.ResumeLeadPlan(id));
});
app.MapPost("/api/engineering/backlog/stop", (JsonElement request) =>
    Results.Ok(new { stopping=store.StopQueue(ReadEngineeringFields(request,"series")["series"]) }));
app.MapPost("/api/engineering/backlog", (JsonElement request, EngineeringWorkspaceProvisioner workspaces,
    EngineeringCodeGateway code, GitHubPullRequestGateway github) => BeginBacklog(request,workspaces,code,github,false));
app.MapPost("/api/engineering/backlog/queue", (JsonElement request, EngineeringWorkspaceProvisioner workspaces,
    EngineeringCodeGateway code, GitHubPullRequestGateway github) => BeginBacklog(request,workspaces,code,github,true));
app.MapPost("/api/engineering/backlog/recovery", (JsonElement request, EngineeringWorkspaceProvisioner workspaces,
    EngineeringCodeGateway code, GitHubPullRequestGateway github) => BeginBacklog(request,workspaces,code,github,true,true));
IResult BeginBacklog(JsonElement request, EngineeringWorkspaceProvisioner workspaces,
    EngineeringCodeGateway code, GitHubPullRequestGateway github,bool queue,bool recovery=false)
{
    var fields=ReadEngineeringFields(request,"clientId");
    var cap=runtime.CodePublicationCapability(code,github);
    if(!workspaces.Enabled || !cap.Available || !runtime.CodeQaCapability(github).Available ||
       !runtime.AcceptanceCapability(github).Available || !runtime.AnalystAvailable)
        throw new OfficeApiException(409,cap.Reason ?? "Не готовы рабочие копии, аналитик, QA или приёмка.");
    return Results.Ok(recovery ? store.StartRecovery(fields["clientId"]) : queue ? store.StartQueue(fields["clientId"]) : store.StartBacklog(fields["clientId"]));
}
app.MapGet("/api/engineering/projects", (EngineeringProjectRegistry projects) => Results.Ok(projects.List()));
app.MapPost("/api/engineering/projects/{id}/preflight", async (string id, EngineeringProjectRegistry projects,
    GitRepositoryGateway git, CancellationToken cancellationToken) =>
    Results.Ok(await git.PreflightAsync(projects.Get(id), cancellationToken)));
app.MapGet("/api/engineering/capabilities", (EngineeringWorkspaceProvisioner workspaces, EngineeringDocumentGateway documents, EngineeringCodeGateway code, GitHubPullRequestGateway github) =>
    Results.Ok(new { workspaceCreationEnabled = workspaces.Enabled, backlogBindingEnabled = true,
        codeEngineering = runtime.EngineeringCodeCapability(code),
        codePublication = runtime.CodePublicationCapability(code, github),
        codeQa = runtime.CodeQaCapability(github),
        codeAcceptance = runtime.AcceptanceCapability(github),
        codeReview = runtime.CodePublicationCapability(code, github),
        documentEngineering = runtime.EngineeringDocumentCapability(documents),
        documentReview = runtime.EngineeringReviewCapability(documents),
        documentPublication = runtime.EngineeringPublicationCapability(documents, github),
        documentPrReview = runtime.EngineeringPrReviewCapability(documents, github),
        documentRevision = runtime.EngineeringRevisionCapability(documents, github) }));
app.MapGet("/api/engineering/tasks/{id}", (string id) => Results.Ok(store.GetEngineeringTask(id)));
app.MapPost("/api/engineering/tasks/{id}/code/acceptance", async (string id, QueueQaRequest request, GitHubPullRequestGateway github, IHubContext<OfficeHub> hub) =>
{
    var cap = runtime.AcceptanceCapability(github);
    if (!cap.Available) throw new OfficeApiException(409, cap.Reason!);
    var qa = store.QueueAcceptance(id, request.ExpectedCommit);
    await Notify(hub, app.Logger);
    return Results.Ok(qa);
});
app.MapPost("/api/engineering/tasks/{id}/code/handoff", async (string id, JsonElement request, HttpContext context,
    EngineeringProjectRegistry projects, IHubContext<OfficeHub> hub) =>
{
    RequireLocalLiveRequest(context);
    var fields=ReadEngineeringFields(request,"failedRunId","successorId","expectedCommit");
    if (!IsEngineeringHex(id,32) || !IsEngineeringHex(fields["expectedCommit"],40) ||
        !IsEngineeringHex(fields["failedRunId"],32) || !IsEngineeringHex(fields["successorId"],32))
        throw new OfficeApiException(400,"Нужны исходный запуск, новая задача и SHA.");
    var project=projects.Get(store.GetEngineeringTask(id).ProjectId);
    store.LinkReviewedHandoff(project,id,fields["failedRunId"],fields["successorId"],fields["expectedCommit"]);
    await Notify(hub,app.Logger);
    return Results.Ok(store.GetEngineeringTask(id));
});
app.MapPost("/api/engineering/tasks/{id}/code/qa/supplement", async (string id, JsonElement request, HttpContext context) =>
{
    RequireLocalLiveRequest(context);
    var fields=ReadEngineeringFields(request,"expectedCommit","previousRunId");
    if (!IsEngineeringHex(id,32) || !IsEngineeringHex(fields["expectedCommit"],40) ||
        !IsEngineeringHex(fields["previousRunId"],32)) throw new OfficeApiException(400,"Нужны SHA и предыдущий запуск QA.");
    var current=store.GetEngineeringCode(id);
    var qa=current?.Qa?.SingleOrDefault(q=>q.CommitSha==fields["expectedCommit"]);
    if (qa is not {Status:"inconclusive",ChangedHead:null,PreviousRunId:null,Report.Decision:"inconclusive"} ||
        qa.RunId!=fields["previousRunId"] || current?.Publication?.CommitSha!=qa.CommitSha ||
        current.Review?.CommitSha!=qa.CommitSha || id==OfficeStore.UsagePilot)
        throw new OfficeApiException(409,"Нет незавершённого заключения для дополнения.");
    await runtime.DispatchCodeQaAsync(context.RequestServices,qa,context.RequestAborted,supplement:true);
    var result=store.GetEngineeringCode(id)!.Qa!.Single(q=>q.CardId==qa.CardId);
    if (result.PreviousRunId!=qa.RunId) throw new OfficeApiException(409,"Дополнение не запущено.");
    return Results.Ok(result);
});
app.MapPost("/api/engineering/tasks/{id}/code/qa", async (string id, QueueQaRequest request, GitHubPullRequestGateway github, IHubContext<OfficeHub> hub) =>
{
    var cap = runtime.CodeQaCapability(github);
    if (!cap.Available) throw new OfficeApiException(409, cap.Reason!);
    var qa = store.QueueCodeQa(id, request.ExpectedCommit);
    await Notify(hub, app.Logger);
    return Results.Ok(qa);
});
app.MapGet("/api/engineering/tasks/{id}/code", (string id) => Results.Ok(new { code = store.GetEngineeringCode(id) }));
app.MapPost("/api/engineering/tasks/{id}/code/propose", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringCodeGateway code, CancellationToken ct) =>
{
    var names = new HashSet<string>(StringComparer.Ordinal) { "clientId", "expectedWorkspaceId", "paths" };
    if (!IsEngineeringHex(id, 32) || request.ValueKind != JsonValueKind.Object ||
        request.EnumerateObject().Any(field => !names.Remove(field.Name)) || names.Count != 0 ||
        request.GetProperty("clientId").ValueKind != JsonValueKind.String ||
        !Guid.TryParseExact(request.GetProperty("clientId").GetString(), "D", out var client) || client == Guid.Empty ||
        request.GetProperty("expectedWorkspaceId").ValueKind != JsonValueKind.String ||
        !IsEngineeringHex(request.GetProperty("expectedWorkspaceId").GetString()!, 32) ||
        request.GetProperty("paths").ValueKind != JsonValueKind.Array ||
        request.GetProperty("paths").GetArrayLength() is < 1 or > 4 ||
        request.GetProperty("paths").EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
        throw new OfficeApiException(400, "Укажите clientId, рабочую копию и от одного до четырёх путей исходного кода.");
    var paths = request.GetProperty("paths").EnumerateArray().Select(p => p.GetString()!).ToArray();
    if (!EngineeringCodeGateway.ValidPaths(paths)) throw new OfficeApiException(400, "Недопустимые или повторяющиеся пути исходного кода.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.ProposeEngineeringCodeAsync(id, client.ToString("D"),
        request.GetProperty("expectedWorkspaceId").GetString()!, paths, projects.Get(task.ProjectId), code, ct));
});
app.MapPost("/api/engineering/tasks/{id}/code/recover", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringCodeGateway code, IConfiguration settings, CancellationToken ct) =>
{
    var fields = ReadEngineeringFields(request, "expectedWorkspaceId", "runId");
    if (!IsEngineeringHex(id, 32) || !IsEngineeringHex(fields["expectedWorkspaceId"], 32) || !IsEngineeringHex(fields["runId"], 32))
        throw new OfficeApiException(400, "Укажите рабочую копию и исходный запуск.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.RecoverCodeAsync(id, fields["expectedWorkspaceId"], fields["runId"],
        projects.Get(task.ProjectId), code, settings["VirtualOffice:FoxyClaude:ConfigDirectory"], ct));
});
foreach (var step in new[] { "review", "review-cycle", "correct" })
app.MapPost("/api/engineering/tasks/{id}/code/" + step, async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringCodeGateway code, GitHubPullRequestGateway github) =>
{
    var fields = ReadEngineeringFields(request, "expectedWorkspaceId", "runId", "expectedProposalSha256", "expectedCommit", "prNumber");
    if (!IsEngineeringHex(id, 32) || !IsEngineeringHex(fields["expectedWorkspaceId"], 32) ||
        !IsEngineeringHex(fields["runId"], 32) || !IsEngineeringHex(fields["expectedProposalSha256"], 64) ||
        !IsEngineeringHex(fields["expectedCommit"], 40) ||
        !int.TryParse(fields["prNumber"], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pr) ||
        pr <= 0 || fields["prNumber"][0] == '0')
        throw new OfficeApiException(400, "Укажите рабочую копию, запуск, SHA-256, коммит и номер PR.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.RequestCodeReviewAsync(projects.Get(task.ProjectId), code, github, id,
        fields["expectedWorkspaceId"], fields["runId"], fields["expectedProposalSha256"], fields["expectedCommit"], pr, step));
});
foreach (var action in new[] { "publish", "publish-and-review", "publish-and-review-cycle" })
app.MapPost("/api/engineering/tasks/{id}/code/" + action, async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringCodeGateway code, GitHubPullRequestGateway github, CancellationToken ct) =>
{
    var fields = ReadEngineeringFields(request, "expectedWorkspaceId", "runId", "expectedProposalSha256");
    if (!IsEngineeringHex(id, 32) || !IsEngineeringHex(fields["expectedWorkspaceId"], 32) ||
        !IsEngineeringHex(fields["runId"], 32) || !IsEngineeringHex(fields["expectedProposalSha256"], 64))
        throw new OfficeApiException(400, "Укажите рабочую копию, запуск и SHA-256 применённого предложения.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.PublishCodeAsync(id, fields["expectedWorkspaceId"], fields["runId"],
        fields["expectedProposalSha256"], projects.Get(task.ProjectId), code, github, ct, action != "publish", action == "publish-and-review-cycle"));
});
app.MapPost("/api/engineering/tasks/{id}/code/apply", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringCodeGateway code, CancellationToken ct) =>
{
    var fields = ReadEngineeringFields(request, "expectedWorkspaceId", "runId", "expectedProposalSha256");
    if (!IsEngineeringHex(id, 32) || !IsEngineeringHex(fields["expectedWorkspaceId"], 32) ||
        !IsEngineeringHex(fields["runId"], 32) || !IsEngineeringHex(fields["expectedProposalSha256"], 64))
        throw new OfficeApiException(400, "Требуются точные идентификаторы рабочей копии, запуска и SHA-256 предложения.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.ApplyEngineeringCodeAsync(id, fields["expectedWorkspaceId"], fields["runId"],
        fields["expectedProposalSha256"], projects.Get(task.ProjectId), code, ct));
});
app.MapGet("/api/engineering/tasks/{id}/document", (string id) => Results.Ok(new { document = store.GetEngineeringDocument(id) }));
app.MapGet("/api/engineering/tasks/{id}/document/review", (string id) => Results.Ok(new { review = store.GetEngineeringDocumentReview(id) }));
app.MapGet("/api/engineering/tasks/{id}/document/publication", (string id) => Results.Ok(new { publication = store.GetEngineeringDocumentPublication(id) }));
app.MapGet("/api/engineering/tasks/{id}/document/pr-review", (string id) => Results.Ok(new { review = store.GetEngineeringPrReview(id) }));
app.MapGet("/api/engineering/tasks/{id}/document/revision", (string id) => Results.Ok(store.GetEngineeringRevisionSnapshot(id)));
app.MapPost("/api/engineering/tasks/{id}/document/revision", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken) =>
{
    var fields = new HashSet<string>(StringComparer.Ordinal) { "expectedCommit", "expectedReviewId", "maxRounds" };
    if (!IsEngineeringHex(id, 32) || request.ValueKind != JsonValueKind.Object ||
        request.EnumerateObject().Any(field => !fields.Remove(field.Name)) ||
        fields.Contains("expectedCommit") || fields.Contains("expectedReviewId") ||
        !request.TryGetProperty("expectedCommit", out var commit) || commit.ValueKind != JsonValueKind.String || !IsEngineeringHex(commit.GetString()!, 40) ||
        !request.TryGetProperty("expectedReviewId", out var review) || review.ValueKind != JsonValueKind.Number ||
        !review.TryGetInt64(out var reviewId) || reviewId is <= 0 or > 9007199254740991L)
        throw new OfficeApiException(400, "Expected exact prior commit SHA and review ID.");
    var maxRounds = 1;
    if (request.TryGetProperty("maxRounds", out var budget) &&
        (budget.ValueKind != JsonValueKind.Number || !budget.TryGetInt32(out maxRounds) || maxRounds is < 1 or > 3))
        throw new OfficeApiException(400, "Expected maxRounds between 1 and 3.");
    return Results.Ok(new { revision = await runtime.StartEngineeringRevisionAsync(id, commit.GetString()!, reviewId,
        maxRounds, projects, documents, github, cancellationToken) });
});
app.MapPost("/api/engineering/tasks/{id}/document/revision/retry-author", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken) =>
{
    var fields = new HashSet<string>(StringComparer.Ordinal) { "expectedRound", "expectedRunId", "expectedCommit", "expectedReviewId" };
    if (!IsEngineeringHex(id, 32) || request.ValueKind != JsonValueKind.Object ||
        request.EnumerateObject().Any(field => !fields.Remove(field.Name)) || fields.Count != 0 ||
        !request.TryGetProperty("expectedRound", out var roundValue) || roundValue.ValueKind != JsonValueKind.Number ||
        !roundValue.TryGetInt32(out var round) || round is < 1 or > 6 ||
        !request.TryGetProperty("expectedRunId", out var run) || run.ValueKind != JsonValueKind.String || !IsEngineeringHex(run.GetString()!, 32) ||
        !request.TryGetProperty("expectedCommit", out var commit) || commit.ValueKind != JsonValueKind.String || !IsEngineeringHex(commit.GetString()!, 40) ||
        !request.TryGetProperty("expectedReviewId", out var review) || review.ValueKind != JsonValueKind.Number ||
        !review.TryGetInt64(out var reviewId) || reviewId is <= 0 or > 9007199254740991L)
        throw new OfficeApiException(400, "Expected exact blocked round, author run, prior commit and review ID.");
    return Results.Ok(new { revision = await runtime.RetryEngineeringRevisionAuthorAsync(id, round, run.GetString()!,
        commit.GetString()!, reviewId, projects, documents, github, cancellationToken) });
});
app.MapPost("/api/engineering/tasks/{id}/document/pr-review/retry", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken) =>
{
    var names = new HashSet<string>(StringComparer.Ordinal) { "expectedRunId", "expectedCommit", "prNumber" };
    if (!IsEngineeringHex(id, 32) || request.ValueKind != JsonValueKind.Object ||
        request.EnumerateObject().Any(field => !names.Remove(field.Name)) || names.Count != 0 ||
        !request.TryGetProperty("expectedRunId", out var oldRun) || oldRun.ValueKind != JsonValueKind.String ||
        !IsEngineeringHex(oldRun.GetString()!, 32) ||
        !request.TryGetProperty("expectedCommit", out var commit) || commit.ValueKind != JsonValueKind.String ||
        !IsEngineeringHex(commit.GetString()!, 40) ||
        !request.TryGetProperty("prNumber", out var pr) || pr.ValueKind != JsonValueKind.Number || !pr.TryGetInt32(out var number) || number <= 0)
        throw new OfficeApiException(400, "Ожидаются ID первого запуска, точная SHA ревизии и номер PR.");
    return Results.Ok(new { review = await runtime.RetryEngineeringPrReviewAsync(id, oldRun.GetString()!,
        commit.GetString()!, number, projects, documents, github, cancellationToken) });
});
app.MapPost("/api/engineering/pr-review-automation", async (JsonElement request, EngineeringProjectRegistry projects,
    EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken) =>
{
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != 1 ||
        !request.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new OfficeApiException(400, "Ожидается только enabled (boolean).");
    return Results.Ok(await runtime.SetEngineeringPrReviewAutomationAsync(projects, documents, github, enabled.GetBoolean(), cancellationToken));
});
app.MapPost("/api/engineering/publication-automation", async (JsonElement request, EngineeringProjectRegistry projects,
    EngineeringDocumentGateway documents, GitHubPullRequestGateway github, CancellationToken cancellationToken) =>
{
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != 1 ||
        !request.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new OfficeApiException(400, "Ожидается только enabled (boolean).");
    return Results.Ok(await runtime.SetEngineeringPublicationAutomationAsync(projects, documents, github, enabled.GetBoolean(), cancellationToken));
});
app.MapPost("/api/engineering/review-automation", (JsonElement request, EngineeringDocumentGateway documents) =>
{
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != 1 ||
        !request.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new OfficeApiException(400, "Ожидается только enabled (boolean).");
    return Results.Ok(runtime.SetEngineeringReviewAutomation(documents, enabled.GetBoolean()));
});
app.MapPost("/api/engineering/tasks/{id}/document/propose", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, CancellationToken cancellationToken) =>
{
    var peerReview = false;
    if (request.ValueKind == JsonValueKind.Object && request.TryGetProperty("peerReview", out var mode))
    {
        if (mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            request.EnumerateObject().Count(p => p.Name == "peerReview") != 1)
            throw new OfficeApiException(400, "Invalid peerReview flag.");
        peerReview = mode.GetBoolean();
        var rest = request.EnumerateObject().Where(p => p.Name != "peerReview").ToArray();
        if (rest.Length != 2 || rest.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != 2)
            throw new OfficeApiException(400, "Invalid proposal fields.");
        request = JsonSerializer.SerializeToElement(rest.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal));
    }
    var fields = ReadEngineeringFields(request, "clientId", "expectedWorkspaceId");
    if (!Guid.TryParseExact(fields["clientId"], "D", out var clientId) || clientId == Guid.Empty || !IsEngineeringHex(fields["expectedWorkspaceId"], 32))
        throw new OfficeApiException(400, "Нужны clientId (UUID) и ID текущей рабочей копии.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.ProposeEngineeringDocumentAsync(id, fields["clientId"], fields["expectedWorkspaceId"],
        projects.Get(task.ProjectId), documents, cancellationToken, peerReview));
});
app.MapPost("/api/engineering/tasks/{id}/document/apply", async (string id, JsonElement request,
    EngineeringProjectRegistry projects, EngineeringDocumentGateway documents, CancellationToken cancellationToken) =>
{
    var fields = ReadEngineeringFields(request, "expectedWorkspaceId", "runId", "expectedProposalSha256");
    if (!IsEngineeringHex(fields["expectedWorkspaceId"], 32) || !IsEngineeringHex(fields["runId"], 32) ||
        !IsEngineeringHex(fields["expectedProposalSha256"], 64))
        throw new OfficeApiException(400, "Укажите ID копии, запуска и контрольную сумму предложения.");
    var task = store.GetEngineeringTask(id);
    return Results.Ok(await runtime.ApplyEngineeringDocumentAsync(id, fields["expectedWorkspaceId"], fields["runId"],
        fields["expectedProposalSha256"], projects.Get(task.ProjectId), documents, cancellationToken));
});
// Owner-only clarification of a still-unstarted PM backlog item; no path, ref, model or command input.
app.MapPost("/api/engineering/tasks/{id}/bind", async (string id, JsonElement request, EngineeringProjectRegistry projects,
    IHubContext<OfficeHub> hub) =>
{
    var names = new HashSet<string>(StringComparer.Ordinal) { "projectId", "expectedUpdatedAt", "title", "amendment" };
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != names.Count ||
        request.EnumerateObject().Any(field => !names.Remove(field.Name) || field.Value.ValueKind != JsonValueKind.String) || names.Count != 0)
        throw new OfficeApiException(400, "Укажите только projectId, expectedUpdatedAt, title и amendment.");
    var projectId = request.GetProperty("projectId").GetString();
    if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 64)
        throw new OfficeApiException(400, "Некорректный ID проекта.");
    var result = store.BindExistingEngineeringTask(id, projects.Get(projectId),
        request.GetProperty("expectedUpdatedAt").GetString()!, request.GetProperty("title").GetString()!,
        request.GetProperty("amendment").GetString()!);
    await Notify(hub, app.Logger);
    return Results.Ok(result);
});
// An explicitly configured operator action, not a model-controlled shell endpoint.
// Repository writes are limited to a fresh unique local workspace under the application's data directory.
app.MapPost("/api/engineering/tasks/{id}/workspace", async (string id, EngineeringProjectRegistry projects,
    EngineeringWorkspaceProvisioner workspaces, IHubContext<OfficeHub> hub, CancellationToken cancellationToken) =>
{
    if (!workspaces.Enabled) throw new OfficeApiException(403, "Создание рабочих копий не разрешено конфигурацией офиса.");
    var task = store.GetEngineeringTask(id);
    var project = projects.Get(task.ProjectId);
    var reservation = store.ReserveEngineeringWorkspace(id, project);
    if (!reservation.Created) return Results.Ok(reservation.Task);
    var workspaceId = reservation.Task.WorkspaceId ?? throw new InvalidOperationException("Missing workspace reservation.");
    await Notify(hub, app.Logger);
    EngineeringWorkspaceResult result;
    try { result = await workspaces.PrepareAsync(project, id, workspaceId, cancellationToken); }
    catch (OperationCanceledException) { result = new(false, null, null, "cancelled"); }
    catch (Exception ex)
    {
        // Runner output and paths must not become contextual instructions or browser error text.
        app.Logger.LogWarning("Engineering workspace provisioning failed ({ErrorType}).", ex.GetType().Name);
        result = new(false, null, null, "verification_failed");
    }
    var completed = store.FinishEngineeringWorkspace(id, workspaceId, result.Success, result.Branch, result.BaseCommit, result.Error);
    await Notify(hub, app.Logger);
    return Results.Ok(completed);
});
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
app.MapPost("/api/runtime/kitty-codex/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.KittyCodex);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/kitty-codex/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.KittyCodex, cancellationToken))));
app.MapPost("/api/runtime/victor-codex/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.VictorCodex);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/victor-codex/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.VictorCodex, cancellationToken))));
app.MapPost("/api/runtime/luis-codex/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.LuisCodex);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/luis-codex/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.LuisCodex, cancellationToken))));
app.MapPost("/api/runtime/squirry-codex/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.SquirryCodex);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/squirry-codex/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.SquirryCodex, cancellationToken))));
app.MapPost("/api/runtime/sam-claude/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.SamClaude);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/sam-claude/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.SamClaude, cancellationToken))));
app.MapPost("/api/runtime/foxy-claude/bind", async (ClaudeBindRequest request, IHubContext<OfficeHub> hub) =>
{
    var agent = runtime.BindProductEmployee(request.AgentId, RuntimeBindings.FoxyClaude);
    await Notify(hub, app.Logger);
    return Results.Ok(agent);
});
app.MapPost("/api/runtime/foxy-claude/step", async (RuntimeStepRequest request, CancellationToken cancellationToken) =>
    Results.Ok(new RuntimeStepResponse(await runtime.ProductEmployeeStepAsync(request.WorkItemId, RuntimeBindings.FoxyClaude, cancellationToken))));
app.MapPost("/api/runtime/demo-scenario", async (IHubContext<OfficeHub> hub) =>
{
    var item = store.CreateRuntimeDemoScenario();
    await Notify(hub, app.Logger);
    return Results.Ok(item);
});
app.MapPost("/api/tasks", async (CreateTaskRequest request, HttpContext context, IHubContext<OfficeHub> hub) =>
{
    EngineeringProject? project = null;
    if (request.ProjectId is not null)
    {
        RequireLocalLiveRequest(context);
        if (string.IsNullOrWhiteSpace(request.ProjectId)) throw new OfficeApiException(400, "Укажите ID разрешённого проекта или не задавайте проект.");
        project = context.RequestServices.GetRequiredService<EngineeringProjectRegistry>().Get(request.ProjectId);
    }
    var task = store.CreateTask(request, project);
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

static Dictionary<string, string> ReadEngineeringFields(JsonElement request, params string[] names)
{
    var expected = new HashSet<string>(names, StringComparer.Ordinal);
    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
    if (request.ValueKind != JsonValueKind.Object || request.EnumerateObject().Count() != names.Length)
        throw new OfficeApiException(400, "Неверный формат запроса.");
    foreach (var field in request.EnumerateObject())
    {
        if (!expected.Remove(field.Name) || field.Value.ValueKind != JsonValueKind.String ||
            field.Value.GetString() is not { Length: > 0 and <= 64 } value)
            throw new OfficeApiException(400, "Недопустимое поле запроса.");
        fields.Add(field.Name, value);
    }
    if (expected.Count != 0) throw new OfficeApiException(400, "Отсутствует обязательное поле запроса.");
    return fields;
}

static bool IsEngineeringHex(string value, int length) => value.Length == length &&
    value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

static void RequireLocalLiveRequest(HttpContext context, bool requireJson = true)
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
    if (requireJson && !request.HasJsonContentType())
        throw new OfficeApiException(415, "Live API требует Content-Type: application/json.");
}

public sealed class OfficeHub : Hub { }
