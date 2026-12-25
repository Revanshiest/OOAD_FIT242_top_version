# Отчёт по реализации этапа 1 сервера: игровой контекст и снимки состояния

## 1. Краткое резюме
По техническому заданию [Server_task.md](../tasks/Server_task.md) реализован первый этап серверного слоя: изолированный игровой контекст одной игры, локальная очередь дескрипторов команд, универсальные снимки состояния по allowlist свойств и диффы между версиями. HTTP-endpoint’ы, Router и Scheduler относятся к следующим этапам и в этот объём не входят.

Ключевые решения этапа:
- добавлен отдельный проект `SpaceBattle.Server` поверх `SpaceBattle.Lib`; игровое ядро не затронуто, сеть в него не добавлена;
- интерфейс `IGameItem` не вводился: игра хранит объекты как `Dictionary<string, IUObject>`, где ключ — серверный GUID;
- конкретная реализация `IUObject` понадобилась как техническая деталь: в `Game/` готовой реализации сумки свойств не было;
- снимок строится только по разрешённому списку свойств; неподдерживаемый тип значения у разрешённого свойства является громкой ошибкой конфигурации;
- версия снимка растёт один раз за захват только при фактическом изменении видимого состояния.

## 2. Инфраструктура
- Создан проект [SpaceBattle.Server.csproj](../../Server/SpaceBattle.Server.csproj) (`net10.0`, Nullable и ImplicitUsings включены) со ссылкой на `SpaceBattle.Lib`.
- Проект добавлен в `SpaceBattle.sln`.
- Тестовый проект ссылается на `SpaceBattle.Server` для юнит-тестов этапа.
- Новых NuGet-пакетов не добавлялось.

## 3. Реализованные модули

### [PropertyBagObject.cs](../../Server/PropertyBagObject.cs)
Dictionary-backed реализация `IUObject`: `setProperty`/`getProperty` поверх словаря свойств, отсутствующее свойство бросает `KeyNotFoundException`. Используется только внутри одного игрового потока, поэтому потокобезопасность не требуется.

### [CommandDescriptor.cs](../../Server/CommandDescriptor.cs)
Сериализуемый дескриптор одного клиентского намерения: `GameId`, `SessionId`, `MessageId`, `CommandType` и именованные аргументы как данные. Живых `IUObject`, команд и замыканий не содержит.

### [GameContext.cs](../../Server/GameContext.cs)
Состояние одной изолированной игры:
- словарь `objectId -> IUObject`;
- серверная выдача GUID при `AddObject` с запоминанием всех выданных ID, поэтому ID не переиспользуется после удаления;
- удаление и получение объектов;
- локальная FIFO-очередь дескрипторов: дескриптор чужой игры или с пустым `SessionId`/`MessageId`/`CommandType`/`Args` отклоняется;
- ссылка на последний захваченный снимок.

### [SnapshotModels.cs](../../Server/SnapshotModels.cs)
Модели снимка и диффа: `GameSnapshot` (версия и объекты со свойствами), `GameDiff` (`FromVersion`, `ToVersion`, `Upsert`, `Removed`) и `SnapshotAngle` как безопасное представление `MyAngle`.

### [SnapshotValueConverter.cs](../../Server/SnapshotValueConverter.cs)
Контракт `ISnapshotValueConverter` и реализация по умолчанию:
- `null`, строки, логические и числовые примитивы проходят как есть;
- `Vector` превращается в копию `int[]`;
- `MyAngle` превращается в `SnapshotAngle` чтением приватных полей `n`/`m` рефлексией только в конвертере снимков;
- generic-словари и последовательности копируются рекурсивно в неизменяемые для снимка структуры;
- остальные типы бросают `InvalidOperationException` вместо молчаливого пропуска.

### [GameSnapshotBuilder.cs](../../Server/GameSnapshotBuilder.cs)
Строит текущий видимый снимок из allowlist свойств каждого объекта и сравнивает его с предыдущим снимком игры:
- отсутствующее свойство трактуется как отсутствующее в обоих снимках, а не как изменение;
- если видимых изменений нет, возвращается `null`, версия и снимок не двигаются;
- если изменения есть, версия увеличивается ровно на единицу, а дифф содержит только изменившиеся свойства новых и существующих объектов плюс `removed` удалённых объектов;
- свойство, исчезнувшее из объекта, попадает в дифф как `null`;
- сравнение значений учитывает вложенные словари и последовательности, поэтому повторный захват того же состояния не плодит версий.

## 4. Применённые паттерны и SOLID
- **Repository:** `GameContext` инкапсулирует словарь объектов и локальную очередь одной игры.
- **Strategy:** конвертеры значений снимка взаимозаменяемы через `ISnapshotValueConverter`.
- **Command:** `CommandDescriptor` — данные намерения до создания настоящей команды при исполнении.
- **SRP:** контекст хранит состояние, билдер строит снимки и диффы, конвертер приводит типы.
- **DIP:** билдер зависит от allowlist и абстракции конвертера, а не от конкретных игровых свойств.
- **OCP:** новое видимое свойство или тип значения добавляется через allowlist/конвертер без правки ядра.
- **ISP:** у конвертера один метод; `IGameItem` не вводился, пока для него нет отдельной ответственности.

## 5. Тесты и покрытие

### Тестовые наборы (`GameTest/ServerTests/`)
- [GameContextTests.cs](../../GameTest/ServerTests/GameContextTests.cs) — сумка свойств, GUID и непереиспользование ID, FIFO очереди, отказ дескриптору чужой игры, guard clauses.
- [SnapshotBuilderTests.cs](../../GameTest/ServerTests/SnapshotBuilderTests.cs) — только allowlist в снимке, конвертация `Vector`/`MyAngle`, отсутствие версии без изменений, дифф только изменившегося свойства, удаление объектов и свойств, вложенные словари и последовательности, ошибка на неподдерживаемом типе.
- [SnapshotValueConverterTests.cs](../../GameTest/ServerTests/SnapshotValueConverterTests.cs) — все примитивные типы, `null`, generic-словарь, последовательность и ошибка на неподдерживаемом типе.

### Результаты запуска
Команды:
- `dotnet format --verify-no-changes` — без замечаний;
- `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line`.

- **Пройдено тестов:** 123 из 123 (0 ошибок, 0 пропущено).
- **Покрытие:** `SpaceBattle.Lib` и `SpaceBattle.Server` — по 100% line / branch / method.

## 6. Изменённые файлы
- `Server/SpaceBattle.Server.csproj` (новый)
- `Server/PropertyBagObject.cs` (новый)
- `Server/CommandDescriptor.cs` (новый)
- `Server/GameContext.cs` (новый)
- `Server/SnapshotModels.cs` (новый)
- `Server/SnapshotValueConverter.cs` (новый)
- `Server/GameSnapshotBuilder.cs` (новый)
- `SpaceBattle.sln`
- `GameTest/SpaceBattle.Lib.Test.csproj`
- `GameTest/ServerTests/GameContextTests.cs` (новый)
- `GameTest/ServerTests/SnapshotBuilderTests.cs` (новый)
- `GameTest/ServerTests/SnapshotValueConverterTests.cs` (новый)

## 7. Последующие доработки
- [SnapshotValueConverter.cs](../../Server/SnapshotValueConverter.cs):
  - поля `n`/`m` у `MyAngle` кэшируются в `static readonly FieldInfo` вместо вызова `GetField` на каждый угол;
  - добавлена проверка конечности `float`/`double` (`NaN` и `Infinity` бросают `InvalidOperationException` до сериализации);
  - добавлена защита от циклических ссылок в словарях и коллекциях через `ReferenceEqualityComparer.Instance` (общие не-циклические ссылки по-прежнему допускаются).
- [GameSnapshotBuilder.cs](../../Server/GameSnapshotBuilder.cs): в `SequencesEqual` добавлен `Dispose()` обоих enumerator'ов в `finally`.
- [SnapshotValueConverterTests.cs](../../GameTest/ServerTests/SnapshotValueConverterTests.cs): добавлены тесты на `NaN`/`Infinity`, циклические ссылки в списке и словаре и общую ссылку.
