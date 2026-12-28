namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    public TeamWorkCapability EngineeringCodeCapability(EngineeringCodeGateway gateway)
    {
        var busy = _dispatch.CurrentCount == 0;
        lock (_control)
        {
            if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                return new(false, "Офис перезапускается.", busy);
            if (!gateway.Enabled)
                return new(false, "Работа с исходным кодом ещё не включена в конфигурации инженерного проекта.", busy);
            if (!EngineeringPeerRuntimeReady())
                return new(false, "Не готовы постоянные AI-привязки обоих разработчиков.", busy);
            return new(true, null, busy, true);
        }
    }

    internal async Task<EngineeringCodeView> ProposeEngineeringCodeAsync(string taskId, string clientId,
        string expectedWorkspaceId, string[] paths, EngineeringProject project, EngineeringCodeGateway gateway,
        CancellationToken ct)
    {
        var existing = _store.ExistingEngineeringCode(taskId, clientId, expectedWorkspaceId, paths);
        if (existing is not null) return existing;
        if (!await _dispatch.WaitAsync(0, ct))
        {
            existing = _store.ExistingEngineeringCode(taskId, clientId, expectedWorkspaceId, paths);
            return existing ?? throw new OfficeApiException(409, "Исполнитель занят; запрос AI не отправлен.");
        }
        try
        {
            existing = _store.ExistingEngineeringCode(taskId, clientId, expectedWorkspaceId, paths);
            if (existing is not null) return existing;
            var capacity = EngineeringCodeCapability(gateway);
            if (!capacity.Available) throw new OfficeApiException(409, capacity.Reason!);
            var task = _store.GetEngineeringTask(taskId);
            if (task.ProjectId != project.Id || task.WorkspaceId != expectedWorkspaceId || task.WorkspaceState != "ready" ||
                task.AssigneeId != task.WorkspaceAssigneeId || task.AssigneeId is not (RuntimeBindings.VictorEmployee or RuntimeBindings.FoxyEmployee))
                throw new OfficeApiException(409, "Нужна готовая отдельная рабочая копия назначенного разработчика.");
            var baseline = await gateway.CheckAsync(project, task, paths, ct);
            if (!baseline.Success || baseline.Files is null)
                throw new OfficeApiException(409, $"Не пройдена проверка области изменений ({baseline.Error ?? "unknown"}). AI не запускался.");
            ct.ThrowIfCancellationRequested();
            EngineeringCodeStart started;
            lock (_control)
            {
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested)
                    throw new OfficeApiException(409, "Офис перезапускается.");
                started = _store.StartEngineeringCode(taskId, clientId, expectedWorkspaceId, project, baseline.Files);
            }
            if (started.Claim is null) return started.View;
            try
            {
                await ExecuteClaimedAsync(started.Claim, CancellationToken.None, async token =>
                {
                    var latest = await gateway.CheckAsync(project, _store.GetEngineeringTask(taskId), paths, token);
                    return latest.Success && latest.Files is not null && latest.Files.SequenceEqual(baseline.Files);
                });
            }
            catch
            {
                try { _store.CancelRun(started.Claim.Run.Id); } catch { /* preserve original exception */ }
                throw;
            }
            return _store.GetEngineeringCode(taskId) ?? throw new InvalidOperationException("Code proposal missing after run.");
        }
        finally { _dispatch.Release(); }
    }

    internal async Task<EngineeringCodeView> ApplyEngineeringCodeAsync(string taskId, string workspaceId,
        string runId, string proposalSha, EngineeringProject project, EngineeringCodeGateway gateway, CancellationToken ct)
    {
        if (!await _dispatch.WaitAsync(0, ct))
            throw new OfficeApiException(409, "Исполнитель занят; файлы не изменены.");
        try
        {
            EngineeringCodeApply reservation;
            lock (_control)
            {
                ct.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested || !gateway.Enabled)
                    throw new OfficeApiException(409, "Применение исходного кода сейчас недоступно.");
                reservation = _store.ReserveEngineeringCodeApply(taskId, workspaceId, runId, proposalSha, project);
            }
            if (!reservation.Reserved) return reservation.View;
            await NotifyAsync();
            EngineeringCodeApplyResult written;
            try
            {
                var task = _store.GetEngineeringTask(taskId);
                written = await gateway.ApplyAsync(project, task, reservation.Baselines!, reservation.Changes!, _lifetime.ApplicationStopping);
            }
            catch (Exception) { written = new(false, "verification_failed"); }
            var finished = _store.FinishEngineeringCodeApply(taskId, workspaceId, runId, proposalSha, written.Success, written.Error);
            await NotifyAsync();
            return finished;
        }
        finally { _dispatch.Release(); }
    }
}
