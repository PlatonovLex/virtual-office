using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

// The pair is a task-level immutable choice, never inferred from subsequent
// availability, an AI response, or the currently active conversation.
internal sealed record EngineeringParticipants(string AuthorId, string AuthorRuntimeId,
    string ReviewerId, string ReviewerRuntimeId, string ReviewerRole, bool IsPeer)
{
    internal static EngineeringParticipants For(bool peerReview, string authorId) => (peerReview, authorId) switch
    {
        (false, RuntimeBindings.VictorEmployee) => new(RuntimeBindings.VictorEmployee, RuntimeBindings.VictorCodex,
            RuntimeBindings.ClaudeEmployee, RuntimeBindings.Claude, "Tech Lead", false),
        (true, RuntimeBindings.VictorEmployee) => new(RuntimeBindings.VictorEmployee, RuntimeBindings.VictorCodex,
            RuntimeBindings.FoxyEmployee, RuntimeBindings.FoxyClaude, "Developer", true),
        (true, RuntimeBindings.FoxyEmployee) => new(RuntimeBindings.FoxyEmployee, RuntimeBindings.FoxyClaude,
            RuntimeBindings.VictorEmployee, RuntimeBindings.VictorCodex, "Developer", true),
        _ => throw new OfficeApiException(409, "Engineering author/reviewer pair is not supported.")
    };
}

public sealed partial class OfficeStore
{
    private static EngineeringParticipants EngineeringPair(SqliteConnection c, SqliteTransaction tx, string taskId)
    {
        using var command = Command(c, tx, "SELECT author_id,author_runtime_id,reviewer_id,reviewer_runtime_id FROM engineering_peer_assignments WHERE task_id=$task", ("$task", taskId));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return EngineeringParticipants.For(false, RuntimeBindings.VictorEmployee);
        var pair = EngineeringParticipants.For(true, reader.GetString(0));
        if (pair.AuthorRuntimeId != reader.GetString(1) || pair.ReviewerId != reader.GetString(2) || pair.ReviewerRuntimeId != reader.GetString(3))
            throw new InvalidOperationException("Corrupt immutable engineering pair.");
        return pair;
    }

    private static bool EngineeringPairReady(SqliteConnection c, SqliteTransaction tx, EngineeringParticipants pair) =>
        Equals(Scalar(c, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role='Developer'", ("$id", pair.AuthorId)), pair.AuthorRuntimeId) &&
        Equals(Scalar(c, tx, "SELECT runtime_id FROM agents WHERE id=$id AND role=$role", ("$id", pair.ReviewerId), ("$role", pair.ReviewerRole)), pair.ReviewerRuntimeId);

    private static EngineeringParticipants ReserveEngineeringPair(SqliteConnection c, SqliteTransaction tx, EngineeringTaskView task, bool peerReview)
    {
        var pair = EngineeringParticipants.For(peerReview, task.AssigneeId);
        if (!peerReview) return pair;
        if (task.ProjectId != "virtual-office" || !EngineeringPairReady(c, tx, pair))
            throw Conflict("Both fixed developer runtimes must be bound for peer review.");
        if (FindEngineeringDocument(c, tx, task.TaskId) is not null ||
            Scalar(c, tx, "SELECT task_id FROM engineering_peer_assignments WHERE task_id=$task", ("$task", task.TaskId)) is not null)
            throw Conflict("The engineering workflow is already pinned; its review mode cannot be changed.");
        Execute(c, tx, """
            INSERT INTO engineering_peer_assignments(task_id,author_id,author_runtime_id,reviewer_id,reviewer_runtime_id,created_at)
            VALUES($task,$author,$authorRuntime,$reviewer,$reviewerRuntime,$now)
            """, ("$task", task.TaskId), ("$author", pair.AuthorId), ("$authorRuntime", pair.AuthorRuntimeId),
            ("$reviewer", pair.ReviewerId), ("$reviewerRuntime", pair.ReviewerRuntimeId), ("$now", Now()));
        Event(c, tx, "engineering.peer.pinned", pair.AuthorId, pair.ReviewerId, task.TaskId,
            "Fixed reciprocal peer reviewer selected for this engineering task.", "manual");
        return pair;
    }

    internal EngineeringParticipants GetEngineeringPair(string taskId)
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            _ = ReadEngineeringTask(connection, tx, taskId);
            var pair = EngineeringPair(connection, tx, taskId);
            tx.Commit();
            return pair;
        }
    }

    internal bool EngineeringPeerBindingsReady()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var ready = EngineeringPairReady(connection, tx, EngineeringParticipants.For(true, RuntimeBindings.VictorEmployee));
            tx.Commit();
            return ready;
        }
    }
}
