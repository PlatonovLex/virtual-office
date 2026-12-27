namespace VirtualOffice.Api;

/// <summary>Provider-neutral, text-only execution. Neither the adapter nor its result can execute tools.</summary>
public sealed record AgentExecutionRequest(string RunId, int Attempt, AgentView Agent, TaskView Task,
    AgentContextView Context, string? SessionRef, bool IsConsultation = false, bool IsOwnerChat = false);

public sealed record AgentExecutionResult(string Outcome, string Output, string? SessionRef = null,
    string? MessageToAgentId = null, string? MessageText = null, ConsultationProposal? Consultation = null);
public sealed record ConsultationProposal(string ToAgentId, string Question);

public interface IAgentExecutionAdapter
{
    string Id { get; }
    string Provider { get; }
    bool IsSimulation { get; }
    Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken);
}

public sealed record RuntimeRunView(string Id, string WorkItemId, string TaskId, string AgentId, string RuntimeId,
    long Fence, int Attempt, string Status, string CreatedAt, string? FinishedAt, string? Error,
    string? Output, string? SessionRef);

public sealed record RuntimeProviderView(string Id, string Provider, bool IsSimulation, bool Available);
public sealed record RuntimeView(bool Enabled, string Mode, RuntimeRunView[] Runs, RuntimeProviderView[] Providers);
public sealed record RuntimeStepRequest(string? WorkItemId);
public sealed record ClaudeBindRequest(string? AgentId);
public sealed record RuntimeStepResponse(RuntimeRunView? Run);
public sealed record HandoffWorkRequest(long? ExpectedFence, string? AssigneeId, string? Reason);

public sealed record ClaudeRuntimeCapability(IAgentExecutionAdapter? Adapter);
public sealed record CodexRuntimeCapability(IAgentExecutionAdapter? Adapter);

internal sealed record ClaimedRun(RuntimeRunView Run, AgentExecutionRequest Request);

internal static class RuntimeBindings
{
    internal const string Demo = "demo-script-v1";
    internal const string Claude = "claude-code-sonnet-v1";
    internal const string ClaudeProvider = "Claude Code · claude-sonnet-4-6";
    internal const string ClaudeEmployee = "steve";
    internal const string Codex = "codex-cli-v1";
    internal const string CodexProvider = "OpenAI Codex · gpt-6.2-sol";
    internal const string CodexEmployee = "anna";

    internal static bool IsLive(string runtimeId) => runtimeId is Claude or Codex;
    internal static string? Employee(string runtimeId) => runtimeId switch { Claude => ClaudeEmployee, Codex => CodexEmployee, _ => null };
    internal static string Origin(string runtimeId) => runtimeId switch { Claude => "claude-code", Codex => "codex-cli", _ => "scripted-demo" };
    internal static string Label(string runtimeId) => runtimeId switch { Claude => "Claude Code", Codex => "OpenAI Codex", _ => "ДЕМО" };
    internal static RuntimeRunView PublicRun(RuntimeRunView run) => IsLive(run.RuntimeId) ? run with { SessionRef = null } : run;
}
