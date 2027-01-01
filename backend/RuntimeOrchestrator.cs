using Microsoft.AspNetCore.SignalR;

namespace VirtualOffice.Api;

public sealed record TeamWorkCapability(bool Available, string? Reason, bool Busy, bool PeerAvailable = false);

/// <summary>Opt-in demo dispatcher, single live invocations and an explicit bounded team conversation. Results are text, never commands.</summary>
public sealed partial class RuntimeOrchestrator : BackgroundService
{
    private readonly OfficeStore _store;
    private readonly IHubContext<OfficeHub> _hub;
    private readonly ILogger<RuntimeOrchestrator> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Dictionary<string, IAgentExecutionAdapter> _demoAdapters;
    private readonly IAgentExecutionAdapter? _claudeAdapter;
    private readonly IAgentExecutionAdapter? _codexAdapter;
    private readonly IAgentExecutionAdapter? _kittyCodexAdapter;
    private readonly IAgentExecutionAdapter? _luisCodexAdapter;
    private readonly IAgentExecutionAdapter? _squirryCodexAdapter;
    private readonly IAgentExecutionAdapter? _victorCodexAdapter;
    private readonly IAgentExecutionAdapter? _samClaudeAdapter;
    private readonly IAgentExecutionAdapter? _foxyClaudeAdapter;
    private readonly SemaphoreSlim _dispatch = new(1, 1);
    private readonly object _control = new();
    private volatile bool _enabled;
    private bool _draining;

    public RuntimeOrchestrator(OfficeStore store, IEnumerable<IAgentExecutionAdapter> adapters, ClaudeRuntimeCapability claude, CodexRuntimeCapability codex,
        KittyCodexRuntimeCapability kittyCodex, SamClaudeRuntimeCapability samClaude, VictorCodexRuntimeCapability victorCodex, FoxyClaudeRuntimeCapability foxyClaude,
        IHubContext<OfficeHub> hub, ILogger<RuntimeOrchestrator> logger, IHostApplicationLifetime lifetime,
        LuisCodexRuntimeCapability? luisCodex = null,
        SquirryCodexRuntimeCapability? squirryCodex = null)
    {
        _store = store;
        _hub = hub;
        _logger = logger;
        _lifetime = lifetime;
        _demoAdapters = adapters.Where(adapter => adapter.IsSimulation).ToDictionary(adapter => adapter.Id, StringComparer.Ordinal);
        // Use only this individually configured Claude capability; never silently choose a fallback.
        _claudeAdapter = claude.Adapter is { IsSimulation: false, Id: RuntimeBindings.Claude } ? claude.Adapter : null;
        _codexAdapter = codex.Adapter is { IsSimulation: false, Id: RuntimeBindings.Codex } ? codex.Adapter : null;
        _kittyCodexAdapter = kittyCodex.Adapter is { IsSimulation: false, Id: RuntimeBindings.KittyCodex } ? kittyCodex.Adapter : null;
        _luisCodexAdapter = luisCodex?.Adapter is { IsSimulation: false, Id: RuntimeBindings.LuisCodex } ? luisCodex.Adapter : null;
        _squirryCodexAdapter = squirryCodex?.Adapter is { IsSimulation: false, Id: RuntimeBindings.SquirryCodex } ? squirryCodex.Adapter : null;
        _victorCodexAdapter = victorCodex.Adapter is { IsSimulation: false, Id: RuntimeBindings.VictorCodex } ? victorCodex.Adapter : null;
        _samClaudeAdapter = samClaude.Adapter is { IsSimulation: false, Id: RuntimeBindings.SamClaude } ? samClaude.Adapter : null;
        _foxyClaudeAdapter = foxyClaude.Adapter is { IsSimulation: false, Id: RuntimeBindings.FoxyClaude } ? foxyClaude.Adapter : null;
    }

    private IAgentExecutionAdapter? LiveAdapter(string runtimeId) => runtimeId switch
    {
        RuntimeBindings.Claude => _claudeAdapter,
        RuntimeBindings.Codex => _codexAdapter,
        RuntimeBindings.KittyCodex => _kittyCodexAdapter,
        RuntimeBindings.LuisCodex => _luisCodexAdapter,
        RuntimeBindings.SquirryCodex => _squirryCodexAdapter,
        RuntimeBindings.VictorCodex => _victorCodexAdapter,
        RuntimeBindings.SamClaude => _samClaudeAdapter,
        RuntimeBindings.FoxyClaude => _foxyClaudeAdapter,
        _ => null
    };

    public RuntimeView Snapshot() => new(_enabled, "demo", _store.RuntimeRuns(),
        [.. _demoAdapters.Values.Select(adapter => new RuntimeProviderView(adapter.Id, adapter.Provider, true, true)),
         new RuntimeProviderView(RuntimeBindings.Claude, RuntimeBindings.ClaudeProvider, false, _claudeAdapter is not null,
            (_claudeAdapter as ClaudeCodeRuntimeAdapter)?.MaxBudgetUsd),
         new RuntimeProviderView(RuntimeBindings.Codex, RuntimeBindings.CodexProvider, false, _codexAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.KittyCodex, RuntimeBindings.Provider(RuntimeBindings.KittyCodex), false, _kittyCodexAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.LuisCodex, RuntimeBindings.CodexProvider, false, _luisCodexAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.SquirryCodex, RuntimeBindings.CodexProvider, false, _squirryCodexAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.VictorCodex, RuntimeBindings.Provider(RuntimeBindings.VictorCodex), false, _victorCodexAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.SamClaude, RuntimeBindings.Provider(RuntimeBindings.SamClaude), false, _samClaudeAdapter is not null,
            (_samClaudeAdapter as ClaudeCodeRuntimeAdapter)?.MaxBudgetUsd),
         new RuntimeProviderView(RuntimeBindings.FoxyClaude, RuntimeBindings.Provider(RuntimeBindings.FoxyClaude), false, _foxyClaudeAdapter is not null,
            (_foxyClaudeAdapter as ClaudeCodeRuntimeAdapter)?.MaxBudgetUsd),
         new RuntimeProviderView("openai-compatible-v1", "OpenAI-compatible", false, false)]);

    public RuntimeView SetEnabled(bool enabled)
    {
        lock (_control)
        {
            if (_draining && enabled) throw new OfficeApiException(409, "Office restart in progress.");
            _enabled = enabled;
        }
        return Snapshot();
    }

    // Acquire the dispatch gate without blocking. A restart never cancels a live provider call.
    internal bool TryBeginManagedShutdown()
    {
        lock (_control)
        {
            if (!_dispatch.Wait(0)) return false;
            try { _draining = true; _enabled = false; return true; }
            finally { _dispatch.Release(); }
        }
    }

    public Task<RuntimeRunView?> StepAsync(string? workItemId, CancellationToken cancellationToken) =>
        RunOneAsync(workItemId, false, cancellationToken, RuntimeBindings.Demo);

    public AgentView BindClaude(string? agentId)
    {
        if (_claudeAdapter is null) throw new OfficeApiException(409, "Claude Code не подключён в настройках локального сервера.");
        return _store.BindClaude(agentId);
    }

    public Task<RuntimeRunView?> ClaudeStepAsync(string? workItemId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workItemId)) throw new OfficeApiException(400, "Укажите конкретный workItemId для Claude Code.");
        if (_claudeAdapter is null) throw new OfficeApiException(409, "Claude Code не подключён в настройках локального сервера.");
        return RunOneAsync(workItemId, false, cancellationToken, RuntimeBindings.Claude);
    }

    public AgentView BindCodex(string? agentId)
    {
        if (_codexAdapter is null) throw new OfficeApiException(409, "Codex CLI недоступен.");
        return _store.BindCodex(agentId);
    }
    public Task<RuntimeRunView?> CodexStepAsync(string? workItemId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workItemId)) throw new OfficeApiException(400, "Укажите конкретный workItemId для Codex.");
        if (_codexAdapter is null) throw new OfficeApiException(409, "Codex CLI недоступен.");
        return RunOneAsync(workItemId, false, cancellationToken, RuntimeBindings.Codex);
    }

    public AgentView BindProductEmployee(string? agentId, string runtimeId)
    {
        if (runtimeId is not (RuntimeBindings.KittyCodex or RuntimeBindings.SamClaude or RuntimeBindings.VictorCodex or RuntimeBindings.FoxyClaude or RuntimeBindings.LuisCodex or RuntimeBindings.SquirryCodex) || LiveAdapter(runtimeId) is null)
            throw new OfficeApiException(409, "Отдельный AI сотрудника ещё не настроен или не авторизован.");
        return _store.BindLive(agentId, runtimeId);
    }

    public TeamWorkCapability EngineeringDocumentCapability(EngineeringDocumentGateway gateway)
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy);
            if (!gateway.Enabled) return new(false, "Документационный инженерный режим не разрешён конфигурацией.", busy);
            if (_victorCodexAdapter is not CodexCliRuntimeAdapter)
                return new(false, "Отдельный Codex Виктора недоступен.", busy);
            return new(true, null, busy, gateway.PublicationEnabled && EngineeringPeerRuntimeReady());
        }
    }

    private bool EngineeringPeerRuntimeReady() => _victorCodexAdapter is CodexCliRuntimeAdapter &&
        _foxyClaudeAdapter is ClaudeCodeRuntimeAdapter && _store.EngineeringPeerBindingsReady();

    private bool EngineeringPairRuntimeReady(EngineeringParticipants pair) => pair.IsPeer
        ? EngineeringPeerRuntimeReady()
        : _victorCodexAdapter is CodexCliRuntimeAdapter && _claudeAdapter is ClaudeCodeRuntimeAdapter &&
            _store.EngineeringReviewBindingsReady();

    internal async Task<EngineeringDocumentView> ProposeEngineeringDocumentAsync(string taskId, string clientId,
        string expectedWorkspaceId, EngineeringProject project, EngineeringDocumentGateway gateway, CancellationToken cancellationToken,
        bool peerReview = false)
    {
        // A replay reads only the already accepted attempt; it never consumes a second call.
        var existing = _store.ExistingEngineeringDocument(taskId, clientId, expectedWorkspaceId, peerReview);
        if (existing is not null) return existing;
        if (!await _dispatch.WaitAsync(0, cancellationToken))
        {
            existing = _store.ExistingEngineeringDocument(taskId, clientId, expectedWorkspaceId, peerReview);
            if (existing is not null) return existing;
            throw new OfficeApiException(409, "Оркестратор уже выполняет работу.");
        }
        try
        {
            existing = _store.ExistingEngineeringDocument(taskId, clientId, expectedWorkspaceId, peerReview);
            if (existing is not null) return existing;
            var capability = EngineeringDocumentCapability(gateway);
            if (!capability.Available) throw new OfficeApiException(409, capability.Reason!);
            if (peerReview && !capability.PeerAvailable)
                throw new OfficeApiException(409, "Взаимное ревью требует два закреплённых AI и разрешённый GitHub workflow.");
            var task = _store.GetEngineeringTask(taskId);
            if (task.WorkspaceId != expectedWorkspaceId || task.ProjectId != project.Id ||
                task.WorkspaceState != "ready" || task.AssigneeId != task.WorkspaceAssigneeId ||
                !(task.AssigneeId == RuntimeBindings.VictorEmployee || peerReview && task.AssigneeId == RuntimeBindings.FoxyEmployee))
                throw new OfficeApiException(409, "Нужна подтверждённая текущая рабочая копия закреплённого разработчика.");
            var check = await gateway.CheckDocumentAsync(project, task, cancellationToken);
            if (!check.Success || check.Context is null)
                throw new OfficeApiException(409, "Инженерная копия или актуальная базовая ветка не прошли проверку. AI не вызывался.");
            cancellationToken.ThrowIfCancellationRequested();
            EngineeringDocumentStart start;
            lock (_control)
            {
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается.");
                start = _store.StartEngineeringDocument(taskId, clientId, expectedWorkspaceId, project, check.Context, peerReview);
            }
            if (start.Claim is null) return start.View;
            // Accepted explicit AI request survives a browser disconnect, with the existing deadline,
            // context/fence, usage, native session and managed shutdown semantics.
            try { await ExecuteClaimedAsync(start.Claim, CancellationToken.None); }
            catch
            {
                try { _store.CancelRun(start.Claim.Run.Id); } catch { /* preserve original failure */ }
                throw;
            }
            return _store.GetEngineeringDocument(taskId) ?? throw new InvalidOperationException("Engineering proposal missing after run.");
        }
        finally { _dispatch.Release(); }
    }

    internal async Task<EngineeringDocumentView> ApplyEngineeringDocumentAsync(string taskId, string expectedWorkspaceId,
        string runId, string expectedProposalSha256, EngineeringProject project, EngineeringDocumentGateway gateway,
        CancellationToken cancellationToken)
    {
        if (!await _dispatch.WaitAsync(0, cancellationToken))
            throw new OfficeApiException(409, "Оркестратор уже выполняет работу.");
        try
        {
            EngineeringDocumentApply reservation;
            lock (_control)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается.");
                if (!gateway.Enabled) throw new OfficeApiException(409, "Документационный инженерный режим отключён.");
                reservation = _store.ReserveEngineeringDocumentApply(taskId, expectedWorkspaceId, runId, expectedProposalSha256, project);
            }
            if (!reservation.Reserved) return reservation.View;
            // A separate durable reservation precedes the only allowed filesystem operation.
            // No provider invocation, general patch, shell, tests, commit or push is dispatched here.
            EngineeringDocumentWriteResult written;
            await NotifyAsync();
            try
            {
                var task = _store.GetEngineeringTask(taskId);
                written = await gateway.WriteDocumentAsync(project, task,
                    reservation.Content ?? throw new InvalidOperationException("Missing proposal content."),
                    expectedProposalSha256, _lifetime.ApplicationStopping);
            }
            catch (Exception) { written = new(false, null, "verification_failed"); }
            var finished = _store.FinishEngineeringDocumentApply(taskId, expectedWorkspaceId, runId,
                expectedProposalSha256, written.Success, written.Sha256);
            await NotifyAsync();
            return finished;
        }
        finally { _dispatch.Release(); }
    }

    public Task<RuntimeRunView?> ProductEmployeeStepAsync(string? workItemId, string runtimeId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workItemId)) throw new OfficeApiException(400, "Укажите конкретный workItemId.");
        if (runtimeId is not (RuntimeBindings.KittyCodex or RuntimeBindings.SamClaude or RuntimeBindings.VictorCodex or RuntimeBindings.FoxyClaude or RuntimeBindings.LuisCodex or RuntimeBindings.SquirryCodex) || LiveAdapter(runtimeId) is null)
            throw new OfficeApiException(409, "Закреплённый runtime сотрудника недоступен.");
        return RunOneAsync(workItemId, false, cancellationToken, runtimeId);
    }

    public async Task<OwnerChatTurnView> ChatAsync(string agentId, OwnerChatRequest request, CancellationToken cancellationToken)
    {
        var expectedRuntime = RuntimeBindings.RuntimeIdForEmployee(agentId);
        if (expectedRuntime is null || LiveAdapter(expectedRuntime) is null)
            throw new OfficeApiException(409, "У сотрудника пока нет доступного реального AI.");
        var id = OfficeStore.NormalizeOwnerChatId(request.ClientTurnId);
        cancellationToken.ThrowIfCancellationRequested();
        // Once sent, an explicit message survives a tab reload. App shutdown and normal deadline still cancel execution.
        await RunOneAsync(null, false, CancellationToken.None, expectedRuntime, request, agentId);
        return _store.OwnerChatTurn(agentId, id);
    }

    public TeamWorkCapability TeamCapability()
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy);
            if (_claudeAdapter is null || _codexAdapter is null)
                return new(false, "Для совместной работы нужны настроенные Claude Code и Codex CLI.", busy);
            if (!_store.TeamBindingsReady())
                return new(false, "Стив и Анна должны быть привязаны к своим реальным AI.", busy);
            return new(true, null, busy);
        }
    }

    public TeamWorkCapability ProductCapability()
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис останавливается.", busy);
            if (_kittyCodexAdapter is null || _samClaudeAdapter is null)
                return new(false, "Нужны отдельные настроенные AI-сессии Китти (Codex) и Сэма (Claude Code).", busy);
            if (!_store.ProductBindingsReady())
                return new(false, "Активируйте постоянные привязки Китти и Сэма в профилях сотрудников.", busy);
            return new(true, null, busy);
        }
    }

    public async Task<TeamProductReviewView> ProductWorkAsync(string teamWorkId, CancellationToken cancellationToken)
    {
        var existing = _store.ExistingProductWork(teamWorkId);
        if (existing is not null) return existing;
        if (!await _dispatch.WaitAsync(0, cancellationToken))
        {
            existing = _store.ExistingProductWork(teamWorkId);
            if (existing is not null) return existing;
            throw new OfficeApiException(409, "Оркестратор уже выполняет работу.");
        }
        try
        {
            ProductWorkStart started;
            lock (_control)
            {
                existing = _store.ExistingProductWork(teamWorkId);
                if (existing is not null) return existing;
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается.");
                if (_kittyCodexAdapter is null || _samClaudeAdapter is null || !_store.ProductBindingsReady())
                    throw new OfficeApiException(409, "Китти и Сэм должны быть подключены к своим независимым реальным AI.");
                started = _store.StartProductWork(teamWorkId);
            }
            if (!started.Created) return started.Workflow;
            var work = started.Workflow;
            ClaimedRun? claim = null;
            try
            {
                await NotifyAsync();
                // At most one PO call and, only if its persisted valid decision is approve, one PM call.
                for (var stage = 1; stage <= 2; stage++)
                {
                    if (_lifetime.ApplicationStopping.IsCancellationRequested)
                    {
                        work = _store.BlockProductWork(teamWorkId, "interrupted");
                        await NotifyAsync();
                        return work;
                    }
                    var expectedStatus = stage == 1 ? "running_po" : "running_pm";
                    if (work.Status != expectedStatus) return work;
                    var expectedRuntime = stage == 1 ? RuntimeBindings.KittyCodex : RuntimeBindings.SamClaude;
                    claim = _store.ClaimProductStage(teamWorkId, stage);
                    if (claim.Run.RuntimeId != expectedRuntime || claim.Run.AgentId != RuntimeBindings.Employee(expectedRuntime) ||
                        claim.Request.Agent.RuntimeId != expectedRuntime || claim.Request.Agent.Id != claim.Run.AgentId ||
                        claim.Request.RunId != claim.Run.Id || !claim.Request.IsConsultation || claim.Request.IsProductPlanning != (stage == 2))
                        throw new InvalidOperationException("Unexpected product runtime.");
                    var finished = await ExecuteClaimedAsync(claim, CancellationToken.None);
                    work = _store.AdvanceProductWork(teamWorkId, stage, finished);
                    claim = null;
                    await NotifyAsync();
                    if (work.Status is not ("running_po" or "running_pm")) return work;
                }
                work = _store.BlockProductWork(teamWorkId, "failed");
                await NotifyAsync();
                return work;
            }
            catch (Exception)
            {
                _logger.LogWarning("Accepted product workflow could not advance; stopping without retry.");
                if (claim is not null)
                {
                    try { _store.CancelRun(claim.Run.Id); }
                    catch (Exception) { _logger.LogWarning("Product run cancellation failed; SQLite recovery is required."); }
                }
                work = _store.BlockProductWork(teamWorkId,
                    _lifetime.ApplicationStopping.IsCancellationRequested ? "interrupted" : "failed");
                await NotifyAsync();
                return work;
            }
        }
        finally { _dispatch.Release(); }
    }

    public TeamWorkCapability RevisionCapability()
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис перезапускается.", busy);
            if (_claudeAdapter is null || _kittyCodexAdapter is null || _samClaudeAdapter is null)
                return new(false, "Нужны настроенные AI Стива, Китти и Сэма.", busy);
            if (!_store.RevisionBindingsReady())
                return new(false, "Проверьте постоянные привязки AI Стива, Китти и Сэма.", busy);
            return new(true, null, busy);
        }
    }

    public async Task<TeamProductReviewView> ProductRevisionAsync(string teamWorkId, ProductRevisionRequest request,
        CancellationToken cancellationToken)
    {
        var existing = _store.ExistingProductRevision(teamWorkId, request);
        if (existing is not null) return existing;
        if (!await _dispatch.WaitAsync(0, cancellationToken))
        {
            existing = _store.ExistingProductRevision(teamWorkId, request);
            if (existing is not null) return existing;
            throw new OfficeApiException(409, "Другая работа уже выполняется.");
        }
        try
        {
            ProductWorkStart started;
            lock (_control)
            {
                existing = _store.ExistingProductRevision(teamWorkId, request);
                if (existing is not null) return existing;
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис перезапускается.");
                if (_claudeAdapter is null || _kittyCodexAdapter is null || _samClaudeAdapter is null || !_store.RevisionBindingsReady())
                    throw new OfficeApiException(409, "Нужны постоянные AI Стива, Китти и Сэма.");
                started = _store.StartProductRevision(teamWorkId, request);
            }
            if (!started.Created) return started.Workflow;
            var work = started.Workflow;
            var revisionId = work.RevisionId ?? throw new InvalidOperationException("Missing revision reservation.");
            ClaimedRun? claim = null;
            try
            {
                await NotifyAsync();
                // One explicit request authorizes at most three calls: Steve -> Kitty -> Sam.
                // A rejected or invalid review terminates this round; no automatic loop or retry.
                for (var stage = 1; stage <= 3; stage++)
                {
                    if (_lifetime.ApplicationStopping.IsCancellationRequested)
                    {
                        work = _store.BlockProductRevision(teamWorkId, revisionId, "interrupted");
                        await NotifyAsync();
                        return work;
                    }
                    var expectedStatus = stage switch { 1 => "running_revision", 2 => "running_po", _ => "running_pm" };
                    if (work.Status != expectedStatus || work.RevisionId != revisionId)
                        throw new InvalidOperationException("Unexpected product revision stage.");
                    var expectedRuntime = stage switch { 1 => RuntimeBindings.Claude, 2 => RuntimeBindings.KittyCodex, _ => RuntimeBindings.SamClaude };
                    claim = _store.ClaimProductRevisionStage(teamWorkId, revisionId, stage);
                    if (claim.Run.RuntimeId != expectedRuntime || claim.Run.AgentId != RuntimeBindings.Employee(expectedRuntime) ||
                        claim.Request.Agent.RuntimeId != expectedRuntime || claim.Request.Agent.Id != claim.Run.AgentId ||
                        claim.Request.RunId != claim.Run.Id || !claim.Request.IsConsultation || claim.Request.IsProductPlanning != (stage == 3))
                        throw new InvalidOperationException("Unexpected product revision runtime.");
                    var finished = await ExecuteClaimedAsync(claim, CancellationToken.None);
                    work = _store.AdvanceProductRevision(teamWorkId, revisionId, stage, finished);
                    claim = null;
                    await NotifyAsync();
                    if (work.Status is not ("running_revision" or "running_po" or "running_pm")) return work;
                }
                work = _store.BlockProductRevision(teamWorkId, revisionId, "failed");
                await NotifyAsync();
                return work;
            }
            catch (Exception)
            {
                _logger.LogWarning("Accepted product revision could not advance; stopping without retry.");
                if (claim is not null)
                {
                    try { _store.CancelRun(claim.Run.Id); }
                    catch (Exception) { _logger.LogWarning("Revision run cancellation failed; SQLite recovery is required."); }
                }
                work = _store.BlockProductRevision(teamWorkId, revisionId,
                    _lifetime.ApplicationStopping.IsCancellationRequested ? "interrupted" : "failed");
                await NotifyAsync();
                return work;
            }
        }
        finally { _dispatch.Release(); }
    }

    public TeamWorkCapability PmRecoveryCapability()
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис перезапускается.", busy);
            if (_samClaudeAdapter is not ClaudeCodeRuntimeAdapter)
                return new(false, "Недоступен настроенный локальный адаптер Сэма.", busy);
            return new(true, null, busy);
        }
    }

    public async Task<TeamProductReviewView> RecoverPmAsync(string teamWorkId, int expectedRound, CancellationToken cancellationToken)
    {
        // This operation never dispatches any provider, including on missing/tampered evidence.
        if (!await _dispatch.WaitAsync(0, cancellationToken))
            throw new OfficeApiException(409, "Другая работа уже выполняется.");
        try
        {
            PmRecoveryPreparation prepared;
            lock (_control)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис перезапускается.");
                prepared = _store.PreparePmRecovery(teamWorkId, expectedRound);
            }
            if (prepared.Run is null) return prepared.Workflow; // idempotent committed recovery
            var run = prepared.Run;
            if (_samClaudeAdapter is not ClaudeCodeRuntimeAdapter sam || run.AgentId != RuntimeBindings.SamEmployee ||
                run.RuntimeId != RuntimeBindings.SamClaude || run.Status != "succeeded")
                throw new OfficeApiException(409, "Не подтверждены закреплённый адаптер Сэма и завершённый запуск.");
            var recovered = sam.RecoverProductOutput(run);
            if (recovered is null)
                throw new OfficeApiException(409, "Полный ответ Сэма не удалось однозначно подтвердить в его локальной сессии. Задачи не созданы, AI не вызывался.");
            cancellationToken.ThrowIfCancellationRequested();
            var result = _store.RecoverPmResult(teamWorkId, expectedRound, run.Id, recovered);
            await NotifyAsync();
            return result;
        }
        finally { _dispatch.Release(); }
    }

    public async Task<TeamWorkView> TeamWorkAsync(TeamWorkRequest request, CancellationToken cancellationToken)
    {
        // An idempotent replay is read-only, even when another task is running
        // or a previously configured provider is no longer available.
        var existing = _store.ExistingTeamWork(request);
        if (existing is not null) return existing;
        if (!await _dispatch.WaitAsync(0, cancellationToken))
        {
            // The first request may have committed its reservation between our read and the gate.
            existing = _store.ExistingTeamWork(request);
            if (existing is not null) return existing;
            throw new OfficeApiException(409, "Оркестратор уже выполняет работу.");
        }
        try
        {
            TeamWorkStart started;
            lock (_control)
            {
                // Once committed, the explicitly accepted conversation survives a tab reload.
                // Neither demo polling nor a browser request may restart or dispatch it.
                existing = _store.ExistingTeamWork(request);
                if (existing is not null) return existing;
                cancellationToken.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис останавливается.");
                if (_claudeAdapter is null || _codexAdapter is null || !_store.TeamBindingsReady())
                    throw new OfficeApiException(409, "Совместная работа требует реальных привязок Стива (Claude Code) и Анны (Codex CLI).");
                started = _store.StartTeamWork(request);
            }
            if (!started.Created) return started.Workflow;

            var work = started.Workflow;
            ClaimedRun? claim = null;
            try
            {
                await NotifyAsync();
                // Fixed, finite route; an adapter's text cannot change the recipient,
                // authorize commands, continue a workflow or trigger another provider call.
                for (var stage = 1; stage <= 3; stage++)
                {
                    if (_lifetime.ApplicationStopping.IsCancellationRequested)
                    {
                        work = _store.BlockTeamWork(work.Id, "interrupted");
                        await NotifyAsync();
                        return work;
                    }
                    if (work.Status != "running" || work.Stage != stage)
                        throw new InvalidOperationException("Unexpected team stage.");
                    var expectedRuntime = stage == 2 ? RuntimeBindings.Codex : RuntimeBindings.Claude;
                    claim = _store.ClaimTeamWorkStage(work.Id, stage);
                    if (claim.Run.RuntimeId != expectedRuntime || claim.Run.AgentId != RuntimeBindings.Employee(expectedRuntime) ||
                        claim.Request.Agent.RuntimeId != expectedRuntime || claim.Request.Agent.Id != claim.Run.AgentId ||
                        claim.Request.RunId != claim.Run.Id || !claim.Request.IsConsultation)
                        throw new InvalidOperationException("Unexpected team runtime.");

                    var finished = await ExecuteClaimedAsync(claim, CancellationToken.None);
                    work = _store.AdvanceTeamWork(work.Id, stage, finished);
                    claim = null;
                    await NotifyAsync();
                    if (work.Status != "running") return work;
                }
                // The third execution must have completed or blocked the workflow.
                work = _store.BlockTeamWork(work.Id, "failed");
                await NotifyAsync();
                return work;
            }
            catch (Exception)
            {
                // Persistence/control errors after acceptance must not leave a replayable
                // workflow. Do not persist an exception, model transcript or system path.
                _logger.LogWarning("Accepted team conversation could not advance; stopping it without retry.");
                if (claim is not null)
                {
                    try { _store.CancelRun(claim.Run.Id); }
                    catch (Exception) { _logger.LogWarning("Team run cancellation failed; SQLite recovery is required."); }
                }
                work = _store.BlockTeamWork(work.Id,
                    _lifetime.ApplicationStopping.IsCancellationRequested ? "interrupted" : "failed");
                await NotifyAsync();
                return work;
            }
        }
        finally { _dispatch.Release(); }
    }

    private async Task<RuntimeRunView?> RunOneAsync(string? workItemId, bool automatic, CancellationToken cancellationToken, string expectedRuntime,
        OwnerChatRequest? ownerChat = null, string? chatAgentId = null)
    {
        var live = RuntimeBindings.IsLive(expectedRuntime);
        if (automatic && live) throw new InvalidOperationException("Live runtime cannot be automatically scheduled.");
        if (!await _dispatch.WaitAsync(0, cancellationToken))
        {
            if (automatic) return null;
            throw new OfficeApiException(409, "Оркестратор уже выполняет один запуск.");
        }
        try
        {
            ClaimedRun? claim;
            // Stop and new automatic claims have a defined ordering. No lock spans provider execution.
            lock (_control)
            {
                if (_draining)
                {
                    if (automatic) return null;
                    throw new OfficeApiException(409, "Office restart in progress.");
                }
                if (automatic && !_enabled) return null;
                cancellationToken.ThrowIfCancellationRequested();
                if (ownerChat is not null)
                {
                    var chat = _store.CreateOwnerChat(chatAgentId!, ownerChat, expectedRuntime);
                    if (!chat.Created) return null;
                    workItemId = chat.WorkItemId;
                }
                claim = _store.ClaimRun(workItemId, expectedRuntime, ownerChat is not null);
            }
            if (claim is null) return null;
            return RuntimeBindings.PublicRun(await ExecuteClaimedAsync(claim, cancellationToken));
        }
        finally { _dispatch.Release(); }
    }

    // A caller has already acquired the dispatch gate, committed the lease, and
    // checked the fixed runtime. Both individual and team runs use this exact path.
    internal static int ExecutionDeadlineSeconds(ClaimedRun claim, IAgentExecutionAdapter? adapter)
    {
        if (!RuntimeBindings.IsLive(claim.Run.RuntimeId)) return 5;
        if (claim.Request.Backlog is not null || claim.Request.Acceptance is not null)
            return CodeProposalProtocol.ModelSeconds + EngineeringPrReviewTiming.OuterGraceSeconds;
        if (claim.Request.CodeQa is not null && adapter is CodexCliRuntimeAdapter luis && luis.Id == RuntimeBindings.LuisCodex)
            return luis.ExecutionTimeoutSeconds(claim.Request) + EngineeringPrReviewTiming.OuterGraceSeconds;
        if (claim.Run.RuntimeId == RuntimeBindings.VictorCodex && claim.Run.AgentId == RuntimeBindings.VictorEmployee &&
            adapter is CodexCliRuntimeAdapter codex && adapter.Id == RuntimeBindings.VictorCodex)
            return codex.ExecutionTimeoutSeconds(claim.Request) + EngineeringPrReviewTiming.OuterGraceSeconds;
        if ((claim.Run.RuntimeId == RuntimeBindings.Claude && claim.Run.AgentId == RuntimeBindings.ClaudeEmployee ||
             claim.Run.RuntimeId == RuntimeBindings.FoxyClaude && claim.Run.AgentId == RuntimeBindings.FoxyEmployee) &&
            adapter is ClaudeCodeRuntimeAdapter claude && claude.Id == claim.Run.RuntimeId)
            return claude.ExecutionTimeoutSeconds(claim.Request) + EngineeringPrReviewTiming.OuterGraceSeconds;
        return EngineeringPrReviewTiming.LegacyModelSeconds + EngineeringPrReviewTiming.OuterGraceSeconds;
    }

    private async Task<RuntimeRunView> ExecuteClaimedAsync(ClaimedRun claim, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? verifyBeforeCompletion = null)
    {
        var expectedRuntime = claim.Run.RuntimeId;
        var live = RuntimeBindings.IsLive(expectedRuntime);
        await NotifyAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.ApplicationStopping);
        var adapter = live ? LiveAdapter(expectedRuntime) : _demoAdapters.GetValueOrDefault(claim.Run.RuntimeId);
        var outerSeconds = ExecutionDeadlineSeconds(claim, adapter);
        cancellation.CancelAfter(TimeSpan.FromSeconds(outerSeconds));
        AgentExecutionResult result;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (adapter is null)
                result = new("unavailable", "Для закреплённого исполнителя нет доступного адаптера. Требуется явная передача или повтор.");
            // Live adapters are cancellation-aware and complete child cleanup before releasing this gate.
            else if (live) result = await adapter.ExecuteAsync(claim.Request, cancellation.Token);
            else result = await adapter.ExecuteAsync(claim.Request, cancellation.Token).WaitAsync(cancellation.Token);

            if (cancellationToken.IsCancellationRequested || _lifetime.ApplicationStopping.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            if (cancellation.IsCancellationRequested)
                throw new OperationCanceledException(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _lifetime.ApplicationStopping.IsCancellationRequested)
        {
            var interrupted = _store.CancelRun(claim.Run.Id);
            await NotifyAsync();
            return interrupted;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            result = new("timeout", live ? $"{RuntimeBindings.Label(expectedRuntime)} превысил лимит исполнения: {outerSeconds} секунд. Исход внешнего запуска неизвестен."
                : "Демо-адаптер превысил лимит исполнения: пять секунд.");
        }
        catch (Exception)
        {
            // Provider exception details may contain sensitive request data; never persist them in public logs.
            result = new("failed", live ? $"{RuntimeBindings.Label(expectedRuntime)} не смог вернуть корректный результат. Повтор только явно."
                : "Демо-адаптер не смог вернуть корректный результат.");
        }
        if (result.Outcome == "succeeded" && verifyBeforeCompletion is not null)
        {
            // A verified proposal can become stale while the reviewer is answering. Preserve
            // provider-reported usage, but never accept a positive verdict on changed bytes.
            var verified = false;
            try
            {
                using var fence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.ApplicationStopping);
                fence.CancelAfter(TimeSpan.FromSeconds(claim.Request.Acceptance is not null || claim.Request.CodeQa is not null || claim.Request.EngineeringPrReview?.IsCodeReview == true || claim.Request.EngineeringCodeContext is not null
                    ? 60 : EngineeringPrReviewTiming.VerificationSeconds));
                verified = await verifyBeforeCompletion(fence.Token);
            }
            catch { /* No approval on an uncertain final filesystem observation. */ }
            if (!verified) result = new("failed", "Проверяемый файл изменился или финальная проверка не пройдена. Автоматического повтора нет.",
                result.SessionRef, Usage: result.Usage);
        }
        var finished = _store.CompleteRun(claim.Run.Id, result);
        await NotifyAsync();
        return finished;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_enabled) await RunOneAsync(null, true, stoppingToken, RuntimeBindings.Demo);
                await Task.Delay(250, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // Unexpected persistence/control faults stop automatic scheduling; the lease remains recoverable.
                lock (_control) _enabled = false;
                _logger.LogWarning(error, "Automatic demo dispatcher stopped; inspect the local queue and restart explicitly.");
            }
        }
    }

    private async Task NotifyAsync()
    {
        try { await _hub.Clients.All.SendAsync("office.changed").WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception) { _logger.LogWarning("Office notification failed; SQLite remains authoritative."); }
    }
}
