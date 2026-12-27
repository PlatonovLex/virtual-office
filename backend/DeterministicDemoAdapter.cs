namespace VirtualOffice.Api;

/// <summary>Scripted fixture for testing the office projection, not an AI integration.</summary>
public sealed class DeterministicDemoAdapter : IAgentRuntimeAdapter
{
    public string Id => "demo-script-v1";
    public string Provider => "Demo (сценарий, не ИИ)";
    public bool IsSimulation => true;

    public RuntimeInstruction? Next(string runtimeId, int step)
    {
        if (runtimeId != Id)
            throw new InvalidOperationException("The requested runtime is not bound to this adapter.");
        return step switch
        {
            0 => new("in_progress", "sam", "victor", "ДЕМО: Виктор, приступай к проверке сценария локального офиса.", "task.assigned"),
            1 => new(null, "victor", "steve", "ДЕМО: Стив, уточни порядок технической проверки.", "consultation.requested"),
            2 => new(null, "steve", "anna", "ДЕМО: Анна, подтвердим границы SQLite-проекции.", "consultation.requested"),
            3 => new(null, "anna", "steve", "ДЕМО: Предлагаю сохранять состояние и события атомарно.", "message.sent"),
            4 => new(null, "steve", "victor", "ДЕМО: Проверяем короткие транзакции записи и восстановление.", "message.sent"),
            5 => new("review", "victor", "foxy", "ДЕМО: Передаю сценарий на независимое ревью.", "review.requested"),
            6 => new(null, "foxy", "luis", "ДЕМО: В сценарии ревью завершено; передаю QA.", "message.sent"),
            7 => new(null, "luis", "sam", "ДЕМО: Проверка сценария завершена. Это не результаты настоящих тестов.", "message.sent"),
            8 => new("done", "sam", "kitty", "ДЕМО: Сценарий завершён; реальная приёмка продукта не проводилась.", "message.sent"),
            _ => null
        };
    }
}
