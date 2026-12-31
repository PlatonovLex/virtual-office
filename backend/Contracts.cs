namespace VirtualOffice.Api;

public sealed record AgentView(
    string Id, string Name, string Role, string Status, string Provider,
    string[] Skills, string? CurrentTaskId, string RuntimeId, string ContextId, string Instructions, string? StatusReason = null);

public sealed record TaskView(string Id, string Title, string Description, string Status,
    string AssigneeId, string Priority, string CreatedAt, string UpdatedAt,
    string? ProjectId = null, string? WorkspaceState = null,
    string? TeamWorkId = null, string? TeamWorkStatus = null, CodeQaView? CodeQa = null);

public sealed record MessageView(string Id, string FromAgentId, string ToAgentId, string Text,
    string CreatedAt, string? TaskId, string Origin);

public sealed record EventView(string Id, string Type, string? FromAgentId, string? ToAgentId,
    string? TaskId, string CreatedAt, string Text, string Origin);

public sealed record OfficeSnapshot(AgentView[] Agents, TaskView[] Tasks, MessageView[] Messages,
    EventView[] Events, bool DemoMode, string RuntimeLabel, int DemoStep, ConsultationView[] Consultations,
    OwnerChatTurnView[] OwnerChatTurns);
public sealed record OwnerChatRequest(string? ClientTurnId, string? Text);
public sealed record OwnerChatTurnView(string Id, string AgentId, string Text, string CreatedAt, string Status,
    string TaskId, string? RunId, string? Reply, string? Origin, string? Error, string? FinishedAt);

public sealed record TeamWorkRequest(string? ClientId, string? Title, string? Description);
public sealed record TeamWorkView(string Id, string TaskId, string Title, string Description,
    string Status, int Stage, TeamWorkStageView[] Steps, string? Error, string CreatedAt, string UpdatedAt,
    TeamProductReviewView? ProductReview = null);
// The technical plan is complete; product acceptance is a separate, not-yet-executed step.
public sealed record TeamProductReviewView(string Status, string AssigneeId, string NextAssigneeId,
    string? TeamWorkId = null, string? TaskId = null, string? PoRunId = null, string? PoOutput = null,
    string? PmRunId = null, string? PmOutput = null, string? Error = null,
    string[]? CreatedTaskIds = null, string? UpdatedAt = null,
    int RevisionRound = 0, string? RevisionId = null, string? RevisionRunId = null,
    string? RevisionOutput = null, ProductReviewRoundView[]? ReviewHistory = null,
    bool RetryAvailable = false, bool PmRecoveryAvailable = false);
internal sealed record PmRecoveryPreparation(TeamProductReviewView Workflow, RuntimeRunView? Run);
public sealed record ProductRevisionRequest(string? ClientId, int? ExpectedRound);
public sealed record ProductReviewRoundView(int Round, string? RevisionId, string Status,
    string? RevisionRunId, string? RevisionOutput, string? PoRunId, string? PoOutput,
    string? PmRunId, string? PmOutput, string? Error, string[] CreatedTaskIds, string UpdatedAt);
internal sealed record ProductWorkStart(TeamProductReviewView Workflow, bool Created);
public sealed record TeamWorkStageView(int Stage, string AgentId, string RuntimeId, string Status,
    string? RunId, string? Output, string? Error);
internal sealed record TeamWorkStart(TeamWorkView Workflow, bool Created);
public sealed record ConsultationView(string Id, string SourceRunId, string SourceTaskId, string FromAgentId,
    string ToAgentId, string Question, string Origin, string Status, string CreatedAt,
    string? ReplyTaskId, string? ReplyWorkItemId, string? ReplyWorkStatus, string? ReplyRunId, string? ReplyOrigin, string? ReplyText, string? ContinuedAt);
public sealed record ProposeConsultationRequest(string? SourceRunId, string? ToAgentId, string? Question);

public sealed record CreateTaskRequest(string? Title, string? Description, string? AssigneeId,
    string? Priority, string? ProjectId = null);

public sealed record EngineeringTaskView(string TaskId, string ProjectId, string AssigneeId,
    string TaskStatus, string WorkspaceState, string? WorkspaceId, string? WorkspaceAssigneeId,
    string? Branch, string? BaseCommit, string? Error);
public sealed record EngineeringWorkspaceReservation(EngineeringTaskView Task, bool Created);
public sealed record EngineeringDocumentView(string TaskId, string ClientId, string WorkspaceId,
    string RunId, string Status, string Path, string? ProposalContent, string? ProposalSha256,
    string? Error, string CreatedAt, string UpdatedAt, string? AppliedAt,
    string AuthorId = "victor", string ReviewerId = "steve");
internal sealed record EngineeringDocumentStart(EngineeringDocumentView View, ClaimedRun? Claim);
internal sealed record EngineeringDocumentApply(EngineeringDocumentView View, bool Reserved, string? Content);
public sealed record EngineeringDocumentReviewView(string TaskId, string WorkspaceId, string DocumentRunId,
    string DocumentSha256, string? RunId, string Status, string? Decision, string? Summary, string[] Findings,
    string? Error, string CreatedAt, string UpdatedAt);
internal sealed record EngineeringDocumentReviewStart(EngineeringDocumentReviewView View, ClaimedRun? Claim);
public sealed record EngineeringDocumentPublicationView(string TaskId, string WorkspaceId, string DocumentRunId,
    string DocumentSha256, string Status, string? CommitSha, int? PrNumber, string? PrUrl, string? Error,
    string CreatedAt, string UpdatedAt, string? CommittedAt = null, string? PushedAt = null);
internal sealed record EngineeringPublicationStart(EngineeringDocumentPublicationView View, bool Reserved);
// The internal Claude verdict is distinct from an official GitHub approval. Remote
// evidence is present only after a confirmed COMMENT review on the exact PR revision.
public sealed record EngineeringPrReviewView(string TaskId, string WorkspaceId, string DocumentRunId,
    string DocumentSha256, string CommitSha, int PrNumber, string PrUrl,
    string Status, string? RunId, string? Decision, string? Summary, string[] Findings,
    string? Error, long? ReviewId, string? ReviewUrl, string CreatedAt, string UpdatedAt,
    bool RetryAvailable = false, string? PreviousRunId = null, int RetryCount = 0,
    string AuthorId = "victor", string ReviewerId = "steve");
public sealed record EngineeringRevisionView(string TaskId, string WorkspaceId, int PrNumber, string PrUrl,
    string PreviousCommit, long PreviousReviewId, string PreviousReviewRunId, string PreviousDocumentSha256,
    string Status, string? VictorRunId, string? Content, string? DocumentSha256, string? CommitSha, string? SteveRunId,
    string? Decision, string? Summary, string[] Findings, long? ReviewId, string? ReviewUrl, string? Error,
    string CreatedAt, string UpdatedAt, int RoundNumber = 1, string? CampaignId = null, int? CampaignLastRound = null,
    bool AuthorRetryAvailable = false, string? PreviousVictorRunId = null, string? PreviousVictorError = null,
    string AuthorId = "victor", string ReviewerId = "steve");
public sealed record EngineeringRevisionCampaignView(string Id, string TaskId, int FirstRound, int LastRound, string Status, string? Error);
public sealed record EngineeringRevisionSnapshotView(EngineeringRevisionView? Revision, EngineeringRevisionView[] History,
    EngineeringRevisionCampaignView? Campaign);
internal sealed record EngineeringRevisionStart(EngineeringRevisionView View, ClaimedRun? Claim);
public sealed record ChangeTaskStatusRequest(string? Status);
public sealed record CreateMessageRequest(string? FromAgentId, string? ToAgentId, string? Text, string? TaskId);

public sealed record AgentContextEntryView(string Id, string Kind, string Text, string CreatedAt,
    string? TaskId, string Origin, long Revision);
public sealed record AgentContextView(string AgentId, string ContextId, long Revision, AgentContextEntryView[] Entries);
public sealed record AppendContextRequest(string? Kind, string? Text, string? TaskId, long? ExpectedRevision);

public sealed record WorkItemView(string Id, string TaskId, string AssigneeId, string Status,
    long Fence, string? LeaseExpiresAt, string CreatedAt, string UpdatedAt, string? Note);
public sealed record QueueWorkRequest(string? TaskId);
public sealed record ClaimWorkRequest(long? ExpectedFence, int? LeaseSeconds);
public sealed record FinishWorkRequest(long? Fence, string? Note);
public sealed record RetryWorkRequest(long? ExpectedFence);

public sealed class OfficeApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

// Runtime identity is fixed per employee. Adapter contracts are intentionally separate from persistence.
public sealed record RuntimeInstruction(string? NewTaskStatus, string FromAgentId, string ToAgentId,
    string Text, string EventType);

public interface IAgentRuntimeAdapter
{
    string Id { get; }
    string Provider { get; }
    bool IsSimulation { get; }
    RuntimeInstruction? Next(string runtimeId, int step);
}
