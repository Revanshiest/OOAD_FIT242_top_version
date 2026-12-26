# SpaceBattle Server — как устроен сервер сейчас

> Документ для людей и для агентов. Если нужно быстро понять, где что лежит,
> какие инварианты нельзя ломать и куда расширять сервер — начни с этого файла.
> Отчёт о последнем этапе работ: [`../reports/Server_migration_cluster_balancer_report.md`](../reports/Server_migration_cluster_balancer_report.md).

## 1. Коротко

Сервер — учебный игровой бэкенд SpaceBattle на C# / .NET 10:

- принимает HTTP-запросы (`POST /games`, `join`, `POST /messages`, `GET /state`);
- исполняет команды игр в изолированных **шардах** (отдельный поток + очередь + игры шарда);
- умеет **переносить игру между шардами и между нодами** без потери состояния, сессий и истории;
- собирает результаты в **`GameResultStore`**, клиент читает их polling-запросом;
- масштабируется **горизонтально**: gateway-процесс + несколько node-процессов, связанных по HTTP;
- считает приблизительную память шардов и **автоматически переносит игры** при давлении по памяти.

Ключевая идея: **`GameContext` одной игры всегда принадлежит ровно одному потоку-шарду**.
HTTP-потоки не читают и не меняют `GameContext` напрямую — они работают либо через
control-запросы в поток шарда, либо через потокобезопасный `GameResultStore`.

## 2. Режимы `ServerHost`

Режим задаётся секцией `Cluster:Mode` в конфиге (`ServerHost/appsettings.json` или аргументами командной строки):

| Режим | Класс | Что делает |
|---|---|---|
| `Standalone` | `ServerHostApp` | Один процесс: HTTP + локальный `ShardedGameRuntime` + watchdog/rate-limit/автобалансер локальных шардов. |
| `Node` | `NodeHostApp` | Рабочая нода кластера: `GameNode` + внутренние `/internal/...` endpoint'ы для gateway. |
| `Gateway` | `GatewayHostApp` | Точка входа кластера: маршрутизация на ноды, админ-эндпоинты, фоновый автобалансер. |

## 3. Общая схема

### 3.1. Кластер (рекомендуемый режим для масштабирования)

```text
┌────────────────────────── Клиент ──────────────────────────┐
│  HTTP: POST /games, /games/{id}/join, /messages, GET /state│
└────────────────────────────┬───────────────────────────────┘
                             v
┌──────────────────── Gateway-процесс ───────────────────────┐
│  ServerHttpAdapter                                         │
│      -> ClusterRuntime (IGameEndpoint)                     │
│           ├─ ClusterPlacementService: gameId -> Node/Shard │
│           ├─ per-game gate: запросы ждут миграцию          │
│           └─ IClusterNodeTransport (HTTP)                  │
│                                                            │
│  ShardAutoBalancer (по таймеру):                           │
│      GetShardLoads -> MemoryPressureBalancingPolicy        │
│      -> MigrateGame(gameId, target)                        │
└───────────────┬──────────────────────────────┬─────────────┘
                v                              v
┌──────── Node-процесс A ─────────┐  ┌──────── Node-процесс B ─────────┐
│ NodeHostApp (GameNode)          │  │ NodeHostApp (GameNode)          │
│  SessionService + Results       │  │  SessionService + Results       │
│  GamePlacementService (локально)│  │  GamePlacementService (локально)│
│  ShardedGameRuntime             │  │  ShardedGameRuntime             │
│    ├─ ShardWorker 0 (thread)    │  │    ├─ ShardWorker 0 (thread)    │
│    │    queue + router +        │  │    │    queue + router +        │
│    │    scheduler + games       │  │    │    scheduler + games       │
│    └─ ShardWorker 1 (thread)    │  │    └─ ShardWorker 1 (thread)    │
│  GameResultStore                │  │  GameResultStore                │
└─────────────────────────────────┘  └─────────────────────────────────┘
```

### 3.2. Внутри шарда: путь одной команды

```text
POST /messages
  -> Gateway: ServerHttpAdapter -> ClusterRuntime.PostMessage
       -> placement: gameId -> (ownerNode, ownerShard)
       -> transport.PostMessage(ownerNode)
  -> Node: EndpointService.PostMessage
       -> SessionService.Validate (session + token + TTL)
       -> CommandSchemaRegistry + CommandPayloadConverter
       -> dedup по (gameId, sessionId, messageId)
       -> RateLimiter
       -> ShardedMessageQueue (по gameId выбирает локальный шард)
       -> BoundedMessageQueue шарда (active/in-flight, bytes)
  -> ShardWorker (поток шарда):
       ProcessControlRequests
       -> MessageRouter: descriptor -> GameContext.TryEnqueue
       -> GameScheduler.RunPass(мои игры):
            один game scope активен
            до CommandsPerGamePerPass команд за проход
            GameCommandExecutor -> Ioc.Resolve("Commands.{Type}") -> Execute()
            ошибки -> BoundedCommandErrorLog
            CaptureGame -> GameResultStore.Publish
```

### 3.3. Путь чтения (polling)

```text
GET /games/{id}/state?after=N
  -> Gateway -> владелец игры
  -> Node EndpointService.GetState
       -> SessionService.Validate
       -> GameResultStore.GetSnapshot / TryGetSince
       -> SessionService.AcknowledgeVersion
            -> курсор сессии + подрезка diff-history по watermark
       -> 304 NotModified | 200 Diff | 200 Snapshot (fallback)
```

HTTP-чтение **не трогает `GameContext`**: только `SessionService` и `GameResultStore`.

## 4. Карта компонентов

### `Server/` — игровое ядро сервера

| Файл / класс | Ответственность |
|---|---|
| `ShardedGameRuntime.cs` | Многошардовый runtime: воркеры-шарды, очереди, миграция, загрузка шардов, create/join/export/import/migrate. |
| `ShardWorker` (внутри runtime) | Поток шарда: control-запросы, router, scheduler, локальные игры, export/import. |
| `GameContext.cs` | Состояние одной игры: объекты, локальная очередь, `CurrentSnapshot`, `LastProgressAt`, оценка памяти. |
| `GameScheduler.cs` | Квантование игр: до N команд на игру за проход, активация/восстановление IoC scope, обработка маркера миграции. |
| `MessageRouter.cs` | Раскладывает дескрипторы из очереди шарда в очереди игр, считает orphan/dropped. |
| `BoundedMessageQueue.cs` | Bounded FIFO с in-flight учётом, soft-limit, `ActiveCount`, `EstimatedBytes`. |
| `GameCommandExecutor.cs` | Резолвит `Commands.{CommandType}` через IoC и исполняет команду с аргументами и objectId. |
| `SessionService.cs` | Сессии/токены/курсоры, создание и restore игр/сессий, публикация capture в `GameResultStore`. |
| `GameResultStore.cs` | Потокобезопасный сборщик результатов: последний снапшот, bounded/byte-limited история диффов, оценка памяти. |
| `SnapshotBuilder / SnapshotValueConverter` | Строят видимые снапшоты и диффы по allowlist свойств. |
| `GameDiffLog.cs` | Ограниченный журнал диффов с watermark-floor и вытеснением oldest. |
| `GameStateTransfer.cs` | DTO состояния игры и `DefaultGameStateCodec` (перенос `Vector`, `MyAngle`, примитивов и т.д.). |
| `ServerEndpointException.cs` | Транспортно-нейтральные ошибки endpoint'а -> HTTP-статусы в адаптере. |
| `EndpointService.cs` | Валидация/дедуп/rate-limit/конвертация команд, делегирование `IGameLifecycle`, чтение состояния из store. |
| `ServerHttpAdapter.cs` | HTTP-роутинг и JSON, не знает об играх напрямую (работает через `IGameEndpoint`). |
| `RuntimeContracts.cs` | `IGameLifecycle`, `IGameEndpoint` — порты между слоями. |
| `GameNode.cs` | Нода: `SessionService + GamePlacementService + ShardedGameRuntime + EndpointService`. |
| `ClusterPlacementService.cs` | Кластерная таблица владения `gameId -> (NodeId, ShardId)`, миграция, лимиты, планы rebalance/drain. |
| `ClusterRuntime.cs` | Gateway-логика: маршрутизация, буферизация во время миграции, миграция/rollback, rebalance/drain, загрузка нод. |
| `ClusterTransport.cs` | `IClusterNodeTransport` + `InMemoryClusterTransport` для тестов. |
| `ShardMemoryModels.cs` | `ShardMemoryBudget`, `ShardLoadSnapshot`, `GameMemoryUsage`, `ThresholdShardPressurePolicy`. |
| `GameStateSizeEstimator.cs` | `IGameStateSizeEstimator` и приблизительная оценка размера состояния. |
| `MemoryPressureBalancingPolicy.cs` | Стратегия выбора игр для миграции по soft/hard-давлению и reserve. |
| `ShardAutoBalancer.cs` | Планирование + выполнение цикла перебалансировки. |

### `ServerHost/` — процессы и транспорт

| Файл | Ответственность |
|---|---|
| `Program.cs` | Выбор режима `Standalone / Node / Gateway`, Kestrel, fallback на `IHttpHostApp.HandleHttp`. |
| `ServerHostApp.cs` | Standalone composition root + maintenance (watchdog, rate-limit, локальный autobalancer). |
| `NodeHostApp.cs` | Node composition root + внутренние endpoint'ы. |
| `GatewayHostApp.cs` | Gateway composition root + админ-эндпоинты + фоновый autobalancer. |
| `HttpClusterTransport.cs` | `IClusterNodeTransport` поверх `HttpClient`. |
| `HostComposition.cs` | Инициализация IoC scope, property registrations, генерация адаптеров. |

## 5. Публичные и внутренние HTTP-маршруты

### Публичные (клиент)

| Метод и путь | Смысл |
|---|---|
| `POST /games` | Создать игру (`201`, `gameId`, `version`) |
| `POST /games/{id}/join` | Создать сессию + baseline snapshot (`200`) |
| `POST /messages` | Отправить команду (`202`, `messageId`, `duplicated`); заголовки `X-Session-Id`, `Authorization: Bearer ...` |
| `GET /games/{id}/state?after=N` | Polling: `304` / `200 Diff` / `200 Snapshot` |

### Внутренние node-endpoint'ы (`Cluster:Mode=Node`)

- `POST /internal/games` `{ gameId, shardId }`
- `POST /internal/games/{id}/join`
- `POST /internal/messages`
- `GET /internal/games/{id}/state?after=N`
- `GET /internal/games/{id}/snapshot`
- `POST /internal/games/{id}/export`
- `POST /internal/games/import` `{ shardId, state }`
- `GET /internal/loads`

### Админ gateway (`Cluster:Mode=Gateway`)

- `GET /internal/cluster/status` — ноды и число игр
- `GET /internal/cluster/loads` — нагрузки всех шардов
- `GET /internal/cluster/games/{gameId}` — placement игры
- `POST /internal/cluster/migrate` `{ gameId, nodeId, shardId }`
- `POST /internal/cluster/rebalance`
- `POST /internal/cluster/nodes/{nodeId}/drain`

## 6. Миграция игры

1. `ClusterRuntime.MigrateGame` берёт per-game gate, вызывает `placement.BeginMigration(gameId, target)`.
2. Запросы по этой игре, пришедшие на тот же gateway, ждут gate; с другого gateway видят статус `Migrating` и ждут до `migrationWaitTimeout`, затем `503`.
3. На ноде-источнике в очередь шарда ставится маркер `__migration__` **в общий FIFO с командами**: команды до маркера успевают исполниться на старом шарде.
4. Воркер на маркере:
   - достаёт оставшиеся команды игры;
   - кодирует объекты/свойства и команды в `GameStateSnapshot`;
   - экспортирует сессии и результаты (`SessionService.ExportSessions`, `GameResultStore.ExportGame`);
   - удаляет игру/сессии/результаты/локальный placement.
5. `transport.ImportGame(target, state)` импортирует состояние на целевой ноде (в потоке целевого шарда), затем `CompleteMigration` переводит владельца на target.
6. Если импорт упал — `CancelMigration` + импорт обратно на source (rollback).
7. После завершения gate отпускается: ожидавшие запросы уходят на нового владельца.

## 7. Память шардов и автобалансер

### Бюджет шарда

Каждый шард получает `ShardMemoryBudget`:

- `SoftLimitBytes` — давление `Soft`: автобалансер начинает искать перенос;
- `HardLimitBytes` — давление `Hard`: приоритетная миграция, при превышении — backpressure;
- `ReserveBytes` — запас на сериализацию/передачу/пиковые копии во время миграции.

Дефолты (`ShardOptions`): `20 MB / 25 MB / 5 MB`.

### Что считается

- `GameContext.EstimatedBytes`: объекты (`PropertyBagObject.Properties`) + локальная очередь команд.
- `BoundedMessageQueue.EstimatedBytes`: дескрипторы в очереди.
- `GameResultStore`: последний снапшот + история диффов (с ограничением `DiffLogOptions.MaxBytesPerGame`).
- Итог по шарду: `ShardLoadSnapshot { Address, UsedBytes, GameCount, QueueCount, DiffHistoryBytes, Budget, Games[] }`.

### Политика

`MemoryPressureBalancingPolicy`:

- источники: `Hard` раньше `Soft`, при равенстве — больше `UsedBytes`, затем детерминированный адрес;
- цель обязана остаться ниже `SoftLimit` после приёма игры и сохранить `ReserveBytes` внутри `HardLimit`;
- берётся самая крупная подходящая игра;
- если перенос невозможен — шард блокируется до следующего цикла (без бесконечного цикла).

`ShardAutoBalancer.RunOnce()` вызывается по таймеру в gateway/standalone maintenance.

## 8. Инварианты (не ломать)

1. **`GameContext` принадлежит одному потоку-шарду.** HTTP/монитор не читают и не меняют его напрямую.
2. **Единственный владелец истории диффов — `GameResultStore`** (не дублировать в `GameContext`).
3. **Команда перед миграцией** исполняется на старом шарде; маркер идёт в FIFO-очереди шарда.
4. **Сессии и результаты переезжают вместе с игрой**, иначе старые `sessionId/token` перестанут работать.
5. **Очередь шарда использует in-flight резервации**: `TryEnqueue` увеличивает `ActiveCount`, `Release` вызывается ровно один раз на команду/маркер/дроп.
6. **HTTP не вызывает `CaptureGame`** — версии растут только из потока шарда.
7. **Расширения — классами/стратегиями**, без `switch`/`if` по типам игр, команд, маршрутов или исключений в рукописном коде.
8. **Новый тип значения для миграции** = новый handler в codec/estimator (OCP), а не правка `GameContext`.

## 9. Конфигурация

`ServerHost/appsettings.json`:

```json
{
  "Server": {
    "Shards": {
      "ShardCount": 2,
      "MaxGamesPerShard": 1000,
      "MaintenanceIntervalSeconds": 10,
      "SoftLimitBytes": 20971520,
      "HardLimitBytes": 26214400,
      "ReserveBytes": 5242880
    },
    "Scheduler": { "CommandsPerGamePerPass": 1 },
    "Router": { "MessagesPerPass": 64 },
    "ThreadQueue": { "Capacity": 1000, "SoftLimit": 750 },
    "DiffLog": { "RetainedVersions": 1000, "MaxBytesPerGame": 1048576 },
    "Sessions": { "IdleTimeoutSeconds": 30 },
    "Limits": { "MaxMessageBytes": 65536 }
  },
  "Cluster": {
    "Mode": "Standalone",
    "NodeId": "node-a",
    "Nodes": []
  }
}
```

Пример запуска кластера (3 процесса):

```text
# node-a
dotnet SpaceBattle.Server.Host.dll --urls http://127.0.0.1:5101 \
  --Cluster:Mode=Node --Cluster:NodeId=node-a

# node-b
dotnet SpaceBattle.Server.Host.dll --urls http://127.0.0.1:5102 \
  --Cluster:Mode=Node --Cluster:NodeId=node-b

# gateway
dotnet SpaceBattle.Server.Host.dll --urls http://127.0.0.1:5100 \
  --Cluster:Mode=Gateway \
  --Cluster:Nodes:0:NodeId=node-a --Cluster:Nodes:0:BaseUrl=http://127.0.0.1:5101 \
  --Cluster:Nodes:0:ShardCount=1 --Cluster:Nodes:0:MaxGamesPerShard=1000 \
  --Cluster:Nodes:1:NodeId=node-b --Cluster:Nodes:1:BaseUrl=http://127.0.0.1:5102 \
  --Cluster:Nodes:1:ShardCount=1 --Cluster:Nodes:1:MaxGamesPerShard=1000
```

## 10. Проверки и тесты

```bash
dotnet format --verify-no-changes
dotnet build SpaceBattle.sln -c Release
dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release --no-build
dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release \
  /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line
```

Тесты по темам:

- `GameTest/ServerTests/ShardedGameRuntimeTests.cs`, `...MigrationTests.cs` — шарды, миграция, pending, rollback, нагрузка.
- `...ClusterPlacementServiceTests.cs`, `...ClusterRuntimeTests.cs` — размещение, кластер, буферизация, cross-node миграция, rebalance/drain.
- `...ShardMemoryBudgetTests.cs`, `...ShardMemoryAccountingTests.cs`, `...MemoryPressureBalancingPolicyTests.cs`, `...ShardAutoBalancerTests.cs` — память, бюджеты, балансировка.
- `...GameResultStoreTests.cs`, `...GameStateCodecTests.cs`, `...GameStateSizeEstimatorTests.cs` — результаты, codec, оценка размера.

## 11. Чего пока нет / следующие шаги

- инициализация игрового поля по пресету/правилам (создать стартовые корабли/объекты через API);
- квитанции статуса по `messageId` (`Accepted/Routed/Completed/Failed`);
- WebSocket/push поверх `GameResultStore`;
- реплицируемый gateway/placement-координатор и durable-хранилище игр (сейчас gateway control-plane один, состояние in-process);
- инкрементальный кэш байтов шарда вместо суммирования по играм на каждый sample;
- часть замечаний глобального аудита (реестры типов/маршрутов, метрики/логирование и т.д.).

## 12. Шпаргалка для агента

- **Меняешь HTTP-поведение?** Смотри `ServerHttpAdapter`, `EndpointService`, `RuntimeContracts` (`IGameEndpoint`).
- **Меняешь хранение состояния игры?** Смотри `GameContext`, `GameResultStore`, `SessionService`, `ShardedGameRuntime`.
- **Меняешь миграцию?** Смотри `ClusterRuntime.MigrateGame`, `ShardedGameRuntime.ExportGame/ImportGame`, `GameScheduler` (маркер `__migration__`), `GameStateTransfer`.
- **Добавляешь новое поле/тип в состояние?** Добавь codec/estimator + тест roundtrip и размера; проверь `PropertyBagObject`/`GameContext`.
- **Добавляешь политику балансировки/давления?** Реализуй `IBalancingPolicy` / `IShardPressurePolicy` и зарегистрируй в `ServerHostApp` / `GatewayHostApp`.
- **Новый пресет/правило игры?** Не в HTTP-адаптер: отдельный доменный слой через порт (см. обсуждение в `docs/`), без зависимости `Game/` от `Server/`.
- **Перед коммитом:** `dotnet format --verify-no-changes`, сборка Release, тесты, покрытие 100%, проверить `git status` (не коммитить `coverage.json`/`coverage/`).
