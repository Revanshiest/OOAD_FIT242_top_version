# Отчёт: миграция игр, горизонтальное масштабирование и автобалансировщик

## 1. Задача

Довести сервер SpaceBattle до архитектуры, пригодной для роста нагрузки:

- полноценная миграция игры между шардами и между нодами без потери команд, состояния, сессий и истории результатов;
- горизонтальное масштабирование: несколько процессов-нод + gateway, маршрутизация по владельцу игры, балансировка и drain;
- автоматическая балансировка шардов по памяти, а не только по количеству игр;
- оптимизация памяти истории диффов.

## 2. Подход и паттерны

- **Thread confinement / Actor-like shard**: `GameContext` создаётся, исполняется и экспортируется только в потоке своего шарда; HTTP-слой работает через control-запросы и `GameResultStore`.
- **Ports & Adapters / DIP**:
  - `IGameEndpoint` — абстракция операций endpoint'а для `ServerHttpAdapter` (реализуют `EndpointService` и `ClusterRuntime`);
  - `IGameLifecycle` — создание/join игры для `EndpointService`;
  - `IClusterNodeTransport` — транспорт между gateway и нодами (`InMemoryClusterTransport`, `HttpClusterTransport`).
- **Strategy / OCP**:
  - `IGameStateCodec` — кодирование состояния при миграции (`DefaultGameStateCodec`);
  - `IGameStateSizeEstimator` — оценка памяти состояния;
  - `IShardPressurePolicy` / `IBalancingPolicy` — классификация давления и политика перебалансировки;
  - `IBalancingPolicy` можно расширять новыми стратегиями без правки runtime.
- **Collector / Store**: `GameResultStore` — единственный потокобезопасный владелец снапшотов/диффов и их байтового учёта.
- **Gateway / Proxy**: `ClusterRuntime` — единая точка маршрутизации, per-game gate, миграция с rollback.
- **Composition root**: `HostComposition`, `ServerHostApp`, `NodeHostApp`, `GatewayHostApp` собирают зависимости без бизнес-логики в Program.

## 3. Что реализовано

### Миграция

- `GameStateTransfer`: `GameStateSnapshot`, `GameObjectState`, `GameCommandState`, `GameSessionState`, `GameResultState`, `DefaultGameStateCodec`.
- `ShardedGameRuntime.ExportGame / ImportGame / MigrateGame`:
  - перенос объектов и свойств, оставшихся команд, снапшота/диффов/floor, сессий с токенами и курсорами;
  - маркер `__migration__` в FIFO-очереди шарда: команды до маркера исполняются на старом шарде;
  - удаление дублирующего `GameContext.DiffLog`;
  - откат состояния и placement при ошибке импорта.
- `ClusterRuntime.MigrateGame`:
  - `BeginMigration -> ExportGame -> ImportGame -> CompleteMigration`;
  - per-game gate; запросы во время миграции ждут, при таймауте — `503`;
  - `Rebalance()`, `DrainNode()`.

### Горизонтальное масштабирование

- `ClusterPlacementService`: владение `gameId -> (NodeId, ShardId)`, лимиты, регистрация/снятие нод, `Begin/Complete/CancelMigration`, `PlanRebalance`, `PlanDrainNode`.
- `GameNode`: нода с локальными `SessionService`, `GamePlacementService`, `ShardedGameRuntime`, `EndpointService`.
- `ServerHost` режимы `Standalone / Node / Gateway`:
  - node endpoints `/internal/...`;
  - gateway admin endpoints `/internal/cluster/...`;
  - `HttpClusterTransport` на `HttpClient`.
- Multi-process smoke: 2 ноды + gateway, создание/join/post/state, миграция между нодами, сохранение сессии, `stderr` пуст.

### Память и автобалансировщик

- `ShardMemoryBudget { SoftLimitBytes, HardLimitBytes, ReserveBytes }`, дефолты 20/25/5 МБ.
- Учёт памяти:
  - `GameContext.EstimatedBytes` (объекты + очередь);
  - `BoundedMessageQueue.EstimatedBytes`;
  - `GameResultStore.GetEstimatedBytes / GetDiffHistoryBytes`;
  - `ShardLoadSnapshot` с разбивкой по играм.
- `DiffLogOptions.MaxBytesPerGame`: вытеснение старых диффов по байтам с сохранением последнего; `GameDiffLog` возвращает вытесненные элементы / умеет удалять oldest.
- `ThresholdShardPressurePolicy` (`Normal / Soft / Hard`).
- `MemoryPressureBalancingPolicy`: выбирает горячий шард, переносит самую крупную подходящую игру, не переполняет target выше soft, учитывает reserve/hard, детерминированный tie-break, защита от бесконечного планирования.
- `ShardAutoBalancer.RunOnce()` + фоновый запуск по таймеру в gateway и standalone maintenance.
- `GET /internal/loads` (нода), `GET /internal/cluster/loads` (gateway), `ClusterRuntime.GetShardLoads()`, `GameNode.GetShardLoads()`, `ShardedGameRuntime.GetShardLoads()`.

## 4. Созданные / изменённые файлы

### Новые (Server)

- `Server/ClusterPlacementService.cs`
- `Server/ClusterRuntime.cs`
- `Server/ClusterTransport.cs`
- `Server/GameNode.cs`
- `Server/GameResultStore.cs`
- `Server/GameStateTransfer.cs`
- `Server/GameStateSizeEstimator.cs`
- `Server/ShardMemoryModels.cs`
- `Server/MemoryPressureBalancingPolicy.cs`
- `Server/ShardAutoBalancer.cs`
- `Server/RuntimeContracts.cs`
- `Server/ShardedGameRuntime.cs`

### Изменённые (Server)

- `Server/BoundedMessageQueue.cs`, `Server/GameContext.cs`, `Server/GameDiffLog.cs`, `Server/GamePlacementService.cs`, `Server/GameScheduler.cs`, `Server/PropertyBagObject.cs`, `Server/EndpointService.cs`, `Server/ServerHttpAdapter.cs`, `Server/ServerOptions.cs`, `Server/SessionService.cs`

### ServerHost

- Новые: `ClusterConfig.cs`, `GatewayHostApp.cs`, `HostComposition.cs`, `HttpClusterTransport.cs`, `IHttpHostApp.cs`, `NodeHostApp.cs`
- Изменённые: `Program.cs`, `ServerHostApp.cs`, `appsettings.json`

### Тесты (`GameTest/ServerTests/`)

- Новые: `ClusterPlacementServiceTests.cs`, `ClusterRuntimeTests.cs`, `GameResultStoreTests.cs`, `GameStateCodecTests.cs`, `GameStateSizeEstimatorTests.cs`, `MemoryPressureBalancingPolicyTests.cs`, `ShardAutoBalancerTests.cs`, `ShardMemoryAccountingTests.cs`, `ShardMemoryBudgetTests.cs`, `ShardedGameRuntimeMigrationTests.cs`, `ShardedGameRuntimeTests.cs`
- Изменённые: `EndpointServiceTests.cs`, `GamePlacementServiceTests.cs`, `GameSchedulerTests.cs`, `ServerOptionsTests.cs`, `SessionServiceTests.cs`

### Документация

- `docs/architecture/Server_overview.md` — наглядное описание текущего состояния сервера для людей и агентов.
- `docs/reports/Server_migration_cluster_balancer_report.md` — этот отчёт.

## 5. Проверки

- `dotnet format --verify-no-changes` — чисто.
- `dotnet build SpaceBattle.sln -c Release` — 0 ошибок, 0 предупреждений.
- `dotnet test` — **310 из 310** тестов пройдено.
- Покрытие: `SpaceBattle.Lib` — **100% / 100% / 100%**, `SpaceBattle.Server` — **100% / 100% / 100%** (line / branch / method).
- Live smoke: 2 node-процесса + gateway:
  - create/join/migrate/state/post работают;
  - `/internal/cluster/loads` показывает нагрузку шардов до и после миграции;
  - нагрузка и игра переехали с `node-a` на `node-b`;
  - `stderr` пуст.

## 6. Ограничения и следующие шаги

- инициализация игрового поля (пресеты/правила старта) — следующий доменный этап;
- квитанции по `messageId` и WebSocket/push — отложены;
- gateway/placement control-plane сейчас один процесс с in-memory таблицей; для production-нагрузки нужны репликация координатора/очередь и durable-хранилище состояния;
- нагрузка шарда считается по запросу суммированием по играм; при больших масштабах — инкрементальный кэш.
