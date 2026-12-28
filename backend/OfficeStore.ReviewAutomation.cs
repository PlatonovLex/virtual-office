namespace VirtualOffice.Api;

public sealed partial class OfficeStore
{
    internal bool EngineeringReviewAutomationEnabled()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var enabled = Equals(Scalar(connection, tx, "SELECT value FROM settings WHERE key='engineering_document_review_auto'"), "true");
            tx.Commit();
            return enabled;
        }
    }

    internal bool EngineeringReviewBindingsReady()
    {
        lock (_gate)
        {
            using var connection = Open();
            using var tx = connection.BeginTransaction(deferred: true);
            var count = Scalar(connection, tx, """
                SELECT COUNT(*) FROM agents WHERE
                  (id=$steve AND role='Tech Lead' AND runtime_id=$claude) OR
                  (id=$victor AND role='Developer' AND runtime_id=$codex)
                """, ("$steve", RuntimeBindings.ClaudeEmployee), ("$claude", RuntimeBindings.Claude),
                ("$victor", RuntimeBindings.VictorEmployee), ("$codex", RuntimeBindings.VictorCodex));
            tx.Commit();
            return count is long n && n == 2;
        }
    }

    internal bool SetEngineeringReviewAutomation(bool enabled) => Write((connection, tx) =>
    {
        var old = Equals(Scalar(connection, tx, "SELECT value FROM settings WHERE key='engineering_document_review_auto'"), "true");
        if (old != enabled)
        {
            Execute(connection, tx, "INSERT INTO settings(key,value) VALUES('engineering_document_review_auto',$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
                ("$value", enabled ? "true" : "false"));
            Event(connection, tx, "engineering.review.automation", null, RuntimeBindings.ClaudeEmployee, null,
                enabled ? "Владелец разрешил автоматическое инженерное ревью: один запрос Стива на подтверждённый документ Виктора."
                    : "Владелец остановил автоматическую передачу новых документов на ревью; принятый запуск не прерывается.", "manual");
        }
        return enabled;
    });
}
