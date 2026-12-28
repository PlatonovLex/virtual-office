# Runtime adapters — V4 (Claude Code + DEMO)

## Статус

Автоматический worker работает только в режиме **DEMO**. `IAgentExecutionAdapter` — начальный асинхронный контракт для отдельного запуска сотрудника: стабильные ID запуска/сотрудника/задачи, попытка, контекст, необязательный session reference, структурированный результат. В V4 добавлен отдельный явный запуск Claude Code. Это не полная реализация концептуального runtime protocol из Core Design.

## Claude Code — Стив (V4, 2026-12-24)

Founder выбрал Claude Code и закрепил его за ролью техлида Стива. Runtime ID `claude-code-sonnet-v1`, фиксированная модель `claude-sonnet-4-6`. Это локальный установленный CLI, не новая API-интеграция; параметры запуска сверены с установленным CLI 2.1.144 и [официальным CLI reference](https://code.claude.com/docs/en/cli-reference). Привязка происходит один раз по явному действию в окне «Исполнение». Старый демонстрационный контекст/сессия остаются в истории; записи `scripted-demo` никогда не передаются новому реальному провайдеру. Нельзя перепривязать реального сотрудника к другому AI; смена исполнителя задачи остаётся отдельной операцией.

**Фактический доступ (2026-12-25):** после повторного входа Founder первый настоящий запуск через API оркестратора и установленный Claude Code успешно вернул `READY`. В ограниченной среде запуска файл нативной истории не появился, и `--resume` не прошёл. В обычном пользовательском Windows PowerShell оба реальных вызова успешно завершились, в том числе после перезапуска backend. Read-only проверка SQLite подтвердила два `succeeded`, два завершённых рабочих элемента/два `claude-code` checkpoint и один и тот же session UUID. Найден ровно один соответствующий нативный `.jsonl` с обоими последовательными запросами/ответами под этим session ID. **Нативное продолжение сессии проверено.** Последняя проверка исходного теста, требовавшая дословно повторить непрозрачный контрольный маркер, не прошла: Стив явно отказался, интерпретировав запрос как prompt injection. Это не свидетельствует о потере локальной истории. Отдельное семантическое воспроизведение конкретного факта пока не принято. Ключи/токены не читаются напрямую и не хранятся в офисе. `available` означает конфигурацию, не гарантию успешного входа или возобновления сессии.

**Проверка семантической памяти:** `Test-Virtual-Office-Claude.cmd` или `powershell.exe -NoProfile -File qa/run-claude-live-check.ps1 -ConfirmLive` из обычного пользовательского терминала. В исправленном тесте нормальный рабочий сценарий: согласованный показатель p95 latency выносится в acceptance criterion следующей задачи; если показатель уже содержится в локальном checkpoint, проверка памяти считается неоднозначной. Нативный resume и семантический ответ оцениваются отдельно. Политика безопасности Стива не ослаблена. Новый сценарий проверен синтаксически, но ещё не выполнялся с реальной моделью. Максимум два явных реальных вызова, с подтверждением возможного расхода квоты, новый disposable DB/порт 15217, без пользовательских данных. Нативный resume принят; VO-004/011 остаются In Progress по независимому переносимому контексту, семантической проверке и инструментам.

### Локальный запуск

1. Закрыть текущую копию сервера (Ctrl+C в окне запуска). Запустить `Start-Virtual-Office-Claude.cmd` (или `scripts/Start-Office.ps1 -ClaudeCode`). Обычный launcher оставляет внешний capability выключенным, если конфигурация не задана явно.
2. Открыть офис, «Исполнение», остановить DEMO-worker и нажать привязку Стива к Claude Code. Это фиксированная операция, не отправляет запрос модели. Создать для него карточку и элемент очереди, выбрать конкретный элемент и явно подтвердить вызов Claude Code. Содержимое задачи и ограниченный контекст Стива передаются внешней модели; не добавлять секреты или конфиденциальные материалы без разрешения.
3. Доступ через `VirtualOffice:Claude:Enabled`, `Executable` (абсолютный путь доверенного native `.exe`), `WorkingDirectory` (пустой отдельный каталог). Launcher сам разрешает путь установленного native CLI и создаёт `backend/data/claude-steve-workspace`. Не помещать туда проектные файлы. Конфигурация не доказывает действительность авторизации.

### Границы контракта

- ProcessStartInfo.ArgumentList, без shell; текст в stdin, JSON stdout. Фиксированная модель, один ход, `--tools ""`, пустая строгая MCP-конфигурация, запрет MCP tools, hooks отключены, slash commands и Chrome выключены. Это ограничения CLI, **не OS sandbox**. В V4 не предоставляется доступ к коду, файлам, терминалу и shell. Среда внешних Anthropic API-key/endpoint overrides удаляется у дочернего процесса; используется существующая авторизация CLI. Вывод bounded, stderr и ошибки не сохраняются дословно.
- Данные: инструкция роли, задача (название/описание), последние до 20 записей только Стива с origin manual/claude-code, максимум 16 000 символов истории. Результат — текст до 4000 символов; реальное code review, изменение файлов, автоназначение, автоматические сообщения и перевод карточки в Done не подразумеваются.
- Первый успешный ответ подтверждает строго заданный UUID сессии, последующие явные запуски используют `--resume` с последним успешно сохранённым UUID. SessionRef хранится внутренне, не показывается в UI/API. Возобновление требует сохранности локальных данных самого Claude Code. Неизвестный исход и сбой блокируют элемент; новый запуск только после явного решения, не автоматический. Если первый внешний запуск не успел сохраниться, его native session может остаться неизвестной локальному офису.
- Установлен один активный dispatch, дедлайн CLI 85 с, orchestration 90 с, lease 120 с. V8.6: CLI `--max-budget-usd 1.00` по умолчанию отдельно у Стива и Сэма. Переопределения `VirtualOffice:Claude:MaxBudgetUsd` и `VirtualOffice:SamClaude:MaxBudgetUsd` (env `VirtualOffice__Claude__MaxBudgetUsd`, `VirtualOffice__SamClaude__MaxBudgetUsd`), десятичное число USD от 0.01 до 10.00 с точностью до цента; невалидное явное значение отключает соответствующий слот. Это клиентский расчётный бюджет для остановки одного запуска, а не лимит токенов или размер списания с подписки; статус `budget` отличен от `quota`, бюджет виден в `/api/runtime`/Исполнение. Автоматические повторы и модель fallback отключены. Реальный автоматический worker не запускается.
- Старый демонстрационный API не имитирует уже привязанного Стива; отдельный DEMO-worker не выбирает задачи Стива. Результаты реального вызова имеют origin `claude-code` без выдачи симуляции за работу.

### Проверки

`scripts/Test-RuntimeAdapter.ps1` включает 19 групп CLI parser/config/preflight без запуска настоящего CLI, включая отказ при неверной сессии, чужом контексте, ошибке/квоте/таймауте и истёкшем OAuth. Сквозная проверка интеграции `qa/run-claude-isolated.ps1`: 12 групп PASS на отдельном фиктивном native CLI и disposable SQLite, в том числе сохранение и возобновление fixture session после рестарта, отсутствие передачи чужого контекста, отсутствие повторного вызова после аварии. Не является успешной проверкой авторизации или реального ответа Claude. V3 runtime-регрессия и миграция V3→V4 тоже прошли.

## OpenAI-compatible (отдельный контракт V3, не включён)

`OpenAiCompatibleRuntimeAdapter` реализован как отдельный текстовый транспорт, но **намеренно не включён в рабочий реестр** конкретного офиса. Он не читает переменные с ключами, не инициирует сеть при старте и не присваивается существующим сотрудникам. Контрактные тесты подменяют транспорт внутри процесса; реальный API не использовался.

## Какой запрос поддерживается

- Один явно указанный HTTPS endpoint, заканчивающийся на `/chat/completions`; никакого автоматического выбора адреса или следования перенаправлениям.
- Одна явно закреплённая модель на экземпляр адаптера; runtime ID `openai-compatible-v1`. Конфигурацию уникальных connection binding и переход существующих демонстрационных сотрудников на реальные соединения необходимо согласовать и реализовать до использования.
- Текстовые `system`/`user` сообщения, последний ограниченный контекст **только этого сотрудника**, название и описание его задачи; проверяется соответствие runtime, agentId, contextId и назначенного исполнителя до отправки. Предел истории — последние 20 записей и не более 16 000 символов; при превышении предпочтение самым свежим записям. Ограничение вывода — 1024 токена в запросе, локально не более 4000 символов с отметкой о сокращении.
- Секрет передаётся исключительно в Authorization header через настройку конструктора; его нельзя хранить в README, базе контекста, UI, журнале или репозитории. Данные ответа и ошибки провайдера могут быть чувствительны; наружу возвращаются нормализованные статусы без тела ошибки.
- Нативные provider sessions, tool calling и внешние операции не поддержаны. Stateless-модель получает выбранные локальные checkpoints; наличие локальной памяти не означает полное восстановление внешней сессии. Необработанный или частичный ответ не считается успешным выполнением. Повтор платных запросов автоматически не выполняется.
- Нормализованные исходы: succeeded, failed, quota, timeout, unavailable. HTTP 429, auth 401/403, 5xx и дедлайны проверены на моках. Для реальных запросов нужно использовать CreateTransport() (без redirects/cookies) и управляемое время жизни HttpClient.

## Включение реального провайдера — отдельная точка согласования

Founder выбирает конкретный провайдер/модель, способ подключения (API или отдельно реализуемый агентный CLI), сотрудника, допустимый состав передаваемых данных и лимит расходов; проверяется фактический доступ. Не путать подписку пользовательского приложения с доступом к API. Затем создаётся уникальная фиксированная runtime binding, и только явно разрешённый запуск проходит к этому адаптеру. До включения реального worker требуется согласовать дедлайны и продление аренды (демонстрационная аренда рассчитана только на короткую симуляцию), идемпотентность и безопасное восстановление при неизвестном результате внешнего запроса. Нельзя незаметно заменить модель у существующего реального сотрудника. При отказе — блокировка или передача задачи другому сотруднику с отдельным контекстом.

Поддержка различных провайдеров через совместимый протокол проверяется отдельно: общий формат API не гарантирует поддержку конкретной модели или тарифа. Референс формата: https://api-docs.deepseek.com/api/create-chat-completion/ (совместимость и доступ самого DeepSeek не проверялись). Самостоятельный CLI-адаптер Claude Code реализован в V4 (см. выше), отдельный Anthropic API и реальные инструменты разработчика пока впереди.

## Проверка без сети

Из корня: `.\scripts\Test-RuntimeAdapter.ps1` — изолированная офлайн-сборка и контрактный тест с подставным HttpMessageHandler. Не запускает рабочий офис, не открывает порты, не использует пользовательскую SQLite и не требует настоящих API-ключей.


## V5 — структурированные консультации

Дополнение к V4: успешный обычный запуск Claude Code может завершаться единственной строкой OFFICE_CONSULTATION: {"to":"anna","question":"..."}. Принимается только строгий JSON с допустимым адресатом, не равным инициатору; обычный текст и некорректный протокол не инициируют действия. Предложение сохраняется отдельно; только явное подтверждение Founder создаёт задание и сообщение. Успешный ответ адресата передаётся инициатору с меткой происхождения и без копирования полного контекста другого сотрудника. DEMO-ответ не является мнением реальной модели. Консультация не допускает вложенных предложений и передачи другому сотруднику; исходная задача не возобновляется автоматически. Никаких автоматических платных вызовов. Native fake CLI, контракт и отдельная SQLite прошли проверку; реальная связка двух AI не проверялась.



## V6 — OpenAI Codex CLI / Анна

- Runtime codex-cli-v1, модель gpt-6.2-sol, постоянное закрепление только Anna (anna). Отдельный CODEX_HOME в backend/data/codex-anna-home и пустой рабочий каталог; Login-Anna-Codex.cmd выполняет официальный ChatGPT login и login status, использует локальное файловое хранилище CLI. Никогда не копировать auth.json и не включать backend/data или сессионные файлы в архив. Start-Virtual-Office-Agents.cmd включает Стива и Анну; без Codex используется прежний launcher.
- codex exec JSONL: thread.started / turn.started / completed agent_message / turn.completed, resume строго по session ID; вывод reasonings не сохраняется. Все внешние запуски требуют явного выбранного workItemId. Глобальные OPENAI_/CODEX_/CHATGPT_ переменные исключаются, без API key и без fallback. Стадия текстовых консультаций: read-only, отключение shell, MCP, hooks, web search, agents, goals; результат с активностью инструментов отклоняется. Это ограничения CLI, не доказанная ОС-изоляция. 
- Контекст персональный: собственного сотрудника, ручные записи и реальные ответы коллег; DEMO исключён. Запрос адресату передаёт только вопрос/название задачи. Нативный session handle скрыт из публичного API. После успешного реального ответа ContinueConsultation идемпотентно возвращает исходный work item в очередь; отдельное согласие на реальный запуск. 
- Локальный fixture/contract протестирован; реальный CLI отсутствует в PATH, OAuth и фактическая совместимость текущей версии CLI/модели ожидают пользовательской проверки. Ссылки: https://developers.openai.com/codex/noninteractive, https://developers.openai.com/codex/cli/reference, https://learn.chatgpt.com/docs/config-file/config-reference.



### V6.0.1 — совместимость Windows PowerShell 5.1 (2026-12-25)

В пользовательском запуске обнаружены две ошибки bootstrap: .NET Framework не содержит IsPathFullyQualified; переменная $home конфликтует с автоматической $HOME. Исправлены проверка абсолютного Windows-пути и имена переменных. На реальном Windows PowerShell 5.1.26100.9444 найден установленный Codex CLI 0.180.0 (npm). Скрипт Start-Office.ps1 -ClaudeCode -Codex успешно собрал и запустил backend на изолированном порту 15231 с отдельной SQLite, модели не вызывались; процесс остановлен. HTTP-проверка из отдельного инструментального процесса истекла по тайм-ауту. Проверка login status из ограниченного окружения не прошла из-за Access is denied при канонизации CODEX_HOME; отдельный auth.json пока не обнаружен. Требуется повторить Login-Anna-Codex.cmd в пользовательской консоли, затем Start-Virtual-Office-Agents.cmd. Рабочая БД не менялась.


## V7 — личное сообщение владельца

POST /api/chat/{agentId} с clientTurnId UUID и text (до 3000 символов) — явное согласие на один вызов постоянного AI сотрудника. Пока поддерживаются только привязанные Steve/Claude и Anna/Codex. Запись owner_chat_turns связывает личное сообщение с внутренней durable work/run, скрытой от board/queue. Повтор одного clientTurnId с тем же текстом возвращает сохранённый результат, не повторяя модель; другой текст отклоняется. Хранится персональный диалог, ответ/ошибка, origin, контрольная запись контекста и прежняя native session reference. Reload не отменяет принятый запрос; при падении он блокируется без replay. Один активный dispatch; ошибку/квоту показываем пользователю, не переключаем сотрудника на другую AI. Модель получает указание отвечать естественно и не выдавать текст за выполненную работу. Вызов коллеги, реальный доступ к проекту и автоматическое создание поручений в backlog пока не автоматизированы.

## V8.3 — статистика usage и согласованные следующие runtime slots

`AgentExecutionResult.Usage` содержит nullable raw counters и нормализованный total. Claude Code: `usage.input_tokens`, `output_tokens`, `cache_read_input_tokens`, `cache_creation_input_tokens`; для полного total нужны все четыре. Codex: usage итогового `turn.completed`, input уже включает cached input, output включает сообщённый reasoning, total = input + output. Не складывать cached/reasoning повторно. Достоверные частичные счётчики сохраняются; без подтверждённого total он null. Ошибка, таймаут, повреждённый JSON или отсутствие usage не обнуляют расход. Фикстуры проверяют парсинг без реальных вызовов, native live usage ещё требует наблюдения на обычном будущём запуске. Отчёт относится только к запускам офиса, не к account quota.

Founder утвердил Китти (Product Owner) → OpenAI Codex и Сэм (Project Manager) → Claude Code, независимо от Анны и Стива. Это решение о привязке, не доказательство подключения. Следующий срез: отдельные immutable runtime IDs, credential/config directories и native sessions, ролевой prompt/dispatch/binding, расширение интерфейса и тесты отсутствия передачи приватных контекстов; без копирования auth между сотрудниками и без автоматической смены AI.

## V8.4 — Kitty Codex, Sam Claude

Модель и runtime закрепляются за сотрудником, не за общей учётной записью. Старые runtime ID и их context/native session refs не переназначаются. Китти: `VirtualOffice:KittyCodex`, ID `codex-cli-kitty-v1`, отдельный `backend/data/codex-kitty-home` (auth.json), отдельный cwd. Сэм: `VirtualOffice:SamClaude`, ID `claude-code-sam-sonnet-v1`, отдельный `backend/data/claude-sam-config` (.credentials.json), отдельный cwd. Данные входят в существующий gitignore. `Setup-Product-Team.cmd` — явный операторский однократный запуск двух штатных login flows при отсутствии файлов, применение managed release и permanent bind. Альтернативно `Login-Kitty-Codex.cmd`, `Login-Sam-Claude.cmd` для отдельной авторизации. Не копировать auth/credentials из старых слотов, не использовать чужой native session. Slot metadata не доказывает действительность сессии, подписки или квоты. Если новый слот не готов, никакого вызова или замены модели; старые остаются доступны. Текстовые ограничения и usage нормализация прежние; продакшен вызовы Китти/Сэма не тестировались.

## V8.8 — Victor Codex

Founder выбрал Codex для разработчика Виктора. Отдельный `codex-cli-victor-v1`, конфигурация `VirtualOffice:VictorCodex:{Enabled,Executable,Home,WorkingDirectory}`, собственный `backend/data/codex-victor-home` и `codex-victor-workspace`; независимые native session и usage. `Setup-Victor-Codex.cmd` (или общее `Prepare-Virtual-Office-Engineering.cmd`) — однократная авторизация и явная постоянная привязка после готовности managed release. Запуск модели при bind или login не требуется. Контекст существующих сотрудников, persistent IDs и credential directories не меняются. До отдельной typed engineering execution команды Codex для Виктора имеют те же text-only ограничения: не редактируют проект, не выполняют shell/tests/push. Fake contract/isolated API проходят; реальный login/квота/вызов ещё не подтверждены.


## V8.17 — Foxy Claude Code

Foxy (Фокси) is the second developer and peer reviewer, with fixed `claude-code-foxy-sonnet-v1`, Claude Sonnet 4.6. Dedicated `VirtualOffice:FoxyClaude:{Enabled,Executable,ConfigDirectory,WorkingDirectory,MaxBudgetUsd}` and distinct `backend/data/claude-foxy-config`, empty `claude-foxy-workspace`. Authorize once using `Login-Foxy-Claude.cmd`; do not share or copy another employee's credentials or sessions. New slot fails closed on overlap with any earlier slot or default native home; earlier employee availability is unchanged. Manual permanent bind, own context/native resume, direct chat/text work, consultations and token usage; no real folder editing, PR publication, or automatic peer-review workflow through the text adapter. V8.16 approved PR stays with Steve. Login then managed restart and explicit binding; provider validity requires a real explicit request.

## V8.19 — typed source-code proposal

`EngineeringCodeContext` is distinct from ordinary chat, document review and revision. Only the bound Victor Codex and Foxy Claude slots accept it. The service supplies strictly bounded verified baseline records (`path`, `beforeSha256`, `content`), and expects exactly `{ "changes": [{ "path": "...", "content": "..." }] }`. No model-supplied tool call, command, Git ref, credential or arbitrary file read is authorized; native CLI working directories and session identity remain unchanged. Deadline 240s, outer grace 5s, work lease 330s. The service validates bytes and aggregate digest, persists the proposal separately, and applies only after explicit confirmation and another workspace verification. Token usage remains per invocation. No direct code/test execution or code PR publication by this adapter.
