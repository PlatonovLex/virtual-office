using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace VirtualOffice.Api;

public sealed partial class RuntimeOrchestrator
{
    internal TeamWorkCapability CodeQaCapability(GitHubPullRequestGateway github)
    {
        var reason = !_store.LuisBound() ? "Луис в DEMO. Подключите его отдельный Codex." :
            _luisCodexAdapter is not CodexCliRuntimeAdapter ? "Отдельный Codex Луиса недоступен." :
            !github.Available ? "GitHub недоступен для проверки SHA." : null;
        return new(reason is null, reason, _dispatch.CurrentCount == 0);
    }

    internal TeamWorkCapability AcceptanceCapability(GitHubPullRequestGateway github)
    {
        var reason = !github.Available ? "GitHub недоступен для проверки SHA." :
            _claudeAdapter is not ClaudeCodeRuntimeAdapter || _kittyCodexAdapter is not CodexCliRuntimeAdapter ||
            _samClaudeAdapter is not ClaudeCodeRuntimeAdapter ? "Для приёмки нужны Claude Code Стива и Сэма и Codex Китти." : null;
        return new(reason is null, reason, _dispatch.CurrentCount == 0);
    }

    internal async Task ObserveQaHeadAsync(CodeQaView qa, string head)
    {
        if (_store.ObserveQaHead(qa,head)) await NotifyAsync();
    }

    internal async Task DispatchCodeQaAsync(IServiceProvider services, CodeQaView qa, CancellationToken stop, bool acceptance=false, bool supplement=false)
    {
        void Wait(string reason)
        {
            if (supplement) throw new OfficeApiException(409,reason);
            if (acceptance) _store.WaitAcceptance(qa,reason);
            else _store.WaitCodeQa(qa,reason);
        }
        if (!await _dispatch.WaitAsync(0, stop))
        {
            if (supplement) throw new OfficeApiException(409,"Офис занят.");
            return;
        }
        ClaimedRun? claim = null;
        try
        {
            lock (_control) if (_draining || stop.IsCancellationRequested) return;
            var github = services.GetRequiredService<GitHubPullRequestGateway>();
            var capability = acceptance ? AcceptanceCapability(github) : CodeQaCapability(github);
            if (!capability.Available) { Wait(capability.Reason!); return; }
            var task = _store.GetEngineeringTask(qa.TaskId);
            var project = services.GetRequiredService<EngineeringProjectRegistry>().Get(task.ProjectId);
            var code = _store.GetEngineeringCode(qa.TaskId)!;
            var history = ApprovedHistory(code,qa);
            var pr = code.Review!;
            var evidence = acceptance ? qa.Evidence : code.TaskId==OfficeStore.UsagePilot
                ? await QaChecksAsync(code, services.GetRequiredService<IConfiguration>()["VirtualOffice:QaNode"], stop)
                : await CiEvidenceAsync(github,code,qa,stop,supplement);
            if (supplement && (evidence is null || evidence == qa.Evidence))
                throw new OfficeApiException(409,"Нет новых подтверждённых результатов для этого SHA.");
            if (!acceptance && code.TaskId!=OfficeStore.UsagePilot && evidence is null)
            {
                _store.AwaitQaChecks(qa);
                return;
            }
            var before = await github.ReadQaSnapshotAsync(project, task, code, history, stop);
            if (!before.Success || before.Content is not string diff)
            {
                Wait("GitHub не подтвердил SHA, файлы или историю ревью. Запрос не отправлен. " + SafePrReviewError(before.Error));
                return;
            }
            if (evidence is null)
            {
                Wait("Нет разрешённого изолированного теста для этой версии usage.js или недоступен Node.js.");
                return;
            }
            lock (_control)
            {
                if (_draining || stop.IsCancellationRequested) return;
                claim = acceptance ? _store.ClaimAcceptance(project,qa,diff) :
                    supplement ? _store.ClaimQaSupplement(project,qa,diff,evidence) : _store.ClaimCodeQa(project,qa,diff,evidence);
            }
            if (claim is null) return;
            await ExecuteClaimedAsync(claim, CancellationToken.None, async token =>
            {
                var latest = _store.GetEngineeringCode(qa.TaskId);
                if (latest?.Review is null || latest.Review.RunId != pr.RunId || latest.Publication != code.Publication ||
                    latest.ProposalSha256 != code.ProposalSha256) return false;
                var after = await github.ReadQaSnapshotAsync(project, _store.GetEngineeringTask(qa.TaskId), latest, history, token);
                if (!after.Success || after.Content!=diff) return false;
                if (code.TaskId==OfficeStore.UsagePilot) return true;
                if (evidence.Contains(" · job ",StringComparison.Ordinal))
                    return await CiEvidenceAsync(github,code,qa,token,true)==evidence;
                return await github.PassedOfficeChecksAsync(qa.CommitSha,token);
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && claim is null) { }
        catch (OfficeApiException) when (supplement && claim is null) { throw; }
        catch (Exception)
        {
            if (claim is not null) _store.CancelRun(claim.Run.Id);
            else if (acceptance) Wait("Не удалось подтвердить ревизию или привязку сотрудника. Запрос AI не отправлен.");
            else Wait("Не удалось подтвердить ревизию или запустить тестовую среду. Запрос AI не отправлен.");
        }
        finally { _dispatch.Release(); await NotifyAsync(); }
    }

    private static async Task<string?> CiEvidenceAsync(GitHubPullRequestGateway github, EngineeringCodeView code, CodeQaView qa, CancellationToken stop, bool requireLog)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (!await github.PassedOfficeChecksAsync(qa.CommitSha,timeout.Token)) return null;
            var contracts = code.Changes?.Where(c => c.BeforeSha256 is null &&
                c.Path == BacklogPrompt.Directory + Path.GetFileNameWithoutExtension(c.Path) + ".cs" &&
                BacklogPrompt.ValidName(Path.GetFileNameWithoutExtension(c.Path))).ToArray();
            if(contracts is {Length:>1}) return null;
            if(contracts is [var test])
            {
                var existing=code.Changes!.Where(c=>c.BeforeSha256 is not null &&
                    c.Path.StartsWith(BacklogPrompt.Directory,StringComparison.Ordinal) &&
                    BacklogPrompt.ValidName(Path.GetFileNameWithoutExtension(c.Path))).ToArray();
                if(existing.Length>1) return null;
                return await github.ReadBuildEvidenceAsync(qa,timeout.Token,
                    "PASS backlog contract "+Path.GetFileNameWithoutExtension(test.Path),
                    existing is [var earlier] ? "PASS backlog contract "+Path.GetFileNameWithoutExtension(earlier.Path) : null,
                    code.Changes!.Any(c=>c.Path=="backend/WorkspaceGuidance.cs"));
            }
            if(code.Changes is [var change])
            {
                if(change.Path==BacklogPrompt.Directory+"AllowlistContractTests.cs")
                {
                    var build=await github.ReadBuildEvidenceAsync(qa,timeout.Token);
                    if(build is not null) return build;
                }
            }
            if(requireLog) return null;
            return $"PASS GitHub Actions · office-verify · {qa.CommitSha}. Подтверждён только итог CI. По diff проверь, покрыты ли требования тестами. Если данных мало, выбери inconclusive.";
        }
        catch (Exception) when (!stop.IsCancellationRequested) { return null; }
    }

    // Never run arbitrary PR scripts. Only these audited bytes enter the isolated UI fixture.
    private static async Task<string?> QaChecksAsync(EngineeringCodeView code, string? node, CancellationToken ct)
    {
        if (code.TaskId != OfficeStore.UsagePilot)
            return "Изолированного прогона для этой задачи нет. Опиши дефект или выбери inconclusive.";
        var source = code.Changes?.SingleOrDefault(x => x.Path == "frontend/usage.js")?.Content;
        if (source is null || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))) !=
            "AF543D49BCCE40A7849100ECF1BD481E50D02B5F82A03A066B30D43899878DD7" ||
            string.IsNullOrWhiteSpace(node) || !Path.IsPathFullyQualified(node) || !File.Exists(node)) return null;
        using var reader = new StreamReader(typeof(RuntimeOrchestrator).Assembly.GetManifestResourceStream(
            "VirtualOffice.Api.usage-acceptance.mjs")!);
        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.ArgumentList.Add("--permission");
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("--eval");
        start.ArgumentList.Add(await reader.ReadToEndAsync(ct));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var process = Process.Start(start)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync(source.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var result = (await stdout).Trim();
            if (process.ExitCode != 0) return (await stderr).Contains("AssertionError", StringComparison.Ordinal)
                ? "FAIL Проверка сортировки или полноты завершилась ошибкой. Требуется разбор." : null;
            return result.Length <= 1200 && result.StartsWith("PASS ", StringComparison.Ordinal) ? result : null;
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
