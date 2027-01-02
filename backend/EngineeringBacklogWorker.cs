namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    internal bool AnalystAvailable => _squirryCodexAdapter is CodexCliRuntimeAdapter;

    internal async Task PlanBacklogAsync(BacklogCycle cycle,EngineeringProject project,CancellationToken stop)
    {
        if (!await _dispatch.WaitAsync(0,stop)) return;
        try
        {
            ClaimedRun? claim;
            lock (_control)
            {
                if (_draining || stop.IsCancellationRequested) return;
                claim=_store.ClaimBacklog(cycle);
            }
            // A saved lease is never reissued. After a crash consume only its durable result.
            if (claim is not null)
            {
                try { await ExecuteClaimedAsync(claim,CancellationToken.None); }
                catch { _store.CancelRun(claim.Run.Id); throw; }
            }
            _store.FinishBacklogPlan(cycle with {SourceContext=null},project);
            await NotifyAsync();
        }
        finally { _dispatch.Release(); }
    }
}

// The existing review worker owns review, corrections, QA, acceptance and the single
// merge reservation. This supervisor can repair pre-call waits, never override a verdict.
internal sealed class EngineeringBacklogWorker(IServiceProvider services,RuntimeOrchestrator runtime,
    OfficeStore store,ILogger<EngineeringBacklogWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Only a previously authorized, still untouched cycle is eligible for this upgrade.
        // Allow the managed host to complete readiness checks before resuming delivery.
        if(store.LatestBacklog() is {Phase:"blocked"} previous)
        {
            await Task.Delay(TimeSpan.FromMinutes(1),stop);
            try
            {
                var project=services.GetRequiredService<EngineeringProjectRegistry>().Get("virtual-office");
                if(previous.TaskId is null) store.ReconcileBacklogDecision(previous,project);
                else store.RetryBacklogReview(previous,project);
            }
            catch(Exception e) { logger.LogWarning("Saved backlog decision remains blocked ({Type})",e.GetType().Name); }
        }
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(4));
        var nextScan=DateTimeOffset.MinValue;
        while(await timer.WaitForNextTickAsync(stop))
        {
            try
            {
                if(store.LatestBacklog() is not {Active:true} cycle)
                {
                    if(DateTimeOffset.UtcNow<nextScan) continue;
                    nextScan=DateTimeOffset.UtcNow.AddSeconds(12);
                    if(!store.Pickup().Enabled || !runtime.AnalystAvailable) continue;
                    var cli=services.GetRequiredService<GitHubPullRequestGateway>();
                    if(runtime.CodePublicationCapability(services.GetRequiredService<EngineeringCodeGateway>(),cli)
                        is not {Available:true,Busy:false} || !runtime.CodeQaCapability(cli).Available ||
                        !runtime.AcceptanceCapability(cli).Available ||
                        !services.GetRequiredService<EngineeringWorkspaceProvisioner>().Enabled) continue;
                    var registry=services.GetRequiredService<EngineeringProjectRegistry>();
                    var project=registry.Get("virtual-office");
                    if(store.LatestBacklog() is {} hold && OfficeStore.UnconfirmedPull(hold) &&
                       await runtime.ReconcilePullAsync(hold,project,services.GetRequiredService<EngineeringCodeGateway>(),cli,stop))
                        continue;
                    store.PickupNext(project);
                    continue;
                }
                var elapsed=DateTimeOffset.UtcNow-DateTimeOffset.Parse(cycle.UpdatedAt);
                if(cycle.Retries>0 && elapsed.TotalSeconds<cycle.Retries*15) continue;
                try { await Advance(cycle,stop); }
                catch(OfficeApiException e) when(e.Status==409 && !stop.IsCancellationRequested)
                { Wait(cycle,e.Message); }
                catch(Exception e) when(!stop.IsCancellationRequested)
                {
                    logger.LogWarning("Backlog step failed ({Type})",e.GetType().Name);
                    Block(cycle,"Не удалось подтвердить этап. Стив проверит состояние до дальнейших действий.");
                }
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested) { break; }
            catch(Exception e) { logger.LogWarning("Backlog checkpoint unavailable ({Type})",e.GetType().Name); }
        }
    }

    private void Block(BacklogCycle c,string reason) => store.RecordBacklog(c with {Phase="blocked",Note=reason});

    private void Wait(BacklogCycle c,string reason)
    {
        if(c.Retries>=3) Block(c,reason);
        else store.RecordBacklog(c with {Retries=c.Retries+1,Note="Повторная проверка условий. "+reason});
    }

    private void Progress(BacklogCycle c,string note)
    {
        if(c.Note!=note) store.RecordBacklog(c with {Note=note,Retries=0});
    }

    private async Task Advance(BacklogCycle c,CancellationToken stop)
    {
        var projects=services.GetRequiredService<EngineeringProjectRegistry>();
        var project=projects.Get("virtual-office");
        var gateway=services.GetRequiredService<EngineeringCodeGateway>();
        var github=services.GetRequiredService<GitHubPullRequestGateway>();
        var workspaces=services.GetRequiredService<EngineeringWorkspaceProvisioner>();
        var git=services.GetRequiredService<GitRepositoryGateway>();
        if(c.Phase=="sync")
        {
            if(c.Series is null || c.TaskId is null || c.MergeSha is null) { Block(c,"Нет данных слияния."); return; }
            var delivered=store.GetEngineeringCode(c.TaskId)!;
            var proof=delivered.Qa!.Single(q=>q.Merge?.MergeSha==c.MergeSha);
            if(!await github.MainReadyAsync(c.MergeSha,stop) ||
               !await git.AdvanceMainAsync(project,store.GetEngineeringTask(c.TaskId),delivered,proof,stop))
            { Wait(c,"Не подтверждена синхронизация чистой main с результатом PR."); return; }
            store.RecordBacklog(c with {Phase="assess",BaseSha=c.MergeSha,Retries=0,
                Note=$"PR #{c.PrNumber} в main. Китти сверяет требования исходной задачи."});
            return;
        }
        if(c.Phase is "resolve" or "select" or "analysis" or "plan" or "assess")
        {
            var cap=runtime.CodePublicationCapability(gateway,github);
            if(cap.Busy) return;
            if(!cap.Available || !workspaces.Enabled) { Wait(c,cap.Reason ?? "Нет доступа к рабочим копиям."); return; }
            var source=await services.GetRequiredService<GitRepositoryGateway>().PreflightAsync(project,stop);
            if(source is not {State:"ready",IsClean:true,Branch:"main",RemoteMatches:true} ||
               !(await github.PreflightAsync(project,stop)).Success || !await github.MainReadyAsync(source.Head,stop))
            { Wait(c,"Нужны чистая main на актуальном SHA, защита ветки и доступ к GitHub."); return; }
            if(c.BaseSha is not null && c.BaseSha!=source.Head)
            { Block(c,"База планирования изменилась."); return; }
            var catalog=await git.BacklogSourcesAsync(project,source.Head!,stop);
            if(catalog is null) { Wait(c,"Не подтверждён состав исходников."); return; }
            if(c.BaseSha is null || c.Inventory!=catalog.Value.Inventory)
                c=store.RecordBacklog(c with {BaseSha=source.Head,Inventory=catalog.Value.Inventory,Retries=0});
            var context=catalog.Value.Context;
            if(c.Delivery?.Module is string module)
            {
                if(!catalog.Value.Inventory.Split(',').Contains(module)) { Block(c,"Исходник задания недоступен."); return; }
                if(c.Proof is null || c.Phase=="assess")
                {
                    var facts=c.Delivery.Kind=="policy" ? await github.PolicyProofAsync(c.ParentId!,c.Delivery,stop) :
                        new DeliveryProof($"PR #{c.Delivery.PriorPr} · {c.Delivery.PriorSha} подтверждён. "+
                            "WorkspaceLifecycleContract проверяет резерв, ветку, SHA, восстановление и блокировку.");
                    if(facts is null) { Wait(c,"GitHub не подтвердил старый PR и действующие настройки."); return; }
                    if(c.Proof!=null && c.Proof!=facts) { Block(c,"Условия изменились после анализа."); return; }
                    if(c.Proof is null) c=store.RecordBacklog(c with {Proof=facts,Retries=0});
                }
                var marker=module+"\n";
                var part=context.ReplaceLineEndings("\n").Split(marker,StringSplitOptions.None);
                if(part.Length!=2) { Block(c,"Не подтверждён текст исходника."); return; }
                context=marker+part[1].Split("\nbackend/",StringSplitOptions.None)[0];
            }
            await runtime.PlanBacklogAsync(c with {SourceContext=context},project,stop);
            return;
        }

        var id=c.TaskId!;
        var task=store.GetEngineeringTask(id);
        if(task.WorkspaceState=="not_prepared")
        {
            var reservation=store.ReserveEngineeringWorkspace(id,project);
            if(!reservation.Created) return;
            var ws=reservation.Task.WorkspaceId!;
            EngineeringWorkspaceResult result;
            try { result=await workspaces.PrepareAsync(project,id,ws,stop); }
            catch(Exception) { result=new(false,null,null,"verification_failed"); }
            task=store.FinishEngineeringWorkspace(id,ws,result.Success,result.Branch,result.BaseCommit,result.Error);
        }
        if(task.WorkspaceState=="preparing") return;
        if(task is not {WorkspaceState:"ready",WorkspaceId:string workspace})
        { Block(c,task.Error ?? "Не подтверждена копия."); return; }
        if(c.BaseSha is not null && c.BaseSha!=task.BaseCommit)
        { Block(c,"Рабочая копия не соответствует проверенному плану."); return; }
        var code=store.GetEngineeringCode(id);
        if(code is null)
        {
            if(runtime.EngineeringCodeCapability(gateway).Busy) return;
            if(c.FirstTaskId is string first && store.GetEngineeringTask(first).BaseCommit!=task.BaseCommit)
            { Block(c,"Базовый коммит изменился при передаче."); return; }
            code=await runtime.ProposeEngineeringCodeAsync(id,id,workspace,c.Paths,project,gateway,stop);
        }
        if(code.ClientId!=id || code.WorkspaceId!=workspace || !c.Matches(code.Baselines) ||
           code.Changes is { } changes && changes.Length!=code.Baselines.Length)
        { Block(c,"Нарушены границы задания."); return; }
        if(code.CanRecover)
        {
            var config=services.GetRequiredService<IConfiguration>()["VirtualOffice:FoxyClaude:ConfigDirectory"];
            code=await runtime.RecoverCodeAsync(id,workspace,code.RunId,project,gateway,config,stop);
        }
        if(code.Status=="blocked")
        {
            if(c.FirstTaskId is null && store.RuntimeRuns().Any(r=>r.Id==code.RunId && r.Status=="timeout"))
                store.TransferBacklog(c,project);
            else Block(c,code.Error ?? "Нет проверенного предложения.");
            return;
        }
        if(code.Status=="proposal_ready")
            code=await runtime.ApplyEngineeringCodeAsync(id,workspace,code.RunId,code.ProposalSha256!,project,gateway,stop);
        if(code is {Status:"applied",Publication:null})
            code=await runtime.PublishCodeAsync(id,workspace,code.RunId,code.ProposalSha256!,project,gateway,github,stop,true,true);
        if(code.Publication is {Status:"blocked"} failure) { Block(c,failure.Error ?? "Публикация не подтверждена."); return; }
        if(code.Publication is not {Status:"published",PullRequestNumber:int pr}) return;
        if(c.PrNumber!=pr)
            c=store.RecordBacklog(c with {PrNumber=pr,Note=$"PR #{pr} опубликован. Независимое ревью и CI.",Retries=0});
        var round=code.Rounds?.LastOrDefault();
        if(code.Review?.Status=="blocked" && store.RetryBacklogReview(c,project)) return;
        if(round is {Status:"blocked",Error:CodeProposalProtocol.InvalidProposal} && c is {Repair:not null,Iteration:2} &&
            code.Review is {Decision:"changes_requested",Findings:[var finding]} &&
            finding.StartsWith(BacklogPrompt.Directory,StringComparison.Ordinal))
        {
            if(await store.ReviewRepairAsync(c,project,github,stop) is not null) return;
            // The review may finish first. Only poll for proof, never repeat the failed correction.
            if(c.Retries<3) { Wait(c,"Ожидаем подтверждение замечания и результата CI."); return; }
        }
        if(round?.Status is "blocked" or "escalated" || code.Review?.Status=="blocked")
        { Block(c,round?.Error ?? code.Review?.Error ?? "Исчерпаны раунды исправлений."); return; }
        if(code.Review is not {Status:"commented",Decision:"approve"} review)
        {
            if(round is not null) Progress(c,$"Доработка и повторное ревью {round.Number}/3.");
            return;
        }
        var q=code.Qa?.SingleOrDefault(q=>q.CommitSha==review.CommitSha);
        if(q is null || q.ChangedHead is not null) { Block(c,"Изменился SHA или нет назначения QA."); return; }
        if(c.FirstTaskId is string original && !c.Linked)
        {
            if(store.GetEngineeringTask(original).TaskStatus=="in_progress")
                store.LinkReviewedHandoff(project,original,store.GetEngineeringCode(original)!.RunId,id,q.CommitSha);
            c=store.RecordBacklog(c with {Linked=true,Note="Передача подтверждена ревью того же объёма."});
        }

        var last=q.Acceptance?.LastOrDefault();
        if(q.Merge is {Status:"merged",MergeSha:string merged} && store.GetEngineeringTask(id).TaskStatus=="done")
        {
            store.RecordBacklog(c with {Phase=c.Series is null ? "merged" : "sync",MergeSha=merged,Retries=0,
                Note=c.Series is null ? $"PR #{pr} в main. Подзадача завершена, исходная задача остаётся в работе." :
                $"PR #{pr} в main. Сверяем локальную копию с результатом слияния."});
            return;
        }
        if(q.Status is "defect" or "blocked" || last?.Status is "changes_requested" or "hold" or "blocked")
        { Block(c,last?.Summary ?? last?.Error ?? q.Error ?? "Луис обнаружил дефект. Слияние запрещено."); return; }
        if(q.Status=="inconclusive")
        {
            if(q.PreviousRunId is not null || q.Evidence?.Contains(" · job ")==true)
            { Block(c,"У Луиса недостаточно доказательств. Повтор без новых данных запрещён."); return; }
            await runtime.DispatchCodeQaAsync(services,q,stop,supplement:true);
            return;
        }
        if(q.Status=="waiting" || last?.Status=="waiting")
        {
            if(c.Retries>=3) { Block(c,last?.Error ?? q.Error ?? "Этап недоступен."); return; }
            if(q.Status=="waiting") store.QueueCodeQa(id,q.CommitSha);
            else store.QueueAcceptance(id,q.CommitSha);
            Wait(c,"Восстановлена очередь до отправки запроса AI.");
            return;
        }
        if(q.Merge is not null) Progress(c,q.Merge.Reason ?? "Сэм подтвердил готовность. Проверка защиты main и результата слияния.");
        else if(last is not null) Progress(c,$"Приёмка {last.Stage}/3 · {last.Employee}.");
        else if(q.Status=="queued" && DateTimeOffset.UtcNow-DateTimeOffset.Parse(q.UpdatedAt)>TimeSpan.FromMinutes(20))
            Block(c,"CI не подтверждён за 20 минут. Стив проверит workflow.");
        else Progress(c,q.Status=="running" ? "Луис проверяет код и протокол CI." : "Ревью пройдено. Ожидаем CI для Луиса.");
    }
}
