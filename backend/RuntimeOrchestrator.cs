using Microsoft.AspNetCore.SignalR;

namespace VirtualOffice.Api;

/// <summary>Opt-in local demo dispatcher and explicit single Claude Code invocation. Results are text, never commands.</summary>
public sealed class RuntimeOrchestrator : BackgroundService
{
    private readonly OfficeStore _store;
    private readonly IHubContext<OfficeHub> _hub;
    private readonly ILogger<RuntimeOrchestrator> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Dictionary<string, IAgentExecutionAdapter> _demoAdapters;
    private readonly IAgentExecutionAdapter? _claudeAdapter;
    private readonly IAgentExecutionAdapter? _codexAdapter;
    private readonly SemaphoreSlim _dispatch = new(1, 1);
    private readonly object _control = new();
    private volatile bool _enabled;
    private bool _draining;

    public RuntimeOrchestrator(OfficeStore store, IEnumerable<IAgentExecutionAdapter> adapters, ClaudeRuntimeCapability claude, CodexRuntimeCapability codex,
        IHubContext<OfficeHub> hub, ILogger<RuntimeOrchestrator> logger, IHostApplicationLifetime lifetime)
    {
        _store = store;
        _hub = hub;
        _logger = logger;
        _lifetime = lifetime;
        _demoAdapters = adapters.Where(adapter => adapter.IsSimulation).ToDictionary(adapter => adapter.Id, StringComparer.Ordinal);
        // Use only this individually configured Claude capability; never silently choose a fallback.
        _claudeAdapter = claude.Adapter is { IsSimulation: false, Id: RuntimeBindings.Claude } ? claude.Adapter : null;
        _codexAdapter = codex.Adapter is { IsSimulation: false, Id: RuntimeBindings.Codex } ? codex.Adapter : null;
    }

    public RuntimeView Snapshot() => new(_enabled, "demo", _store.RuntimeRuns(),
        [.. _demoAdapters.Values.Select(adapter => new RuntimeProviderView(adapter.Id, adapter.Provider, true, true)),
         new RuntimeProviderView(RuntimeBindings.Claude, RuntimeBindings.ClaudeProvider, false, _claudeAdapter is not null),
         new RuntimeProviderView(RuntimeBindings.Codex, RuntimeBindings.CodexProvider, false, _codexAdapter is not null),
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

    public async Task<OwnerChatTurnView> ChatAsync(string agentId, OwnerChatRequest request, CancellationToken cancellationToken)
    {
        var expectedRuntime = agentId switch
        {
            RuntimeBindings.ClaudeEmployee when _claudeAdapter is not null => RuntimeBindings.Claude,
            RuntimeBindings.CodexEmployee when _codexAdapter is not null => RuntimeBindings.Codex,
            _ => throw new OfficeApiException(409, "У сотрудника пока нет доступного реального AI.")
        };
        var id = OfficeStore.NormalizeOwnerChatId(request.ClientTurnId);
        cancellationToken.ThrowIfCancellationRequested();
        // Once sent, an explicit message survives a tab reload. App shutdown and normal deadline still cancel execution.
        await RunOneAsync(null, false, CancellationToken.None, expectedRuntime, request, agentId);
        return _store.OwnerChatTurn(agentId, id);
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
            await NotifyAsync();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.ApplicationStopping);
            cancellation.CancelAfter(TimeSpan.FromSeconds(live ? 90 : 5));
            AgentExecutionResult result;
            try
            {
                var adapter = expectedRuntime switch { RuntimeBindings.Claude => _claudeAdapter, RuntimeBindings.Codex => _codexAdapter, _ => _demoAdapters.GetValueOrDefault(claim.Run.RuntimeId) };
                if (adapter is null)
                    result = new("unavailable", "Для закреплённого исполнителя нет доступного адаптера. Требуется явная передача или повтор.");
                // Claude's cancellation-aware adapter kills the child and completes cleanup before releasing this gate.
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
                return RuntimeBindings.PublicRun(interrupted);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                result = new("timeout", live ? $"{RuntimeBindings.Label(expectedRuntime)} превысил лимит исполнения: 90 секунд. Исход внешнего запуска неизвестен."
                    : "Демо-адаптер превысил лимит исполнения: пять секунд.");
            }
            catch (Exception)
            {
                // Provider exception details may contain sensitive request data; never persist them in public logs.
                result = new("failed", live ? $"{RuntimeBindings.Label(expectedRuntime)} не смог вернуть корректный результат. Повтор только явно."
                    : "Демо-адаптер не смог вернуть корректный результат.");
            }
            var finished = _store.CompleteRun(claim.Run.Id, result);
            await NotifyAsync();
            return RuntimeBindings.PublicRun(finished);
        }
        finally { _dispatch.Release(); }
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
