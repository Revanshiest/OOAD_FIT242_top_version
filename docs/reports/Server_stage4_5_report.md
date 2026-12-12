# Отчёт по реализации этапов 4–5 сервера: надёжность, placement и миграция

## 1. Краткое резюме
По техническому заданию [Server_task.md](../tasks/Server_task.md) реализованы этапы 4 и 5 в in-process объёме: мягкая/жёсткая остановка с дренажем очередей, watchdog зависших игр, rate-limit сессий, таблица размещения игр по шардам с резервом, двухфазная миграция через marker в локальной очереди и расчёт размера пула воркеров. Реальные OS-потоки на каждый шард, сокетный хост и горячий переезд живого контекста между серверами остаются host/infrastructure-шагами поверх готовых сервисов.

## 2. Этап 4: надёжность и жизненный цикл

### [RateLimiter.cs](../../Server/RateLimiter.cs)
Скользящее окно по ключу `gameId:sessionId`: после исчерпания лимита новые намерения отклоняются до наступления следующего окна. Часы инъектируются, поэтому тесты детерминированы. В `EndpointService` лимит проверяется после дедупликации и уже найденного дубликата: повтор ранее принятого `messageId` не тратит квоту и не блокируется лимитом.

### EndpointService: приём и остановка
- Добавлены `StopAccepting()` / `ResumeAccepting()` и флаг `IsAccepting`.
- После остановки новые команды получают `Overloaded` до проверки сессии и схемы: Endpoint не тратит работу на сообщения, которые всё равно не будут исполняться.
- Добавлен вид ошибки `RateLimited`, HTTP-адаптер маппит его в `429`.

### [GameWatchdog.cs](../../Server/GameWatchdog.cs)
Watchdog проверяет игры с ожидающими командами: если с момента последнего прогресса (`GameContext.LastProgressAt`) прошло больше таймаута, игра считается потерянной и удаляется вместе с её сессиями через `SessionService.RemoveGame`. Прогресс обновляется при создании игры и каждом захвате снимка. Игры без ожидающих команд watchdog не трогает.

### [SessionService.cs](../../Server/SessionService.cs)
- `RemoveGame(gameId)` удаляет игру и все её сессии одним проходом по реестру сессий.
- `CaptureGame` обновляет `LastProgressAt` через injected-часы.
- Конструктор получил необязательную привязку к placement-сервису: при создании игры он заранее резервирует шард до добавления контекста.

### [ServerRuntime.cs](../../Server/ServerRuntime.cs)
Синхронный drain-цикл: `Stop(timeout)` прекращает приём, затем повторяет Router+Scheduler, пока входная очередь и локальные очереди игр не опустеют. Если дедлайн истёк раньше, выставляется `IsHardStopped` и возвращается `TimedOut`. Фоновий цикл со сном между проходами остаётся хосту.

## 3. Этап 5: placement, миграция и размер пула

### [GamePlacementService.cs](../../Server/GamePlacementService.cs)
Таблица размещения игр по шардам:
- `Assign` выбирает наименее загруженный нерезервный шард с учётом лимита игр на шард; последний шард — резерв и используется только когда регулярные полны;
- повторное размещение и переполнение всех шардов — явные `InvalidOperationException`;
- `BeginMigration` переводит игру в `Migrating` с proxy-target, запрещает цепочки миграций и переезд на занятый/текущий шард;
- `CompleteMigration` атомарно переключает игру на целевой шард и убирает proxy.

### Миграция через marker в Scheduler
`GameScheduler` перехватывает дескриптор `__migration__` до обычного исполнителя и завершает миграцию ровно в FIFO-позиции marker’а внутри локальной очереди игры. Команды до marker’а исполняются до переключения placement, команды после — после. Если placement-сервис не подключён, marker фиксируется как execution failure, а не роняет проход.

### [ServerOptions.cs](../../Server/ServerOptions.cs)
Единый шов конфигурации старта с дефолтами ТЗ: Scheduler, Router, ThreadQueue, DiffLog, Sessions и Limits. Файл конфигурации пока не читается — это сделает composition root хоста; сервисы уже получают параметры конструкторами.

### WorkerPoolSizer
Чистая функция размера пула: при пустой очереди — минимум, далее — потолок от `queued / (capacity * 0.75)` с клампом в `[minWorkers, maxWorkers]`. Реальные потоки по этому размеру поднимает host; sizer только решает, сколько их нужно.

## 4. Применённые паттерны и SOLID
- **Producer-Consumer продолжается:** Runtime дренит тот же конвейер Router → локальные очереди → Scheduler.
- **State/Guard:** placement хранит состояние миграции и запрещает невалидные переходы.
- **Strategy:** часы, активатор scope, resolver команд и лимиты инъектируются; watchdog и sizer — чистые политики поверх реестров.
- **SRP:** rate-limit отдельно от endpoint, watchdog отдельно от сессий, placement отдельно от исполнения, runtime только дренит.
- **OCP:** новые лимиты и пороги — конфигурацией и новыми политиками, а не правкой цикла Scheduler.
- **LSP:** placement, limiter и watchdog работают через свои контракты с фейковыми часами/сервисами в тестах без изменения наблюдаемого поведения вызывающих.
- **ISP:** producer/consumer очереди, узкие конструкторные зависимости сервисов.
- **DIP:** Endpoint зависит от `RateLimiter` и producer-интерфейса, Scheduler — от placement как опциональной политики, а не от потоков и сокетов.

## 5. Тесты и покрытие

### Тестовые наборы
- [RateLimiterTests.cs](../../GameTest/ServerTests/RateLimiterTests.cs) — лимит по ключу и окну, независимость ключей, guard clauses.
- [GameWatchdogTests.cs](../../GameTest/ServerTests/GameWatchdogTests.cs) — удаление только протухшей игры с pending-командами, сохранение свежей игры, guard clauses.
- [ServerRuntimeTests.cs](../../GameTest/ServerTests/ServerRuntimeTests.cs) — полный дренаж при soft stop, отказ новым постам после остановки, hard timeout при самовоспроизводящейся очереди, guard clauses.
- [GamePlacementServiceTests.cs](../../GameTest/ServerTests/GamePlacementServiceTests.cs) — распределение по наименее загруженным шардам, резерв, переполнение, двухфазная миграция и запрещённые переходы, sizer и его guard clauses.
- Дополнены [EndpointServiceTests.cs](../../GameTest/ServerTests/EndpointServiceTests.cs) (rate-limit, duplicate после лимита, stop/resume), [GameSchedulerTests.cs](../../GameTest/ServerTests/GameSchedulerTests.cs) (marker в FIFO и marker без placement), [SessionServiceTests.cs](../../GameTest/ServerTests/SessionServiceTests.cs) (RemoveGame, placement при создании, scope factory) и [ServerHttpAdapterTests.cs](../../GameTest/ServerTests/ServerHttpAdapterTests.cs) (`429`).

### Результаты запуска
- `dotnet format --verify-no-changes` — без замечаний;
- `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line` — **215 тестов пройдено, 0 упало**;
- покрытие `SpaceBattle.Lib` и `SpaceBattle.Server` — по 100% line / branch / method.

## 6. Отложено за скобками этапов 4–5
- Реальный пул OS-потоков: по одному входному потоку и очереди на шард, маршрутизация между ними.
- Сокетный хост на порту и загрузка `ServerOptions` из файла конфигурации.
- Production-связка scope factory и resolver’а команд с IoC/generated-регистрациями в composition root.
- Горячий переезд живого `GameContext` между серверами: снимок и журнал уже сериализуемы, но живые `IUObject` между процессами не переносятся.
- Адаптивный квант Scheduler по нагрузке и watchdog-история поверх `LastProgressAt` одной временной метки.

## 7. Изменённые файлы
- `Server/ServerOptions.cs` (новый)
- `Server/RateLimiter.cs` (новый)
- `Server/GameWatchdog.cs` (новый)
- `Server/GamePlacementService.cs` (новый)
- `Server/ServerRuntime.cs` (новый)
- `Server/ServerEndpointException.cs`
- `Server/GameContext.cs`
- `Server/SessionService.cs`
- `Server/EndpointService.cs`
- `Server/GameScheduler.cs`
- `Server/ServerHttpAdapter.cs`
- `GameTest/ServerTests/ServerOptionsTests.cs` (новый)
- `GameTest/ServerTests/RateLimiterTests.cs` (новый)
- `GameTest/ServerTests/GameWatchdogTests.cs` (новый)
- `GameTest/ServerTests/GamePlacementServiceTests.cs` (новый)
- `GameTest/ServerTests/ServerRuntimeTests.cs` (новый)
- `GameTest/ServerTests/EndpointServiceTests.cs`
- `GameTest/ServerTests/SessionServiceTests.cs`
- `GameTest/ServerTests/GameSchedulerTests.cs`
- `GameTest/ServerTests/ServerHttpAdapterTests.cs`
