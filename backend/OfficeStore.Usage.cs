using System.Globalization;
using Microsoft.Data.Sqlite;

namespace VirtualOffice.Api;

public sealed record AgentUsageRow(string AgentId, string Name, string RuntimeId, long RunCount,
    long KnownRunCount, decimal? TotalTokens, decimal? InputTokens, decimal? OutputTokens,
    decimal? CacheReadInputTokens, decimal? CacheWriteInputTokens, decimal? ReasoningOutputTokens);

public sealed record UsageReport(string Period, string TimeZone, string From, string To, AgentUsageRow[] Rows);

public sealed partial class OfficeStore
{
    private const string UsageTimeZone = "Asia/Tbilisi";

    // Usage is an accounting fact, not permission to commit a stale response. Even a
    // late/failed run may have reported usage; never retry or replace its record.
    private static void RecordRunUsage(SqliteConnection connection, SqliteTransaction tx,
        RuntimeRunView run, AgentTokenUsage? usage)
    {
        if (!RuntimeBindings.IsLive(run.RuntimeId) || usage is null) return;
        static long? Nonnegative(long? n) => n is >= 0 ? n : null;
        var values = new long?[] { Nonnegative(usage.InputTokens), Nonnegative(usage.OutputTokens),
            Nonnegative(usage.CacheReadInputTokens), Nonnegative(usage.CacheWriteInputTokens),
            Nonnegative(usage.ReasoningOutputTokens), Nonnegative(usage.TotalTokens) };
        if (values.All(n => n is null)) return;
        Execute(connection, tx, """
            INSERT INTO agent_run_usage(run_id,input_tokens,output_tokens,cache_read_input_tokens,
                cache_write_input_tokens,reasoning_output_tokens,total_tokens,recorded_at)
            VALUES($id,$input,$output,$read,$write,$reasoning,$total,$now)
            ON CONFLICT(run_id) DO NOTHING
            """, ("$id", run.Id), ("$input", values[0]), ("$output", values[1]),
            ("$read", values[2]), ("$write", values[3]), ("$reasoning", values[4]), ("$total", values[5]), ("$now", Now()));
    }

    public UsageReport ReportUsage(string? period)
    {
        period ??= "day";
        if (period is not ("day" or "week" or "month")) throw Bad("Период: day, week или month.");
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(UsageTimeZone); }
        catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.FindSystemTimeZoneById("Georgian Standard Time"); }
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        var start = period switch
        {
            "week" => today.AddDays(-((int)today.DayOfWeek + 6) % 7),
            "month" => new DateTime(today.Year, today.Month, 1),
            _ => today
        };
        var end = period switch { "week" => start.AddDays(7), "month" => start.AddMonths(1), _ => start.AddDays(1) };
        string Utc(DateTime value) => new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(value, zone)).ToString("O", CultureInfo.InvariantCulture);
        var from = Utc(start);
        var to = Utc(end);
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var rows = new Dictionary<(string Agent, string Runtime), UsageAccumulator>();
            // Include bound employees with no activity and historical real runtimes
            // in the period. Count finished attempts regardless of success; unknown
            // counts are not converted into zero. Group by immutable run binding.
            using (var cmd = Command(connection, tx, """
                WITH attempts AS (
                    SELECT id, agent_id, runtime_id FROM agent_runs
                    WHERE runtime_id IN ($claude,$codex,$kitty,$sam,$victor,$foxy,$luis) AND status<>'running'
                      AND created_at >= $from AND created_at < $to
                ), bindings AS (
                    SELECT id AS agent_id,runtime_id FROM agents WHERE runtime_id IN ($claude,$codex,$kitty,$sam,$victor,$foxy,$luis)
                    UNION SELECT agent_id,runtime_id FROM attempts
                )
                SELECT b.agent_id,a.name,b.runtime_id,r.id,u.total_tokens,
                    u.input_tokens,u.output_tokens,u.cache_read_input_tokens,
                    u.cache_write_input_tokens,u.reasoning_output_tokens
                FROM bindings b JOIN agents a ON a.id=b.agent_id
                LEFT JOIN attempts r ON r.agent_id=b.agent_id AND r.runtime_id=b.runtime_id
                LEFT JOIN agent_run_usage u ON u.run_id=r.id
                ORDER BY a.rowid,b.runtime_id,r.id
                """, ("$claude", RuntimeBindings.Claude), ("$codex", RuntimeBindings.Codex),
                    ("$kitty", RuntimeBindings.KittyCodex), ("$sam", RuntimeBindings.SamClaude), ("$victor", RuntimeBindings.VictorCodex), ("$foxy", RuntimeBindings.FoxyClaude), ("$luis", RuntimeBindings.LuisCodex), ("$from", from), ("$to", to)))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var key = (reader.GetString(0), reader.GetString(2));
                    if (!rows.TryGetValue(key, out var accumulator))
                        rows[key] = accumulator = new UsageAccumulator(key.Item1, reader.GetString(1), key.Item2);
                    if (!reader.IsDBNull(3)) accumulator.Add(reader);
                }
            }
            tx.Commit();
            return new UsageReport(period, UsageTimeZone, from, to, rows.Values.Select(row => row.View()).ToArray());
        }
    }

    // Stream a bounded calendar window, and add exact integer counts in decimal
    // rather than SQLite's 64-bit SUM (an extreme provider count must not break reporting).
    private sealed class UsageAccumulator(string agent, string name, string runtime)
    {
        private long _runs, _known;
        private readonly decimal?[] _counts = new decimal?[6];
        internal void Add(SqliteDataReader reader)
        {
            _runs++;
            if (!reader.IsDBNull(4)) _known++;
            for (var index = 0; index < _counts.Length; index++)
                if (!reader.IsDBNull(index + 4)) _counts[index] = (_counts[index] ?? 0) + reader.GetInt64(index + 4);
        }
        internal AgentUsageRow View() => new(agent, name, runtime, _runs, _known,
            _counts[0], _counts[1], _counts[2], _counts[3], _counts[4], _counts[5]);
    }
}
