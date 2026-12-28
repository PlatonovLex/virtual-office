namespace VirtualOffice.Api;

/// <summary>Repeatable fixture, never claims real AI work or an independent review.</summary>
public sealed class DeterministicExecutionAdapter : IAgentExecutionAdapter
{
    public string Id => "demo-script-v1";
    public string Provider => "Demo (сценарий, не ИИ)";
    public bool IsSimulation => true;

    public async Task<AgentExecutionResult> ExecuteAsync(AgentExecutionRequest request, CancellationToken cancellationToken)
    {
        if (request.EngineeringCodeContext is not null || request.IsEngineeringRevision || request.EngineeringPrReview is not null || request.EngineeringDocumentContext is not null || request.EngineeringReviewContext is not null)
            return new("failed", "Инженерная работа не может выполняться в DEMO.");
        // Delays/faults are deliberately part of the fixture; only first attempts fail so recovery is testable.
        var title = request.Task.Title;
        if (request.Attempt == 1 && title.StartsWith("[demo:timeout]", StringComparison.OrdinalIgnoreCase))
            await Task.Delay(Timeout.Infinite, cancellationToken);
        var slow = title.StartsWith("[demo:slow]", StringComparison.OrdinalIgnoreCase);
        await Task.Delay(slow ? 3000 : 120, cancellationToken);
        if (request.Attempt == 1)
        {
            if (title.StartsWith("[demo:quota]", StringComparison.OrdinalIgnoreCase))
                return new("quota", "ДЕМО: имитация исчерпания квоты. Реальный провайдер не вызывался.");
            if (title.StartsWith("[demo:unavailable]", StringComparison.OrdinalIgnoreCase))
                return new("unavailable", "ДЕМО: имитация недоступности провайдера.");
            if (title.StartsWith("[demo:failure]", StringComparison.OrdinalIgnoreCase))
                return new("failed", "ДЕМО: имитация ошибки исполнения.");
        }

        if (request.IsConsultation)
            return new("succeeded", "ДЕМО: адресный вопрос получен. Это тестовый ответ для проверки маршрута консультации, а не мнение AI или архитектора.",
                "demo-session:" + request.Agent.Id);

        var (recipient, text) = request.Agent.Id switch
        {
            "kitty" => ("sam", "ДЕМО: передаю продуктовую инициативу для планирования."),
            "sam" => ("victor", "ДЕМО: направляю учебную задачу разработчику."),
            "victor" => ("foxy", "ДЕМО: отправляю итог сценария на ревью; реальный код не менялся."),
            "foxy" => ("sam", "ДЕМО: сценарная стадия ревью завершена. Это не независимое ревью реальной работы."),
            _ => ("sam", "ДЕМО: передаю отчёт о сценарной работе.")
        };
        return new("succeeded", $"ДЕМО: {request.Agent.Name} выполнил сценарный шаг по задаче «{title}». " +
            "Это детерминированный тест, не результат AI/инженерного исполнения.",
            "demo-session:" + request.Agent.Id, recipient, text);
    }
}
