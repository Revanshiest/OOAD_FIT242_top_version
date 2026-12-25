# Отчёт по реализации этапа 2 сервера: endpoint, сессии, схемы команд и очередь

## 1. Краткое резюме
По техническому заданию [Server_task.md](../tasks/Server_task.md) реализован второй этап серверного слоя: write-path клиента — создание игры, вход по сессии с токеном, приём именованных команд, автоматическая валидация по схемам из метаданных команд, дедупликация по `messageId` и неблокирующая постановка в ограниченную очередь. Чтение состояния на этом этапе отдаёт текущий полный снимок; дифф с watermark, Router и Scheduler относятся к этапу 3.

Ключевые решения этапа:
- реестр схем собирается автоматически при старте из метаданных команд, без отдельной кодогенерации схем через Scriban/Roslyn;
- в публичные метаданные кодогенерации добавлено имя параметра конструктора (`ParameterMetadata.Name`, опциональное поле с значением по умолчанию для совместимости существующих конструкций);
- авторизация P0 — только токен сессии (`Authorization: Bearer ...` вместе с `X-Session-Id`); подписи сообщений на этом этапе не делаются;
- HTTP-адаптер реализован как чистый транспортно-нейтральный слой над `HttpRequestData`/`HttpResponseData`: маршруты, заголовки и JSON обрабатываются и покрыты тестами без поднятия сокетного хоста. Реальный хост, слушающий порт, добавляется отдельным composition-root шагом;
- чтение конфигурации из файла пока не реализовано: параметры передаются в конструкторы сервисов, единый загружаемый `ServerOptions` появится вместе с хостом.

## 2. Реализованные модули

### Метаданные кодогенерации (`Game/CodeGen/`)
- [MetadataModels.cs](../../Game/CodeGen/MetadataModels.cs) — в `ParameterMetadata` добавлено поле `Name` со значением по умолчанию, существующие конструкции на три аргумента продолжают компилироваться.
- [MetadataScanner.cs](../../Game/CodeGen/MetadataScanner.cs) — сканер заполняет `Name` именем параметра конструктора.

### [ServerEndpointException.cs](../../Server/ServerEndpointException.cs)
Транспортно-нейтральная ошибка endpoint’а с видом `BadRequest`, `Unauthorized`, `NotFound` или `Overloaded`; HTTP-адаптер превращает вид в статус ответа.

### [SessionService.cs](../../Server/SessionService.cs)
- Создание игр и выдача `gameId`.
- Join создаёт независимую сессию на клиента: `sessionId`, случайный токен доступа и базовый снимок текущей версии.
- Проверка пары сессия+токен+игра с постоянным сравнением токена, обновлением времени последней активности и истечением idle-сессий по injected-часам.
- Сессия здесь — только подписка/идентификатор источника команд, а не игрок и не аватар; спавн и владение остаются игровой политикой.

### [CommandSchema.cs](../../Server/CommandSchema.cs)
Автоматический реестр клиентских схем:
- строится один раз по метаданным команд через `IMetadataScanner` и `INamingConventions`;
- имя команды — сгенерированное имя типа, например `SpaceBattle_Lib_MoveCommand`;
- адаптерные параметры получают wire-имена `targetId` при одном объекте и `targetIds` при нескольких, остальные параметры — имя параметра конструктора с fallback `arg{index}`;
- команды с непроводимыми параметрами (`Queue<ICommand>`, `object`, интерфейсы-инфраструктура и т.п.) в клиентский реестр не попадают;
- дублирующиеся имена схем являются ошибкой старта.

### [CommandPayloadConverter.cs](../../Server/CommandPayloadConverter.cs)
Валидирует именованный JSON-объект аргументов по схеме:
- неизвестные, отсутствующие, дублирующиеся поля и неверные типы дают явный `BadRequest`;
- объектная ссылка приходит строкой, несколько ссылок — массивом строк заданной длины;
- примитивы конвертируются строго по типу параметра, включая проверку диапазона и конечности float/double;
- `Vector` разбирается из массива целых, `MyAngle` — из объекта `{numerator, denominator}`;
- массивы, generic-списки и generic-словари `string -> object` конвертируются рекурсивно, значения словарей — в нейтральные JSON-значения;
- неподдерживаемый тип параметра — ошибка запроса, а не молчаливая потеря поля.

### [BoundedMessageQueue.cs](../../Server/BoundedMessageQueue.cs)
Потокобезопасная ограниченная очередь write-path: отдельные интерфейсы producer и consumer, `TryEnqueue` никогда не блокирует Endpoint при заполнении, отдельно виден мягкий порог. Валидация конструктора запрещает пустую вместимость и порог больше вместимости.

### [EndpointService.cs](../../Server/EndpointService.cs)
Транспортно-нейтральный write-path:
- проверяет обязательность полей конверта;
- валидирует сессию и токен;
- находит схему команды и конвертирует `args` в дескриптор;
- дедуплицирует повторный `messageId` в пределах `(gameId, sessionId)` после успешной постановки в очередь;
- при полной очереди возвращает `Overloaded` и не помечает сообщение обработанным, поэтому клиент может повторить его позже;
- `GetSnapshot` для текущего read-path валидирует сессию и отдаёт снимок игры.

### [ServerHttpAdapter.cs](../../Server/ServerHttpAdapter.cs)
Чистый HTTP-адаптер маршрутов:

```text
POST /games
POST /games/{gameId}/join
POST /messages
GET  /games/{gameId}/state?after=<version>
```

Он разбирает путь и query, заголовки `X-Session-Id` и `Authorization: Bearer ...`, JSON-конверт, клонирует `args` в `JsonElement` и маппит `ServerEndpointException` и невалидный JSON в HTTP-статусы `400/401/404/503`. На этапе 2 GET state отдаёт полный снимок; `after` проверяется как целое число, но дифф-семантика появится на этапе 3.

## 3. Применённые паттерны и SOLID
- **Adapter:** HTTP-адаптер отделяет маршруты/заголовки/JSON от `EndpointService`.
- **Producer-Consumer:** очередь разделяет контракты записи Endpoint и чтения рабочим потоком.
- **Strategy:** конвертеры значений и примитивов взаимозаменяемы через интерфейсы и реестр схем.
- **Repository:** `SessionService` хранит игры и сессии внутри одного серверного процесса.
- **SRP:** сессии, схемы, конверсия payload, очередь, endpoint-сервис и HTTP-маппинг — отдельные ответственности.
- **DIP:** `EndpointService` зависит от абстракций реестра, конвертера и producer-очереди; HTTP не протекает в сервис.
- **OCP:** новая команда подхватывается сканированием метаданных без правки Endpoint; новый тип значения добавляется конвертером.
- **ISP:** producer/consumer очереди разделены, ошибки endpoint’а — один узкий транспортно-нейтральный тип.

## 4. Тесты и покрытие

### Тестовые наборы (`GameTest/ServerTests/`)
- [SessionServiceTests.cs](../../GameTest/ServerTests/SessionServiceTests.cs) — create/join, независимые сессии, неверный токен, неизвестная сессия, idle-истечение по_fake-часам, guard clauses.
- [CommandSchemaRegistryTests.cs](../../GameTest/ServerTests/CommandSchemaRegistryTests.cs) — автоматическая схема с `targetId`, исключение непроводимых команд, все поддерживаемые wire-типы, мульти-адаптерный `targetIds`, fallback-имя параметра, дубли схем, null-зависимости.
- [CommandPayloadConverterTests.cs](../../GameTest/ServerTests/CommandPayloadConverterTests.cs) — target/примитивы/`Vector`/`MyAngle`/списки/словари, все числовые типы и их выход за диапазон, дубли/пропуски/лишние поля, невалидные формы значений.
- [BoundedMessageQueueTests.cs](../../GameTest/ServerTests/BoundedMessageQueueTests.cs) — FIFO, мягкий порог, жёсткая вместимость, невалидные лимиты.
- [EndpointServiceTests.cs](../../GameTest/ServerTests/EndpointServiceTests.cs) — валидная команда в очереди ровно один раз, идемпотентный повтор, неизвестная команда, плохие аргументы, чужой токен, полная очередь и повтор после освобождения места.
- [ServerHttpAdapterTests.cs](../../GameTest/ServerTests/ServerHttpAdapterTests.cs) — полный HTTP-сценарий create/join/post/state, неизвестный маршрут, битый JSON, отсутствие заголовков, пустой bearer-токен, невалидный `after`, отсутствующий `args`, переполнение очереди как `503`.

### Результаты запуска
Команды:
- `dotnet format` и `dotnet format --verify-no-changes` — без замечаний;
- `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line`.

- **Пройдено тестов:** 174 из 174 (0 ошибок, 0 пропущено).
- **Покрытие:** `SpaceBattle.Lib` и `SpaceBattle.Server` — по 100% line / branch / method.

## 5. Отложено за скобками этапа 2
- Реальный сокетный хост (Kestrel/HttpListener) и загрузка конфигурации из файла.
- Router, Scheduler, исполнение команд из очереди в Game Scope.
- Polling-дифф с курсорами, watermark и чисткой журнала (GET state пока отдаёт полный снимок).
- Подписи сообщений HMAC, nonce и защита от повторов поверх дедупликации.
- UDP/WebSocket/webhook-транспорты и адаптивный квант Scheduler.

## 6. Изменённые файлы
- `Game/CodeGen/MetadataModels.cs`
- `Game/CodeGen/MetadataScanner.cs`
- `Server/ServerEndpointException.cs` (новый)
- `Server/SessionService.cs` (новый)
- `Server/CommandSchema.cs` (новый)
- `Server/CommandPayloadConverter.cs` (новый)
- `Server/BoundedMessageQueue.cs` (новый)
- `Server/EndpointService.cs` (новый)
- `Server/ServerHttpAdapter.cs` (новый)
- `GameTest/ServerTests/SessionServiceTests.cs` (новый)
- `GameTest/ServerTests/CommandSchemaRegistryTests.cs` (новый)
- `GameTest/ServerTests/CommandPayloadConverterTests.cs` (новый)
- `GameTest/ServerTests/BoundedMessageQueueTests.cs` (новый)
- `GameTest/ServerTests/EndpointServiceTests.cs` (новый)
- `GameTest/ServerTests/ServerHttpAdapterTests.cs` (новый)

## 7. Последующие доработки
- [EndpointService.cs](../../Server/EndpointService.cs): дедупликационный словарь `_seenMessages` ограничен параметром `maxSeenMessages` (по умолчанию `100_000`) с FIFO-вытеснением самых старых ключей через `_seenOrder`, чтобы исключить неограниченный рост памяти в долгоживущем процессе.
- [EndpointServiceTests.cs](../../GameTest/ServerTests/EndpointServiceTests.cs): добавлен тест вытеснения старого `messageId` при достижении лимита и проверки `maxSeenMessages <= 0`.
