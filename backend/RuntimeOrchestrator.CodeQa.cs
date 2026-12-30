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

    internal async Task ObserveQaHeadAsync(CodeQaView qa, string head)
    {
        if (_store.ObserveQaHead(qa,head)) await NotifyAsync();
    }

    internal async Task DispatchCodeQaAsync(IServiceProvider services, CodeQaView qa, CancellationToken stop)
    {
        if (!await _dispatch.WaitAsync(0, stop)) return;
        ClaimedRun? claim = null;
        try
        {
            lock (_control) if (_draining || stop.IsCancellationRequested) return;
            var github = services.GetRequiredService<GitHubPullRequestGateway>();
            var capability = CodeQaCapability(github);
            if (!capability.Available) { _store.WaitCodeQa(qa, capability.Reason!); return; }
            var task = _store.GetEngineeringTask(qa.TaskId);
            var project = services.GetRequiredService<EngineeringProjectRegistry>().Get(task.ProjectId);
            var code = _store.GetEngineeringCode(qa.TaskId)!;
            if (code.Review is not { Status: "commented", Decision: "approve", ReviewId: > 0, RunId: not null } pr ||
                qa.CommitSha != pr.CommitSha || qa.PrNumber != pr.PrNumber ||
                EngineeringPrReviewComment.Build(pr with { Status = "verdict_ready" }) is not string body)
                throw new InvalidOperationException();
            EngineeringPriorReviewEvidence[] history = [.. PriorCodeComments(code),
                new(pr.ReviewId.Value, pr.CommitSha, pr.RunId, body)];
            var before = await github.ReadQaSnapshotAsync(project, task, code, history, stop);
            if (!before.Success || before.Content is not string diff)
            {
                _store.WaitCodeQa(qa, "GitHub не подтвердил SHA, файлы или историю ревью. Запрос не отправлен. " + SafePrReviewError(before.Error));
                return;
            }
            var evidence = await QaChecksAsync(code, services.GetRequiredService<IConfiguration>()["VirtualOffice:QaNode"], stop);
            if (evidence is null)
            {
                _store.WaitCodeQa(qa, "Нет разрешённого изолированного теста для этой версии usage.js или недоступен Node.js.");
                return;
            }
            lock (_control)
            {
                if (_draining || stop.IsCancellationRequested) return;
                claim = _store.ClaimCodeQa(project, qa, diff, evidence);
            }
            if (claim is null) return;
            await ExecuteClaimedAsync(claim, CancellationToken.None, async token =>
            {
                var latest = _store.GetEngineeringCode(qa.TaskId);
                if (latest?.Review?.RunId != pr.RunId || latest.Publication != code.Publication ||
                    latest.ProposalSha256 != code.ProposalSha256) return false;
                var after = await github.ReadQaSnapshotAsync(project, _store.GetEngineeringTask(qa.TaskId), latest, history, token);
                return after.Success && after.Content == diff;
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && claim is null) { }
        catch (Exception)
        {
            if (claim is not null) _store.CancelRun(claim.Run.Id);
            else _store.WaitCodeQa(qa, "Не удалось подтвердить ревизию или запустить тестовую среду. Запрос AI не отправлен.");
        }
        finally { _dispatch.Release(); await NotifyAsync(); }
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
