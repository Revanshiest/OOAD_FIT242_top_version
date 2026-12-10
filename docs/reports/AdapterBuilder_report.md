# Отчёт по реализации: Генератор адаптеров и стратегий регистрации зависимостей для IoC

## 1. Краткое резюме
По техническому заданию [AdapterBuilder_task.md](../tasks/AdapterBuilder_task.md) в проекте `SpaceBattle.Lib` (`Game/`) реализована модульная подсистема динамической генерации и компиляции адаптеров ролевых интерфейсов и фабрик команд в рантайме с последующей регистрацией в `App.Ioc`.

Ключевые архитектурные решения:
- **Согласование с кодовой базой:** в сгенерированном коде используется `App.Ioc.Resolve<...>` и `App.ICommand` (в соответствии с `common/core.dll` и `Game/Interface/ICommand.cs`), ТЗ в `AdapterBuilder_task.md` актуализировано.
- **SOLID и чистый DI:** все контракты вынесены в `Game/Interface/`, а зависимости передаются явно через конструкторы (без скрытого создания конкретных реализаций внутри классов конвейера).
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
- [INamingConventions.cs](../../Game/Interface/INamingConventions.cs) — контракт формирования имён адаптеров, команд и строковых ключей `Ioc`.
- [IMetadataScanner.cs](../../Game/Interface/IMetadataScanner.cs) — контракт сканирования сборки.
- [IParameterResolutionRule.cs](../../Game/Interface/IParameterResolutionRule.cs) — стратегия генерации C#-выражения для аргумента конструктора команды.
- [IAdapterCodeBuilder.cs](../../Game/Interface/IAdapterCodeBuilder.cs) — контракт генерации исходного кода класса-адаптера.
- [IRegistrationCodeBuilder.cs](../../Game/Interface/IRegistrationCodeBuilder.cs) — контракт генерации статического класса `Generated.DependencyRegistrar`.
- [IRuntimeCompiler.cs](../../Game/Interface/IRuntimeCompiler.cs) — контракт динамической Roslyn-компиляции исходников в in-memory сборку.
- [ITemplateRenderer.cs](../../Game/Interface/ITemplateRenderer.cs) — абстракция рендеринга шаблонов по модели данных.

### Реализация конвейера (`Game/CodeGen/`)
1. **[NamingConventions.cs](../../Game/CodeGen/NamingConventions.cs)** (`NamingConventions : INamingConventions`)  
   Формирует имена типов и ключи IoC (`Commands.{FullName}`, `Adapter.{FullName}`, `{FullName}Adapter`, `Properties.{PropertyName}`, `Properties.{PropertyName}.Set`), заменяя `.` и `+` на `_`.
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
   Генерирует классы `Generated.{AdapterName}` по шаблону [AdapterTemplate.txt](../../Game/CodeGen/Templates/AdapterTemplate.txt) через `ITemplateRenderer`: поля `IUObject _item`, геттеры `Ioc.Resolve<T>("Properties.{Prop}", _item)` и сеттеры `Ioc.Resolve<App.ICommand>("Properties.{Prop}.Set", _item, value).Execute()`.
7. **[RegistrationCodeBuilder.cs](../../Game/CodeGen/RegistrationCodeBuilder.cs)** (`RegistrationCodeBuilder : IRegistrationCodeBuilder`)  
   Генерирует `Generated.DependencyRegistrar.RegisterAll()` по шаблону [RegistrationTemplate.txt](../../Game/CodeGen/Templates/RegistrationTemplate.txt) через `ITemplateRenderer` с регистрациями адаптеров и фабрик команд (включая конструкторы без параметров и многопараметрические конструкторы).
8. **[ScribanTemplateRenderer.cs](../../Game/CodeGen/ScribanTemplateRenderer.cs)** (`ScribanTemplateRenderer : ITemplateRenderer`)  
   Загружает `.txt`-шаблоны `Scriban` из файла и рендерит их со строгой проверкой переменных (`StrictVariables = true`).
9. **[RuntimeCompiler.cs](../../Game/CodeGen/RuntimeCompiler.cs)** (`RuntimeCompiler : IRuntimeCompiler`)  
   Компилирует все сгенерированные исходники за один проход через `CSharpCompilation` в in-memory сборку (`Assembly.Load`), кэширует скомпилированные сборки по исходному коду и имени (`ConcurrentDictionary<string, Assembly>`), а `MetadataReference` собирает из `TRUSTED_PLATFORM_ASSEMBLIES`, базовых и переданных сборок с дедупликацией по имени файла (пропуская отсутствующие и in-memory сборки). При ошибках компиляции выбрасывает `RuntimeCompilationException` с диагностиками Roslyn и исходным кодом.
10. **[RegisterGeneratedDependenciesCommand.cs](../../Game/CodeGen/RegisterGeneratedDependenciesCommand.cs)** (`RegisterGeneratedDependenciesCommand : ICommand`)  
    Оркестрирует полный цикл: сканирование → генерация кода адаптеров и регистратора → компиляция → вызов `Generated.DependencyRegistrar.RegisterAll()`.

---

## 4. Тесты и покрытие

### Тестовые наборы (`GameTest/CodeGenTests/` и `GameTest/DataTests/`)
- [NamingConventionsTests.cs](../../GameTest/CodeGenTests/NamingConventionsTests.cs) — проверка правил именования, вложенных классов и типов с `FullName == null`.
- [TypeNameFormatterTests.cs](../../GameTest/CodeGenTests/TypeNameFormatterTests.cs) — примитивы, `void`, `T`, `Nullable<T>`, массивы, generics и вложенные generics.
- [MetadataScannerTests.cs](../../GameTest/CodeGenTests/MetadataScannerTests.cs) — фильтрация команд и интерфейсов, конструкторы с `0..N` параметрами, приватные конструкторы, `additionalExcludedInterfaces`, `customAdapterFilter`, `System`-интерфейсы, глобальный namespace и write-only свойства.
- [CodeBuildersTests.cs](../../GameTest/CodeGenTests/CodeBuildersTests.cs) — проверка генерируемого кода `AdapterCodeBuilder` и `RegistrationCodeBuilder` (включая кастомные `.txt`-шаблоны через `ScribanTemplateRenderer.FromFile`), отсутствие публичных акцессоров, исключение при отсутствии подходящего правила, ошибки парсинга/отсутствия файла шаблона и `ArgumentNullException` в конструкторах.
- [RegisterGeneratedDependenciesIntegrationTests.cs](../../GameTest/CodeGenTests/RegisterGeneratedDependenciesIntegrationTests.cs) — сквозные тесты (с изоляцией скоупа через `IDisposable`) на реальной сборке `SpaceBattle.Lib` (`MoveCommand`) и на динамически собранной тестовой сборке (`AccelerateCommand(IAcceleratable, int)`), тест оркестратора с моками абстракций, проверка кэширования `RuntimeCompiler`, `RuntimeCompilationException` и ошибок отсутствующего `DependencyRegistrar` / `RegisterAll`.
- [VectorTests.cs](../../GameTest/DataTests/VectorTests.cs) — дополнены проверки `==` для совпадения ссылок и `null`.

### Результаты запуска
Команда: `dotnet test GameTest/SpaceBattle.Lib.Test.csproj -c Release --no-build /p:CollectCoverage=true /p:Threshold=100 /p:ThresholdType=line`

- **Пройдено тестов:** 90 из 90 (0 ошибок, 0 пропущено).
- **Покрытие `SpaceBattle.Lib`:**

| Модуль | Line | Branch | Method |
| :--- | :--- | :--- | :--- |
| `SpaceBattle.Lib` | **100%** | **100%** | **100%** |
