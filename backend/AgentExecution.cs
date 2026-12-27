using System.Text.Json;

namespace VirtualOffice.Api;

/// <summary>Provider-neutral, text-only execution. Neither the adapter nor its result can execute tools.</summary>
public sealed record AgentExecutionRequest(string RunId, int Attempt, AgentView Agent, TaskView Task,
    AgentContextView Context, string? SessionRef, bool IsConsultation = false, bool IsOwnerChat = false,
    bool IsProductPlanning = false, string? EngineeringDocumentContext = null);

public sealed record AgentExecutionResult(string Outcome, string Output, string? SessionRef = null,
    string? MessageToAgentId = null, string? MessageText = null, ConsultationProposal? Consultation = null,
    AgentTokenUsage? Usage = null);
public sealed record ConsultationProposal(string ToAgentId, string Question);

/// <summary>Provider-reported token counts for one invocation, never an estimate. Null means unreported/invalid.
/// InputTokens and OutputTokens retain provider semantics: Claude input excludes cache reads/writes;
/// Codex input includes cached input and output includes reasoning, so do not sum its subsets again.
/// TotalTokens is normalized for comparison and is null if its required components are not known.</summary>
public sealed record AgentTokenUsage(long? InputTokens, long? OutputTokens, long? CacheReadInputTokens,
    long? CacheWriteInputTokens, long? ReasoningOutputTokens, long? TotalTokens);

internal static class ProviderTokenUsage
{
    internal static AgentTokenUsage? Parse(JsonElement result, bool claude)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("usage", out var usage) ||
            usage.ValueKind != JsonValueKind.Object) return null;
        long? Count(string name) => usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var count) && count >= 0 ? count : null;

        var input = Count("input_tokens");
        var output = Count("output_tokens");
        var read = Count(claude ? "cache_read_input_tokens" : "cached_input_tokens");
        var write = claude ? Count("cache_creation_input_tokens") : null;
        var reasoning = Count("reasoning_output_tokens");
        if (!claude && read > input) read = null; // known impossible subset, not another charge
        if (reasoning > output) reasoning = null;
        long? total = null;
        try
        {
            total = claude ? checked(input + output + read + write) : checked(input + output);
        }
        catch (OverflowException) { } // Leave total unknown rather than lose a valid model response.
        if (input is null && output is null && read is null && write is null && reasoning is null) return null;
        return new(input, output, read, write, reasoning, total);
    }
}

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

public sealed record RuntimeProviderView(string Id, string Provider, bool IsSimulation, bool Available, decimal? MaxBudgetUsd = null);
public sealed record RuntimeView(bool Enabled, string Mode, RuntimeRunView[] Runs, RuntimeProviderView[] Providers);
public sealed record RuntimeStepRequest(string? WorkItemId);
public sealed record ClaudeBindRequest(string? AgentId);
public sealed record RuntimeStepResponse(RuntimeRunView? Run);
public sealed record HandoffWorkRequest(long? ExpectedFence, string? AssigneeId, string? Reason);

public sealed record ClaudeRuntimeCapability(IAgentExecutionAdapter? Adapter);
public sealed record CodexRuntimeCapability(IAgentExecutionAdapter? Adapter);
public sealed record SamClaudeRuntimeCapability(IAgentExecutionAdapter? Adapter);
public sealed record KittyCodexRuntimeCapability(IAgentExecutionAdapter? Adapter);
public sealed record VictorCodexRuntimeCapability(IAgentExecutionAdapter? Adapter);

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
    internal const string KittyCodex = "codex-cli-kitty-v1";
    internal const string VictorCodex = "codex-cli-victor-v1";
    internal const string SamClaude = "claude-code-sam-sonnet-v1";
    internal const string KittyEmployee = "kitty";
    internal const string VictorEmployee = "victor";
    internal const string SamEmployee = "sam";

    internal static bool IsLive(string runtimeId) => runtimeId is Claude or Codex or SamClaude or KittyCodex or VictorCodex;
    internal static string? Employee(string runtimeId) => runtimeId switch
    {
        Claude => ClaudeEmployee, Codex => CodexEmployee, SamClaude => SamEmployee, KittyCodex => KittyEmployee, VictorCodex => VictorEmployee, _ => null
    };
    internal static string? RuntimeIdForEmployee(string agentId) => agentId switch
    {
        ClaudeEmployee => Claude, CodexEmployee => Codex, SamEmployee => SamClaude, KittyEmployee => KittyCodex, VictorEmployee => VictorCodex, _ => null
    };
    internal static string Provider(string runtimeId) => runtimeId switch
    {
        Claude or SamClaude => ClaudeProvider, Codex or KittyCodex or VictorCodex => CodexProvider, _ => "ДЕМО"
    };
    internal static string Origin(string runtimeId) => runtimeId switch
    {
        Claude or SamClaude => "claude-code", Codex or KittyCodex or VictorCodex => "codex-cli", _ => "scripted-demo"
    };
    internal static string Label(string runtimeId) => runtimeId switch
    {
        Claude or SamClaude => "Claude Code", Codex or KittyCodex or VictorCodex => "OpenAI Codex", _ => "ДЕМО"
    };
    internal static RuntimeRunView PublicRun(RuntimeRunView run) => IsLive(run.RuntimeId) ? run with { SessionRef = null } : run;
}

/// <summary>Validate dedicated native state by path/metadata only, without reading or copying credentials.
/// CLI configuration is not an OS sandbox. A present credential file is a prerequisite, not proof of login.</summary>
internal static class RuntimeSlotPaths
{
    internal static bool SafeDirectory(string path, bool empty)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            if (!directory.Exists || !Path.IsPathFullyQualified(path)) return false;
            // Reject links/junctions on the path, not just at its final directory.
            for (var current = directory; current is not null; current = current.Parent)
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return !empty || !directory.EnumerateFileSystemInfos().Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static bool CredentialFilePresent(string directory, string filename)
    {
        try
        {
            var path = Path.Combine(directory, filename);
            if (!File.Exists(path)) return false;
            return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static bool Disjoint(string first, string second)
    {
        try
        {
            var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(first));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(second));
            // Windows native CLI paths are case-insensitive. Test parent/descendant relations both ways.
            bool Within(string child, string root) => child.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                child.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            return !Within(a, b) && !Within(b, a);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    // An invalid optional slot cannot disable either existing runtime. The new slot itself fails closed
    // if any configured peer path intersects it, even if that peer is disabled or absent at startup.
    internal static bool NewSlotIsolated(IConfiguration config, string prefix, string workingDirectory, string nativeHome)
    {
        if (!Disjoint(workingDirectory, nativeHome)) return false;
        // Victor is the newest optional slot: validate it against all previous slots,
        // but an invalid Victor configuration must never disable an earlier employee.
        foreach (var other in new[] { "Claude", "Codex", "SamClaude", "KittyCodex" })
        {
            if (other == prefix) continue;
            foreach (var key in new[] { "WorkingDirectory", "Home", "ConfigDirectory" })
            {
                var path = config[$"VirtualOffice:{other}:{key}"];
                if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                    (!Disjoint(workingDirectory, path) || !Disjoint(nativeHome, path))) return false;
            }
        }
        // Steve uses the installed user's default Claude directory. Do not point either new slot
        // into default account state, even when Steve or Anna has not yet been configured.
        foreach (var userHome in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     Environment.GetEnvironmentVariable("HOME"), Environment.GetEnvironmentVariable("USERPROFILE") })
        {
            if (string.IsNullOrWhiteSpace(userHome) || !Path.IsPathFullyQualified(userHome)) continue;
            foreach (var name in new[] { ".claude", ".codex" })
            {
                var path = Path.Combine(userHome, name);
                if (!Disjoint(workingDirectory, path) || !Disjoint(nativeHome, path)) return false;
            }
        }
        return true;
    }

    internal static string ConsultationInstruction(string agentId)
    {
        var peers = new[] { "anna (архитектор)", "steve (техлид)", "sam (PM)", "kitty (PO)",
            "squirry (аналитик)", "victor (разработчик)", "foxy (ревьюер)", "luis (QA)" };
        return "Если для следующего шага действительно нужно мнение коллеги, после основного текста добавь ровно одну последнюю строку " +
            "OFFICE_CONSULTATION: {\"to\":\"id\",\"question\":\"конкретный вопрос\"}. Допустимые ID: " +
            string.Join(", ", peers.Where(peer => !peer.StartsWith(agentId + " ", StringComparison.Ordinal))) +
            ". Вопрос до 1000 символов; без секретов и приватного контекста. Это только предложение, владелец решает отправить ли его; " +
            "не утверждай, что сообщение доставлено. Если консультация не нужна, не добавляй строку.";
    }
}
