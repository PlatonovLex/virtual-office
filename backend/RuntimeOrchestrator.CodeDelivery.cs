using System.Globalization;

namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    internal TeamWorkCapability CodePublicationCapability(EngineeringCodeGateway gateway, GitHubPullRequestGateway github)
    {
        var cap = EngineeringCodeCapability(gateway);
        if (!cap.Available) return cap;
        if (!gateway.PublicationEnabled) return new(false, "Публикация исходников отключена в настройках проекта.", cap.Busy);
        if (!github.Available) return new(false, "Не настроена публикация через GitHub CLI.", cap.Busy);
        return cap;
    }

    internal async Task<EngineeringCodeView> RecoverCodeAsync(string taskId, string workspaceId, string runId,
        EngineeringProject project, EngineeringCodeGateway gateway, string? configDirectory, CancellationToken ct)
    {
        if (!await _dispatch.WaitAsync(0, ct)) throw new OfficeApiException(409, "Офис занят.");
        try
        {
            var cap = EngineeringCodeCapability(gateway);
            if (!cap.Available || string.IsNullOrWhiteSpace(configDirectory))
                throw new OfficeApiException(409, cap.Reason ?? "Не настроен каталог Фокси.");
            var input = _store.ReadRecoveryInput(project, taskId, workspaceId, runId);
            if (input.Code.Recovered) return input.Code;
            var run = input.Run;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.ApplicationStopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var result = await ClaudeCodeProposalRecovery.ReadAsync(configDirectory, run.SessionRef!, taskId,
                input.Task.Title, input.Task.Description, input.Code.Baselines,
                DateTimeOffset.Parse(run.CreatedAt, CultureInfo.InvariantCulture),
                DateTimeOffset.Parse(run.FinishedAt!, CultureInfo.InvariantCulture), timeout.Token);
            if (result is null)
                throw new OfficeApiException(409, "Единственный ответ Фокси для этого задания и снимка кода не подтверждён.");
            var check = await gateway.RecheckAsync(project, _store.GetEngineeringTask(taskId), input.Code.Baselines, timeout.Token);
            if (!check.Success || check.Files is null || !check.Files.SequenceEqual(input.Code.Baselines))
                throw new OfficeApiException(409, $"Рабочая копия не подтверждена ({check.Error ?? "scope_changed"}).");
            timeout.Token.ThrowIfCancellationRequested();
            var restored = _store.SaveRecoveredCode(project, input, result);
            await NotifyAsync();
            return restored;
        }
        finally { _dispatch.Release(); }
    }

    internal async Task<EngineeringCodeView> PublishCodeAsync(string taskId, string workspaceId, string runId, string digest,
        EngineeringProject project, EngineeringCodeGateway gateway, GitHubPullRequestGateway github, CancellationToken ct, bool withReview = false, bool automatic = false)
    {
        if (!await _dispatch.WaitAsync(0, ct)) throw new OfficeApiException(409, "Офис занят.");
        try
        {
            var cap = CodePublicationCapability(gateway, github);
            if (!cap.Available) throw new OfficeApiException(409, cap.Reason!);
            var task = _store.GetEngineeringTask(taskId);
            var current = _store.GetEngineeringCode(taskId);
            if (current is not { Status:"applied" } || current.RunId != runId || current.WorkspaceId != workspaceId ||
                current.ProposalSha256 != digest || task.WorkspaceId != workspaceId || task.BaseCommit?.Length != 40)
                throw new OfficeApiException(409, "Не подтверждено применение указанного предложения.");
            if (current.Publication is not null) return current;
            if (task.TaskStatus != "in_progress") throw new OfficeApiException(409, "Задача уже вышла из разработки.");
            var preflight = await github.PreflightAsync(project, ct);
            if (!preflight.Success) throw new OfficeApiException(409, $"Не подтверждён доступ к GitHub ({preflight.Error}). Запись не начата.");
            EngineeringCodeView code;
            lock (_control)
            {
                ct.ThrowIfCancellationRequested();
                if (_draining || _lifetime.ApplicationStopping.IsCancellationRequested) throw new OfficeApiException(409, "Офис перезапускается.");
                code = _store.ReserveCodePublication(project, taskId, workspaceId, runId, digest);
            }
            if (code.Publication is not null) return code;
            // After reservation a client disconnect cannot cancel or redispatch external writes.
            var stop = _lifetime.ApplicationStopping;
            static EngineeringPullRequestResult Failed(string? error) => new(false, null, null, error);
            async Task<EngineeringPullRequestResult> Deliver()
            {
                var commit = await gateway.CommitAsync(project, task, code, stop);
                if (!commit.Success || commit.CommitSha is null) return Failed(commit.Error);
                code = _store.RecordCodeCommit(project, code, commit.CommitSha);
                var pushed = await gateway.PushAsync(project, task, code, commit.CommitSha, stop);
                if (!pushed.Success || pushed.CommitSha != commit.CommitSha) return Failed(pushed.Error);
                var pr = await github.CreateOrFindCodeAsync(project, task, commit.CommitSha, stop);
                if (!pr.Success) return pr;
                var checkedPr = await github.CheckCodePullRequestAsync(project, task, commit.CommitSha, stop);
                return checkedPr.Success && checkedPr.Number == pr.Number && checkedPr.Url == pr.Url
                    ? checkedPr : Failed("github_pr_verification_failed");
            }
            EngineeringPullRequestResult result;
            try { result = await Deliver(); }
            catch (Exception) { result = Failed("code_publication_uncertain"); }
            var saved = _store.FinishCodePublication(project, code, result, withReview, automatic);
            await NotifyAsync();
            return saved;
        }
        finally { _dispatch.Release(); }
    }
}
