using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

// The reviewer can point at an earlier expectation. The path and its bytes come
// exclusively from the last accepted delivery for this parent, never from prose.
public sealed record ReviewRepair(string Cycle,string Task,int Pr,string Sha,string Module,string ModuleHash,
    string Contract,string Earlier,string EarlierHash,string Suffix)
{
    internal string Path => BacklogPrompt.Directory+Earlier+".cs";
    internal string Instructions => $"Замена PR #{Pr}. module строго {Module}, contract строго {Contract}. "+
        $"Сервис сам включает в область третий файл {Path}. В нём только допиши «{Suffix}» "+
        "в конец ожидаемой строки внутри кавычек в нужном RequireEqual. Остальной файл сохрани дословно, "+
        "включая комментарии. Обязательны все три файла, прежний и новый тесты должны пройти.";

    internal static string? RequestedSuffix(string path,string finding)
    {
        if(!finding.StartsWith(path+" ",StringComparison.Ordinal) && !finding.StartsWith(path+":",StringComparison.Ordinal))
            return null;
        var labels=Regex.Matches(finding,@"«( · [\p{L}\p{Nd}][\p{L}\p{Nd} ]{0,45})»");
        return labels.Count==1 ? labels[0].Groups[1].Value : null;
    }

    internal bool PreservesTest(string before,string after)
    {
        var old=before.ReplaceLineEndings("\n").TrimEnd('\n');
        var next=after.ReplaceLineEndings("\n").TrimEnd('\n');
        if(next.Length!=old.Length+Suffix.Length) return false;
        foreach(Match line in Regex.Matches(old,@"(?m)^[ \t]*RequireEqual\(\$?""[^""\r\n]+(?="",)"))
            if(old.Insert(line.Index+line.Length,Suffix)==next) return true;
        return false;
    }
}

public sealed partial class OfficeStore
{
    internal async Task<BacklogCycle?> ReviewRepairAsync(BacklogCycle state,EngineeringProject project,
        GitHubPullRequestGateway github,CancellationToken ct)
    {
        if(state is not {Phase:"delivery" or "blocked",TaskId:string id,Series:not null,Repair:not null,Pending:not null,
            FirstTaskId:null,Followup:null,Iteration:2,MergeSha:null,PrNumber:int pr,Module:string module,Contract:string name} ||
            state.Phase=="blocked" && state.Note!=CodeProposalProtocol.InvalidProposal ||
            state.Repair.Parent!=state.ParentId || !BacklogPrompt.ProductFile(module) || !BacklogPrompt.ValidName(name) ||
            GetEngineeringCode(id) is not {CorrectionEnabled:true,Qa:null,Changes:{Length:2},
                Review:{Status:"commented",Decision:"changes_requested",ReviewId:>0,Findings:[var finding]} review,
                Rounds:[{Number:1,Status:"blocked",CommitSha:null,Error:CodeProposalProtocol.InvalidProposal,
                    AuthorRunId:string failed}]} code ||
            review.PrNumber!=pr || review.ReviewerId!=code.ReviewerId || review.AuthorId!=code.AuthorId ||
            !state.Matches(code.Baselines) || !EngineeringCodeGateway.TryCodeBytes(finding,out _,out _) ||
            !finding.StartsWith(BacklogPrompt.Directory,StringComparison.Ordinal)) return null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        if(!await github.FailedWorkspaceAsync(id,pr,review.CommitSha,timeout.Token)) return null;

        return Write<BacklogCycle?>((db,tx)=>
        {
            if(Scalar(db,tx,"SELECT snapshot FROM backlog_cycles ORDER BY rowid DESC LIMIT 1") is not string json ||
               JsonSerializer.Deserialize<BacklogCycle>(json)!=state ||
               Scalar(db,tx,"SELECT value FROM settings WHERE key='stop_queue'") as string==state.Series ||
               FindTask(db,tx,state.Repair.Ticket) is not {AssigneeId:"steve",Status:"in_progress"} ||
               !PlannerBound(db,tx,"steve") || CycleCandidates(db,tx,state) is not [{Status:"in_progress"}] ||
               FindRun(db,tx,failed) is not {Status:"failed",Attempt:1,Fence:1,Output:null,
                   Error:CodeProposalProtocol.InvalidProposal,FinishedAt:not null} run || run.AgentId!=code.AuthorId ||
               run.RuntimeId!=RuntimeBindings.RuntimeIdForEmployee(code.AuthorId) ||
               Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE parent_id=$parent AND id<>$id ORDER BY rowid DESC LIMIT 1",
                   ("$parent",state.ParentId),("$id",state.Id)) is not string prior ||
               JsonSerializer.Deserialize<BacklogCycle>(prior) is not {Phase:"merged",TaskId:string task,Contract:string earlier} accepted ||
               accepted.Series!=state.Series || accepted.Repair!=state.Repair || accepted.Module!=module ||
               accepted.MergeSha!=state.BaseSha || accepted.ParentSnapshot!=state.ParentSnapshot ||
               !BacklogPrompt.ValidName(earlier) || earlier==name || !MergedSlice(db,tx,accepted) ||
               ReviewRepair.RequestedSuffix(accepted.Path!,finding) is not string suffix) return null;

            var row=CheckCorrection(db,tx,project,code,"blocked");
            var test=RequireEngineeringCode(db,tx,task).View.Changes?.SingleOrDefault(x=>x.Path==accepted.Path);
            if(row.View.Qa is not null || row.BaseCommit!=accepted.MergeSha || test is not {BeforeSha256:null} ||
               row.View.Review?.Findings is not [var fresh] || fresh!=finding ||
               row.View.Rounds is not [{AuthorRunId:var current,CommitSha:null}] || current!=failed) return null;
            var scope=new ReviewRepair(state.Id,id,pr,review.CommitSha,module,code.Baselines[0].BeforeSha256!,
                name,earlier,test.Sha256,suffix);
            if(state.Active) SaveCycle(db,tx,state with {Phase="blocked",Note=CodeProposalProtocol.InvalidProposal});
            Event(db,tx,"engineering.code.tests",code.AuthorId,"steve",id,
                PublicationAudit.Tested(id,code.AuthorId,review.CommitSha,false),"manual");
            var next=new BacklogCycle(Guid.NewGuid().ToString("N"),"resolve",
                $"Стив разбирает замечание к PR #{pr}. Проверка workspace-verify завершилась ошибкой.",Now(),
                ParentId:state.ParentId,ParentTitle:state.ParentTitle,ParentSnapshot:state.ParentSnapshot,
                Series:state.Series,Remaining:state.Remaining,Pending:state.Pending,Repair:state.Repair,Iteration:state.Iteration+1,
                Reason:state.Reason+"\nЗамечание независимого ревью к неслитому PR: "+finding,Followup:scope);
            return InsertCycle(db,tx,next);
        });
    }

    private static bool PreservesEarlierContract(SqliteConnection db,SqliteTransaction tx,EngineeringCodeView code,
        EngineeringCodeChange[] changes)
    {
        if(Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE task_id=$id ORDER BY rowid DESC LIMIT 1",
            ("$id",code.TaskId)) is not string json ||
            JsonSerializer.Deserialize<BacklogCycle>(json) is not {Followup: {} scope} cycle) return true;
        return cycle.Matches(code.Baselines) && changes.Length==3 &&
            changes.SingleOrDefault(x=>x.Path==scope.Path) is {} change &&
            scope.PreservesTest(code.Baselines[1].Content!,change.Content);
    }

    // A rejected PR never becomes merge evidence. Only Kitty's final assessment
    // can retire its card, against the actual successor and both verified tests.
    private static bool VerifiedReplacement(SqliteConnection db,SqliteTransaction tx,string id,BacklogCycle? successor)
    {
        if(successor is not {Phase:"assess",Followup:{} scope,TaskId:string task} || scope.Task!=id || id==task ||
           Scalar(db,tx,"SELECT snapshot FROM backlog_cycles WHERE active=1 AND task_id=$id",("$id",task)) is not string json ||
           JsonSerializer.Deserialize<BacklogCycle>(json)!=successor || !MergedSlice(db,tx,successor) ||
           RequireEngineeringCode(db,tx,id).View is not {Review:{Decision:"changes_requested"} old,Qa:null} ||
           old.CommitSha!=scope.Sha || old.PrNumber!=scope.Pr) return false;
        var code=RequireEngineeringCode(db,tx,task).View;
        return code.Changes is {} changes && PreservesEarlierContract(db,tx,code,changes);
    }
}
