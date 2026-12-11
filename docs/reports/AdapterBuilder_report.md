# Отчёт по реализации: Генератор адаптеров и стратегий регистрации зависимостей для IoC

## 1. Краткое резюме
По техническому заданию [AdapterBuilder_task.md](../tasks/AdapterBuilder_task.md) в проекте `SpaceBattle.Lib` (`Game/`) реализована модульная подсистема динамической генерации и компиляции адаптеров ролевых интерфейсов и фабрик команд в рантайме с последующей регистрацией в `App.Ioc`.

Ключевые архитектурные решения:
- **Согласование с кодовой базой:** в сгенерированном коде используется `App.Ioc.Resolve<...>` и `App.ICommand` (в соответствии с `common/core.dll` и `Game/Interface/ICommand.cs`), ТЗ в `AdapterBuilder_task.md` актуализировано.
- **SOLID и чистый DI:** все контракты вынесены в `Game/Interface/`, а зависимости передаются явно через конструкторы (без скрытого создания конкретных реализаций внутри классов конвейера).
- **Фабрика адаптеров:** создание адаптеров вынесено в генерируемые фабрики `IAdapterFactory<T>`, зарегистрированные в IoC; потребитель зависит от интерфейса фабрики, а не от конкретного адаптера.
- **Полное тестовое покрытие:** подсистема покрыта юнит- и интеграционными тестами в `GameTest/CodeGenTests/`, достигнуто **100%** покрытие по строкам, веткам и методам для всей сборки `SpaceBattle.Lib`.

---

## 2. Зависимости и инфраструктура
- В [SpaceBattle.Lib.csproj](../../Game/SpaceBattle.Lib.csproj) добавлены NuGet-пакеты:
  - `Microsoft.CodeAnalysis.CSharp` (`5.12.0`) — динамическая компиляция сгенерированного кода в память;
  - `Scriban` (`7.6.1`) — рендеринг текстовых `.txt`-шаблонов для адаптеров и регистратора;
  - включено копирование шаблонов `CodeGen\Templates\*.txt` в выходную директорию.

---

## 3. Реализованные модули

### Интерфейсы (`Game/Interface/`)
- [INamingConventions.cs](../../Game/Interface/INamingConventions.cs) — контракт формирования имён адаптеров, их фабрик, команд и строковых ключей `Ioc`.
- [IAdapterFactory.cs](../../Game/Interface/IAdapterFactory.cs) — контракт фабрики адаптеров `IAdapterFactory<T>.Create(IUObject)`.
- [IMetadataScanner.cs](../../Game/Interface/IMetadataScanner.cs) — контракт сканирования сборки.
- [IParameterResolutionRule.cs](../../Game/Interface/IParameterResolutionRule.cs) — стратегия генерации C#-выражения для аргумента конструктора команды.
- [IAdapterCodeBuilder.cs](../../Game/Interface/IAdapterCodeBuilder.cs) — контракт генерации исходного кода класса-адаптера.
- [IRegistrationCodeBuilder.cs](../../Game/Interface/IRegistrationCodeBuilder.cs) — контракт генерации статического класса `Generated.DependencyRegistrar`.
- [IRuntimeCompiler.cs](../../Game/Interface/IRuntimeCompiler.cs) — контракт динамической Roslyn-компиляции исходников в in-memory сборку.
- [ITemplateRenderer.cs](../../Game/Interface/ITemplateRenderer.cs) — абстракция рендеринга шаблонов по модели данных.

### Реализация конвейера (`Game/CodeGen/`)
1. **[NamingConventions.cs](../../Game/CodeGen/NamingConventions.cs)** (`NamingConventions : INamingConventions`)  
   Формирует имена типов и ключи IoC (`Commands.{FullName}`, `Adapter.{FullName}`, `AdapterFactory.{FullName}`, `{FullName}Adapter`, `{FullName}AdapterFactory`, `Properties.{PropertyName}`, `Properties.{PropertyName}.Set`), заменяя `.` и `+` на `_`.
2. **[TypeNameFormatter.cs](../../Game/CodeGen/TypeNameFormatter.cs)** (`TypeNameFormatter`)  
   Преобразует `System.Type` в валидный C#-синтаксис: поддерживает `void`, параметры-типы `T`, `Nullable<T>`, массивы (включая многомерные), вложенные типы, generic-типы и вложенные generic-типы.
3. **[MetadataModels.cs](../../Game/CodeGen/MetadataModels.cs)**  
   Чистые DTO-модели: `PropertyMetadata`, `AdapterInterfaceMetadata`, `ParameterMetadata`, `CommandMetadata`, `MetadataScanResult`.
4. **[MetadataScanner.cs](../../Game/CodeGen/MetadataScanner.cs)** (`MetadataScanner : IMetadataScanner`)  
   Единственный модуль с `System.Reflection`:
   - отбирает публичные неабстрактные классы с суффиксом `Command`, реализующие `App.ICommand`, с публичным конструктором (`0..N` параметров);
   - определяет ролевые интерфейсы (`IsAdapterInterface`): исключает `System` / `System.*`, инфраструктурные интерфейсы (`App.ICommand`, `ICommand`, `IUObject`, `IHandler`, `IStrategy`, `IInjectable`) и интерфейсы с обычными методами (допускаются только акцессоры свойств `IsSpecialName == true`);
   - поддерживает расширение через конструктор (`additionalExcludedInterfaces`, `customAdapterFilter`).
5. **[ParameterResolutionRules.cs](../../Game/CodeGen/ParameterResolutionRules.cs)**  
   - `AdapterParameterRule` — генерирует `Ioc.Resolve<{Type}>("{AdapterKey}", args[{Index}])`.
   - `DirectCastParameterRule` — генерирует `({Type})args[{Index}]`.
6. **[AdapterCodeBuilder.cs](../../Game/CodeGen/AdapterCodeBuilder.cs)** (`AdapterCodeBuilder : IAdapterCodeBuilder`)  
   Генерирует классы `Generated.{AdapterName}` по шаблону [AdapterTemplate.txt](../../Game/CodeGen/Templates/AdapterTemplate.txt) через `ITemplateRenderer`: поля `IUObject _item`, геттеры `Ioc.Resolve<T>("Properties.{Prop}", _item)` и сеттеры `Ioc.Resolve<App.ICommand>("Properties.{Prop}.Set", _item, value).Execute()`. Рядом генерируется `sealed class {AdapterName}Factory : IAdapterFactory<{Interface}>`, инкапсулирующая создание адаптера.
7. **[RegistrationCodeBuilder.cs](../../Game/CodeGen/RegistrationCodeBuilder.cs)** (`RegistrationCodeBuilder : IRegistrationCodeBuilder`)  
   Генерирует `Generated.DependencyRegistrar.RegisterAll()` по шаблону [RegistrationTemplate.txt](../../Game/CodeGen/Templates/RegistrationTemplate.txt) через `ITemplateRenderer`: регистрация фабрик адаптеров (`AdapterFactory.*`), регистрация адаптеров через резолв фабрики (`Ioc.Resolve<IAdapterFactory<T>>(...).Create(...)`) и регистрация фабрик команд (включая конструкторы без параметров и многопараметрические конструкторы).
8. **[ScribanTemplateRenderer.cs](../../Game/CodeGen/ScribanTemplateRenderer.cs)** (`ScribanTemplateRenderer : ITemplateRenderer`)  
   Загружает `.txt`-шаблоны `Scriban` из файла и рендерит их со строгой проверкой переменных (`StrictVariables = true`).
9. **[RuntimeCompiler.cs](../../Game/CodeGen/RuntimeCompiler.cs)** (`RuntimeCompiler : IRuntimeCompiler`)  
   Компилирует все сгенерированные исходники за один проход через `CSharpCompilation` в in-memory сборку (`Assembly.Load`), кэширует скомпилированные сборки по исходному коду и имени (`ConcurrentDictionary<string, Assembly>`), а `MetadataReference` собирает из `TRUSTED_PLATFORM_ASSEMBLIES`, базовых и переданных сборок с дедупликацией по имени файла (пропуская отсутствующие и in-memory сборки). При ошибках компиляции выбрасывает `RuntimeCompilationException` с диагностиками Roslyn и исходным кодом.
10. **[RegisterGeneratedDependenciesCommand.cs](../../Game/CodeGen/RegisterGeneratedDependenciesCommand.cs)** (`RegisterGeneratedDependenciesCommand : ICommand`)  
    Оркестрирует полный цикл: сканирование → генерация кода адаптеров, фабрик и регистратора → компиляция → вызов `Generated.DependencyRegistrar.RegisterAll()`.

---

## 4. Тесты и покрытие

### Тестовые наборы (`GameTest/CodeGenTests/` и `GameTest/DataTests/`)
- [NamingConventionsTests.cs](../../GameTest/CodeGenTests/NamingConventionsTests.cs) — проверка правил именования (включая имена и IoC-ключи фабрик адаптеров), вложенных классов и типов с `FullName == null`.
- [TypeNameFormatterTests.cs](../../GameTest/CodeGenTests/TypeNameFormatterTests.cs) — примитивы, `void`, `T`, `Nullable<T>`, массивы, generics и вложенные generics.
- [MetadataScannerTests.cs](../../GameTest/CodeGenTests/MetadataScannerTests.cs) — фильтрация команд и интерфейсов, конструкторы с `0..N` параметрами, приватные конструкторы, `additionalExcludedInterfaces`, `customAdapterFilter`, `System`-интерфейсы, глобальный namespace и write-only свойства.
- [CodeBuildersTests.cs](../../GameTest/CodeGenTests/CodeBuildersTests.cs) — проверка генерируемого кода `AdapterCodeBuilder` (адаптер + фабрика) и `RegistrationCodeBuilder` (регистрация фабрики и создание адаптера через неё; включая кастомные `.txt`-шаблоны через `ScribanTemplateRenderer.FromFile`), отсутствие публичных акцессоров, исключение при отсутствии подходящего правила, ошибки парсинга/отсутствия файла шаблона и `ArgumentNullException` в конструкторах.
- [RegisterGeneratedDependenciesIntegrationTests.cs](../../GameTest/CodeGenTests/RegisterGeneratedDependenciesIntegrationTests.cs) — сквозные тесты (с изоляцией скоупа через `IDisposable`) на реальной сборке `SpaceBattle.Lib` (`MoveCommand`) и на динамически собранной тестовой сборке (`AccelerateCommand(IAcceleratable, int)`), тест оркестратора с моками абстракций, проверка кэширования `RuntimeCompiler`, `RuntimeCompilationException` и ошибок отсутствующего `DependencyRegistrar` / `RegisterAll`.
- [VectorTests.cs](../../GameTest/DataTests/VectorTests.cs) — дополнены проверки `==` для совпадения ссылок и `null`.

### Результаты запуска
Команда: `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release /p:CollectCoverage=true /p:Threshold=90 /p:ThresholdType=line`  
Дополнительно: `dotnet format --verify-no-changes` (без замечаний).

- **Пройдено тестов:** 91 из 91 (0 ошибок, 0 пропущено).
- **Покрытие `SpaceBattle.Lib`:**

| Модуль | Line | Branch | Method |
| :--- | :--- | :--- | :--- |
| `SpaceBattle.Lib` | **100%** | **100%** | **100%** |

---

## 5. Фабрика адаптеров: что сделано и зачем

### Что сделано
- Добавлен интерфейс `IAdapterFactory<T>` с единственным методом `Create(IUObject)`.
- `AdapterCodeBuilder` по шаблону генерирует рядом с каждым адаптером `sealed class {AdapterName}Factory : IAdapterFactory<{Interface}>`.
- `RegistrationCodeBuilder` регистрирует фабрику под ключом `AdapterFactory.{Type}`, а адаптер — через `Ioc.Resolve<IAdapterFactory<T>>("AdapterFactory.{Type}").Create((IUObject)args[0])`.
- В `INamingConventions` добавлены `GetAdapterFactoryName` и `GetAdapterFactoryIoCKey`.

### Эффект
- Единая точка создания адаптеров: потребители не знают конкретный класс адаптера или фабрики.
- Фабрику можно подменить в тестовом скоупе (мок), закэшировать адаптеры, добавить логирование, валидацию или декоратор, не меняя адаптер и потребителей.
- `new` остаётся только в композиционном корне (`RegisterAll`).

### Паттерн и SOLID
Применён **Adapter + Factory Method**. SRP: адаптер мапит свойства, фабрика создаёт. OCP: новые роли добавляются генерацией без правок существующих классов. LSP: реализации `IAdapterFactory<T>` взаимозаменяемы. ISP: узкий интерфейс с одним методом. DIP: потребитель зависит от `IAdapterFactory<T>`, конкретика сосредоточена в регистраторе.

### Цена и границы применимости
- +1 IoC-ключ и +1 регистрация на каждый адаптер, +1 уровень косвенности при создании.
- Изменение публичного контракта `INamingConventions` (breaking change для сторонних реализаций).
- Больше сгенерированного кода → дольше Roslyn-компиляция при старте.
- Если фабрика не поглощает вариацию (не подменяется и не расширяется), она остаётся boilerplate'ом; по YAGNI расширять её следует только при реальной необходимости.

### Изменённые файлы
- `Game/Interface/IAdapterFactory.cs` (новый)
- `Game/Interface/INamingConventions.cs`
- `Game/CodeGen/NamingConventions.cs`
- `Game/CodeGen/AdapterCodeBuilder.cs`
- `Game/CodeGen/RegistrationCodeBuilder.cs`
- `Game/CodeGen/Templates/AdapterTemplate.txt`
- `Game/CodeGen/Templates/RegistrationTemplate.txt`
- `GameTest/CodeGenTests/NamingConventionsTests.cs`
- `GameTest/CodeGenTests/CodeBuildersTests.cs`
