using System.Text;
using System.Text.RegularExpressions;

namespace VirtualOffice.Api;

public sealed partial class GitRepositoryGateway
{
    // Only immutable Git objects. The caller gets no process output on failure.
    private async Task<string?> ReadSourceBlobAsync(string exe, string repo, string oid, CancellationToken ct)
    {
        if (!Regex.IsMatch(oid, @"\A[0-9a-f]{40}\z")) return null;
        var result = await RunAsync(exe, repo, EngineeringCodeGateway.MaxTotalChars, ct, "cat-file", "blob", oid);
        return Succeeded(result) && PublicationBlobId(Encoding.UTF8.GetBytes(result.Output), oid) == oid ? result.Output : null;
    }

    internal async Task<(string Inventory,string Context)?> BacklogSourcesAsync(EngineeringProject project, string head,
        CancellationToken ct)
    {
        if (!PublicationProjectAllowed(project) || !IsObjectId(head) || head.Length != 40) return null;
        var repo = project.RepositoryPath;
        var exe = ResolveExecutable(repo);
        if (exe is null || await InspectCloneSourceAsync(exe,Path.Combine(repo,".git"),ct) is null) return null;
        var tree = await RunAsync(exe,repo,TreeOutputLimit,ct,"ls-tree","-r","-z","--full-tree","-l",head);
        if (!Succeeded(tree)) return null;
        var files = new List<string>();
        var details = new StringBuilder();
        foreach (var entry in tree.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = Regex.Match(entry,@"\A100644 blob ([a-f0-9]{40}) +(\d+)\t([^\t\r\n]+)\z");
            if (!m.Success || !int.TryParse(m.Groups[2].Value,out var size) || size>8000) continue;
            var path = m.Groups[3].Value;
            if (!BacklogPrompt.ProductFile(path)) continue;
            var source = await ReadSourceBlobAsync(exe,repo,m.Groups[1].Value,ct);
            if (!EngineeringCodeGateway.TryCodeBytes(source,out _,out _)) continue;
            files.Add(path);
            if (path.StartsWith("backend/Publication", StringComparison.Ordinal) || path is "backend/WorkspaceReport.cs" or "backend/WorkspaceGuidance.cs" or "backend/RepositoryPolicy.cs")
                details.AppendLine(path).AppendLine(source);
            if (files.Count > 200 || details.Length > 32000) return null;
        }
        return files.Count==0 ? null : (string.Join(',',files),details.ToString());
    }

    // Called only after GitHub and the office have confirmed this specific merge.
    // No reset, stash, force, shell, external hooks or user-supplied refspecs.
    internal async Task<bool> AdvanceMainAsync(EngineeringProject project, EngineeringTaskView task,
        EngineeringCodeView code, CodeQaView qa, CancellationToken stop)
    {
        if (!PublicationProjectAllowed(project) || task.TaskId!=code.TaskId || qa.TaskId!=task.TaskId ||
            task.TaskStatus!="done" || task.BaseCommit is not string before || !IsObjectId(before) ||
            qa is not {Status:"passed", ChangedHead:null, Merge:{Status:"merged", MergeSha:string after}} ||
            !IsPublicationCommit(after,before) || !IsPublicationCommit(qa.CommitSha,before) ||
            code.Review is not {Decision:"approve"} review || review.CommitSha!=qa.CommitSha ||
            !EngineeringCodeGateway.ValidChanges(code.Baselines,code.Changes)) return false;
        var repo=project.RepositoryPath;
        var exe=ResolveExecutable(repo);
        var ssh=PublicationSystemSshCommand();
        if(exe is null || ssh is null) return false;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(DocumentTimeout);
        var ct=timeout.Token;
        var git=Path.Combine(repo,".git");
        var config=await InspectCloneSourceAsync(exe,git,ct);
        if(config is null || Exists(Path.Combine(git,"info","grafts"))) return false;
        async Task<bool> Clean(string sha) =>
            await PreflightAsync(project,ct) is { State:"ready", IsClean:true, Branch:"main", RemoteMatches:true } s &&
            s.Head==sha && await InspectCloneSourceAsync(exe,git,ct)==config &&
            await HasDirectPublicationHeadAsync(exe,repo,"main",sha,ct);
        if(!await Clean(before) && !await Clean(after)) return false;
        var fetched=await RunCoreAsync(exe,repo,ResultLimit,ct,false,ssh,null,
            ["fetch","--no-write-fetch-head","--no-auto-maintenance","--no-recurse-submodules","--no-tags",
             "--",DocumentOriginSsh,"refs/heads/main:refs/remotes/origin/main"]);
        if(!Succeeded(fetched) || !MatchesCommit(await RunAsync(exe,repo,ResultLimit,ct,"rev-parse","refs/remotes/origin/main"),after))
            return false;
        return await FastForwardBacklogAsync(project,before,after,qa.CommitSha,code.Baselines,code.Changes!,config,ct);
    }

    internal async Task<bool> FastForwardBacklogAsync(EngineeringProject project,string before,string after,string reviewedSha,
        EngineeringCodeBaseline[] baselines,EngineeringCodeChange[] changes,string config,CancellationToken ct)
    {
        if(!PublicationProjectAllowed(project) || !IsPublicationCommit(after,before) || !IsPublicationCommit(reviewedSha,before) ||
           !EngineeringCodeGateway.ValidChanges(baselines,changes)) return false;
        var repo=project.RepositoryPath;
        var git=Path.Combine(repo,".git");
        var exe=ResolveExecutable(repo);
        if(exe is null || await InspectCloneSourceAsync(exe,git,ct)!=config ||
            !MatchesCommit(await RunAsync(exe,repo,ResultLimit,ct,"rev-parse","refs/remotes/origin/main"),after)) return false;
        async Task<bool> Clean(string sha) =>
            await PreflightAsync(project,ct) is { State:"ready", IsClean:true, Branch:"main", RemoteMatches:true } s &&
            s.Head==sha && await InspectCloneSourceAsync(exe,git,ct)==config &&
            await HasDirectPublicationHeadAsync(exe,repo,"main",sha,ct);
        var ancestry=await RunAsync(exe,repo,ResultLimit,ct,"rev-list","--parents","-n","1",after);
        if(!Succeeded(ancestry) || !TrySingleLine(ancestry.Output,out var parents) ||
            parents!=$"{after} {before} {reviewedSha}") return false;
        Task<CommandResult> Tree(string sha) => RunAsync(exe,repo,TreeOutputLimit,ct,"ls-tree","-r","-z","--full-tree",sha);
        var original=await Tree(before);
        var merged=await Tree(after);
        var reviewed=await Tree(reviewedSha);
        if(!Succeeded(original) || !Succeeded(merged) || !Succeeded(reviewed) || merged.Output!=reviewed.Output ||
            !ExactCodeTree(original.Output,merged.Output,before,baselines,changes)) return false;
        if(await Clean(after)) return true;
        var paths=original.Output.Split('\0',StringSplitOptions.RemoveEmptyEntries)
            .Select(line=>line[(line.IndexOf('\t')+1)..]).ToArray();
        if(!await MatchesDocumentIndexAsync(exe,repo,original.Output,paths,ct)) return false;
        foreach(var file in baselines)
            if(!ExactCodePath(repo,file.Path,file.Content is not null)) return false;
        if(!await Clean(before)) return false;
        var ff=await RunAsync(exe,repo,TreeOutputLimit,ct,"merge","--ff-only","--no-overwrite-ignore","--no-edit","--no-stat",after);
        return Succeeded(ff) && await Clean(after);
    }
}
