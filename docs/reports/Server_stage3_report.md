# Отчёт по реализации этапа 3 сервера: Router, Scheduler, исполнение команд и polling-дифф

## 1. Краткое резюме
По техническому заданию [Server_task.md](../tasks/Server_task.md) реализован третий этап серверного слоя: маршрутизация дескрипторов в локальные очереди игр, исполнение команд в Game Scope по Round-Robin планировщику, захват диффов после прохода и polling-чтение состояния с курсорами сессий, watermark-чисткой журнала и полным снимком как fallback.

Ключевые решения этапа:
- дескрипторы команд остаются сериализуемыми данными до исполнения; настоящая команда создаётся только внутри игры, когда известны объекты по `targetId/targetIds`;
- Scheduler не знает конкретных команд: он отдаёт дескриптор исполнителю, а исполнитель строит позиционные аргументы по схеме и вызывает зарегистрированную фабрику `Commands.{commandType}`;
- ошибка исполнения одной команды не останавливает планировщик: она фиксируется в списке failures, остальные команды и capture снимка продолжаются;
- версия состояния по-прежнему растёт максимум один раз за проход по игре и только при видимом изменении allowlist-снимка;
- polling возвращает `304`, дифф от курсора клиента или полный снимок, если журнал уже не хранит нужную историю.

## 2. Реализованные модули

### [GameContext.cs](../../Server/GameContext.cs)
Добавлены:
- необязательный scope игры (`Scope`) и конструктор с параметром scope;
- принадлежащий игре `GameDiffLog`.

### [GameDiffLog.cs](../../Server/GameDiffLog.cs)
Ограниченный журнал диффов одной игры:
- `Append(diff, retainedVersions)` добавляет дифф и урезает журнал до последней заданной глубины, двигая `FloorVersion`;
- `TryGetSince(after, currentVersion)` возвращает диффы от курсора, пустой список для актуального курсора и `false` для курсора впереди текущей версии или старше сохранённой истории;
- `TrimToWatermark(watermark)` удаляет диффы, уже подтверждённые всеми активными сессиями.

### [SessionService.cs](../../Server/SessionService.cs)
- Конструктор получил необязательные параметры `diffRetention` и `scopeFactory` без поломки существующих вызовов.
- Создание игры передаёт scope из фабрики в `GameContext`.
- `CaptureGame(game)` централизует захват снимка: билдер создаёт дифф, журнал его сохраняет с configured retention.
- Join теперь захватывает игру через `CaptureGame` и инициализирует `SessionInfo.CursorVersion` версией базового снимка.
- Добавлены `FindGame`, `GetGames` для роутера/планировщика и `AcknowledgeVersion`: курсор сессии двигается только вперёд, после чего журнал триммится до минимального курсора активных сессий этой игры.
- `GetSnapshot` также идёт через `CaptureGame`, поэтому прямой захват и polling не расходятся по журналу.

### [MessageRouter.cs](../../Server/MessageRouter.cs)
Router между входной потокобезопасной очередью и локальными очередями игр:
- за проход обрабатывает не более `messagesPerPass` дескрипторов;
- находит игру через lookup по `gameId` и ставит дескриптор в её локальную очередь;
- неизвестные игры считает orphan-сообщениями и пропускает, не исполняя их;
- ведёт счётчики `RoutedCount` и `OrphanCount`.

### [GameCommandExecutor.cs](../../Server/GameCommandExecutor.cs)
Исполнение одного дескриптора внутри игры:
- находит схему команды в реестре;
- для объектных параметров резолвит `targetId` или элементы `targetIds` в словаре конкретной игры;
- для остальных параметров берёт значения по wire-именам из дескриптора;
- собирает позиционный `object?[]` в порядке конструктора и вызывает resolver с ключом `Commands.{commandType}`, затем `Execute()`;
- отсутствующая схема, аргумент или объект бросают `InvalidOperationException` с именем команды/объекта.

### [GameScheduler.cs](../../Server/GameScheduler.cs)
Round-Robin планировщик одного рабочего потока:
- берёт игры из `SessionService.GetGames()` в их порядке, пропускает игры без ожидающих команд;
- перед исполнением активирует scope игры через injected-делегат, если scope задан;
- исполняет до `commandsPerGamePerPass` команд (по умолчанию на уровне ТЗ — 1), перехватывая исключения каждой команды в `Failures`;
- после прохода по игре один раз вызывает `CaptureGame`, поэтому версия растёт не чаще одного раза за проход и только при видимом изменении;
- возвращает число предпринятых исполнений, включая неудачные.

### [EndpointService.cs](../../Server/EndpointService.cs)
Добавлено polling-чтение:

```text
GetState(gameId, sessionId, token, after)
  -> NotModified, если after == текущая версия
  -> Diff, если журнал хранит переход от after
  -> Snapshot, если курсор старше сохранённой истории
```

Отрицательный курсор и курсор впереди текущей версии отклоняются как `BadRequest`. После любого успешного ответа курсор сессии продвигается до текущей версии, журнал триммится по watermark. Существующий `GetSnapshot` сохранён как полный снимок после валидации сессии.

### [ServerHttpAdapter.cs](../../Server/ServerHttpAdapter.cs)
GET state теперь возвращает poll-результат, а не всегда снимок:
- `304` с пустым телом при актуальном курсоре;
- `200` с JSON `{ kind, currentVersion, diffs, snapshot }` для диффа или fallback-снимка;
- `kind` сериализуется строкой через `JsonStringEnumConverter`;
- отсутствующий `after` трактуется как `0`, нечисловой `after` — `400` до проверки сессии.

### Проект сервера
В [SpaceBattle.Server.csproj](../../Server/SpaceBattle.Server.csproj) добавлена прямая ссылка на `common/core.dll`: сигнатура исполнителя возвращает `SpaceBattle.Lib.ICommand`, производный от `App.ICommand`, и сборке нужна прямая ссылка на базовую сборку.

## 3. Применённые паттерны и SOLID
- **Producer-Consumer продолжается:** Router потребляет входную очередь и производит в локальные очереди игр.
- **Command:** дескриптор из очереди превращается в настоящую команду только в контексте своей игры.
- **Strategy:** исполнитель и активация scope инъектируются делегатами, Scheduler не знает фабрик команд и IoC-деталей.
- **Repository:** `SessionService` остаётся реестром игр и сессий; `GameDiffLog` — журналом одной игры.
- **SRP:** Router только маршрутизирует, Executor только собирает аргументы и исполняет, Scheduler только распределяет кванты и захватывает снимок, DiffLog только хранит/триммит историю.
- **DIP:** Scheduler зависит от `SessionService` и делегатов, EndpointService — от реестров и producer-очереди; HTTP не протекает в исполнение.
- **OCP:** новая команда не требует правок Router/Scheduler: достаточно схемы, фабрики команды и объекта в игре.
- **ISP:** producer/consumer очереди, узкий контракт конвертера и делегаты вместо толстых сервисных интерфейсов.

## 4. Тесты и покрытие

### Тестовые наборы (`GameTest/ServerTests/`)
- [GameDiffLogTests.cs](../../GameTest/ServerTests/GameDiffLogTests.cs) — retention и floor, актуальный/опережающий курсор, watermark-trim, guard clauses.
- [MessageRouterTests.cs](../../GameTest/ServerTests/MessageRouterTests.cs) — квота за проход, маршрутизация, orphan-подсчёт, невалидные аргументы.
- [GameCommandExecutorTests.cs](../../GameTest/ServerTests/GameCommandExecutorTests.cs) — позиционные аргументы для одного и нескольких объектов, обычный аргумент, отсутствующие схема/объект/аргумент, null-зависимости.
- [GameSchedulerTests.cs](../../GameTest/ServerTests/GameSchedulerTests.cs) — Round-Robin и порядок активации scope, квант 1 и 2 с одним ростом версии за проход, ошибка исполнения не останавливает остальные команды, guard clauses.
- [EndpointServiceTests.cs](../../GameTest/ServerTests/EndpointServiceTests.cs) — дополнен сценарием GetState: дифф, watermark по двум сессиям, snapshot-fallback после чистки, `NotModified`, невалидные курсоры.
- [ServerHttpAdapterTests.cs](../../GameTest/ServerTests/ServerHttpAdapterTests.cs) — GET state отдаёт `currentVersion`, повторный актуальный курсор возвращает `304`.

### Результаты запуска
Команды:
- `dotnet format` и `dotnet format --verify-no-changes` — без замечаний;
- `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line`.

- **Пройдено тестов:** 194 из 194 (0 ошибок, 0 пропущено).
- **Покрытие:** `SpaceBattle.Lib` и `SpaceBattle.Server` — по 100% line / branch / method.

## 5. Отложено за скобками этапа 3
- Реальный сокетный хост и загрузка конфигурации из файла (значения пока передаются конструкторами).
- Production-подключение resolver’а команд к сгенерированным IoC-фабрикам и фабрики scope: делегаты исполнителя и активации уже инъектируются, но composition root их ещё не связывает.
- Кооперативная await-многозадачность и кастомный SynchronizationContext (этап 3.4 из декомпозиции товарища).
- Надёжность жизненного цикла: soft/hard stop, watchdog, защита от флуда сверх уже существующих лимитов очередей.
- Масштабирование: пул потоков, таблица решардинга, Proxy/MigrationMarker, резервный поток, Tick-снапшоты и горячий переезд.

## 6. Изменённые файлы
- `Server/GameContext.cs`
- `Server/GameDiffLog.cs` (новый)
- `Server/MessageRouter.cs` (новый)
- `Server/GameCommandExecutor.cs` (новый)
- `Server/GameScheduler.cs` (новый)
- `Server/SessionService.cs`
- `Server/EndpointService.cs`
- `Server/ServerHttpAdapter.cs`
- `Server/SpaceBattle.Server.csproj`
- `GameTest/ServerTests/GameDiffLogTests.cs` (новый)
- `GameTest/ServerTests/MessageRouterTests.cs` (новый)
- `GameTest/ServerTests/GameCommandExecutorTests.cs` (новый)
- `GameTest/ServerTests/GameSchedulerTests.cs` (новый)
- `GameTest/ServerTests/EndpointServiceTests.cs`
- `GameTest/ServerTests/ServerHttpAdapterTests.cs`
- `GameTest/ServerTests/SessionServiceTests.cs`
