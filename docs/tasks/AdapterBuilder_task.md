# Техническое задание: Генератор адаптеров и стратегий регистрации зависимостей для IoC

## 1. Контекст и цель задачи
В проекте используется архитектура на базе IoC-контейнера (`Ioc.Resolve<T>(key, params object[] args)`) и универсальных игровых сущностей `IUObject` (контейнер свойств с методами `GetProperty` / `SetProperty`). 

**Ключевые архитектурные ограничения:**
1. В основном бизнес-коде запрещено прямое создание объектов через оператор `new` и прямой вызов `Ioc.Resolve` (кроме композиционного корня / инициализации). Все инстанцирования вынесены в фабричные стратегии, зарегистрированные в IoC.
2. Адаптеры и фабрики создания команд не пишутся вручную и не генерируются на этапе сборки (Source Generators не используются) — они **генерируются и компилируются динамически в рантайме** (через Roslyn) при старте приложения.
3. В скомпилированных стратегиях разрешения зависимостей **не используется рефлексия** (используются строго типизированные вызовы конструкторов и приведения типов). Рефлексия применяется исключительно один раз на этапе сканирования метаданных и генерации исходного кода.
4. Сущности `IUObject` не содержат бизнес-логики и методов — всё поведение реализуется через классы команд (`ICommand`), а ролевые интерфейсы (`IMovingObject`, `IRotatingObject` и т.д.) содержат **только свойства** (`get` / `set`).

**Цель:** Реализовать модульную подсистему кодогенерации и динамической компиляции, которая сканирует целевую сборку, генерирует классы-адаптеры для ролевых интерфейсов, формирует стратегии создания адаптеров и команд, компилирует их в in-memory сборку и регистрирует в `IoC`.

---

## 2. Архитектура и разбивка на модули

Систему необходимо реализовать в виде конвейера (pipeline) из 6 слабосвязанных модулей, разделяющих анализ метаданных, генерацию текста и компиляцию:

### Модуль 1: `NamingConventions` (Конвенции именования)
Статический класс или сервис, являющийся единым источником истины для формирования всех строковых ключей `IoC` и имён генерируемых типов.
* **Правила именования:**
  * **Имя команды (`CommandName`):** `FullName` класса команды с заменой точек `.` на нижнее подчёркивание `_` (например, `SpaceBattle.MoveCommand` $\rightarrow$ `SpaceBattle_MoveCommand`).
  * **Ключ регистрации команды в IoC:** `Commands.{CommandName}` (например, `Commands.SpaceBattle_MoveCommand`).
  * **Имя адаптера (`AdapterName`):** `FullName` интерфейса с заменой точек `.` на `_` и суффиксом `Adapter` (например, `SpaceBattle.IMovingObject` $\rightarrow$ `SpaceBattle_IMovingObjectAdapter`).
  * **Ключ регистрации адаптера в IoC:** `Adapter.{Namespace}_{InterfaceName}` (например, `Adapter.SpaceBattle_IMovingObject`).
  * **Ключи свойств внутри адаптера:**
    * Чтение (`get`): `Properties.{PropertyName}`
    * Запись (`set`): `Properties.{PropertyName}.Set`

### Модуль 2: `MetadataScanner` (Инспекция метаданных)
Единственный модуль, использующий `System.Reflection`. Преобразует типы сборки в чистые DTO-модели (без логики генерации строк).
* **DTO-модели:**
  * `CommandMetadata`: `Type CommandType`, `IReadOnlyList<ParameterMetadata> ConstructorParameters`.
  * `ParameterMetadata`: `int Index`, `Type ParameterType`, `bool IsAdapterInterface` (`true`, если тип является интерфейсом, не относится к `System.*`, не входит в чёрный список инфраструктурных интерфейсов (`App.ICommand`, `SpaceBattle.Lib.ICommand`, `IUObject`, `IHandler`, `IStrategy`, `IInjectable`) и не содержит обычных методов — только акцессоры свойств с `IsSpecialName == true`).
  * `AdapterInterfaceMetadata`: `Type InterfaceType`, `IReadOnlyList<PropertyMetadata> Properties`.
  * `PropertyMetadata`: `string Name`, `Type PropertyType`, `bool CanRead`, `bool CanWrite`.
* **Логика сканирования:**
  1. Находит в переданной `Assembly` все неабстрактные классы, реализующие `ICommand` и имеющие суффикс `Command` в названии.
  2. Берёт единственный публичный конструктор команды (может принимать от 0 до $N$ параметров, например: `EmptyCommand()`, `MoveCommand(IMovingObject obj)`, `DetectCollisionCommand(ICollidable obj1, ICollidable obj2)`, `AccelerateCommand(IMovingObject obj, int delta)`).
  3. Собирает уникальный список всех интерфейсов, помеченных как `IsAdapterInterface == true`, и извлекает их публичные свойства (`GetProperties()`). Обычные методы в интерфейсах не поддерживаются.

### Модуль 3: `IParameterResolutionRule` (Правила разрешения параметров конструктора)
Набор стратегий для генерации C#-выражений аргументов при вызове конструктора команды из массива `(object[] args)`:
1. **`AdapterParameterRule`**: применяется, если `param.IsAdapterInterface == true`.
   * Генерирует выражение: `Ioc.Resolve<{FullTypeName}>("{AdapterIoCKey}", args[{Index}])`
2. **`DirectCastParameterRule`**: применяется для всех остальных параметров (примитивы, структуры, конкретные классы, `ICommand`, `IUObject` и т.д.).
   * Генерирует выражение: `({FullTypeName})args[{Index}]`

### Модуль 4: `SourceCodeBuilders` (Генераторы исходного кода)
Чистые генераторы текста (используют `StringBuilder` / raw string literals), не зависящие от Roslyn.
1. **`AdapterCodeBuilder`**: по `AdapterInterfaceMetadata` генерирует C#-код класса-адаптера.
2. **`RegistrationCodeBuilder`**: по спискам `AdapterInterfaceMetadata` и `CommandMetadata` генерирует статический класс-регистратор (например, `Generated.DependencyRegistrar`) с методом `public static void RegisterAll()`, содержащим вызовы `Ioc.Resolve<App.ICommand>("IoC.Register", ...).Execute()` для всех адаптеров и команд.

### Модуль 5: `RuntimeCompiler` (Динамическая компиляция)
Обёртка над `Microsoft.CodeAnalysis.CSharp` (Roslyn).
* **Требования:**
  * Принимает коллекцию строк с исходным кодом (все сгенерированные адаптеры + класс регистратора).
  * Автоматически собирает `MetadataReference` из загруженных сборок домена приложения (включая `System.Runtime`, сборку с `IoC`, `IUObject`, `ICommand` и целевую сборку с командами).
  * Компилирует весь пакет исходников **за один проход** в единую in-memory сборку (`Assembly.Load`).
  * В случае ошибки компиляции (`!emitResult.Success`) выбрасывает информативное исключение с подробным списком диагностических сообщений Roslyn и сгенерированным кодом для отладки.

### Модуль 6: `RegisterGeneratedDependenciesCommand` (Оркестратор)
Команда, реализующая `ICommand`, которая запускает весь конвейер:
1. Вызывает `MetadataScanner` для целевой сборки.
2. Генерирует исходный код всех адаптеров через `AdapterCodeBuilder` и код регистратора через `RegistrationCodeBuilder`.
3. Передаёт весь исходный код в `RuntimeCompiler` и получает скомпилированную `Assembly`.
4. Находит в скомпилированной сборке `Generated.DependencyRegistrar` и вызывает `RegisterAll()`.

---

## 3. Примеры генерируемого кода (Эталон)

### Входные типы в целевой сборке:
```csharp
namespace SpaceBattle
{
    public interface IMovingObject
    {
        Point Location { get; set; }
        Vector Velocity { get; }
    }

    public class MoveCommand : ICommand
    {
        public MoveCommand(IMovingObject obj) { /* ... */ }
        public void Execute() { /* ... */ }
    }

    public class AccelerateCommand : ICommand
    {
        public AccelerateCommand(IMovingObject obj, int deltaVelocity) { /* ... */ }
        public void Execute() { /* ... */ }
    }
}
```

### Ожидаемый сгенерированный C#-код перед компиляцией в Roslyn:
```csharp
using System;
using App;

namespace Generated
{
    public class SpaceBattle_IMovingObjectAdapter : SpaceBattle.IMovingObject
    {
        private readonly IUObject _item;

        public SpaceBattle_IMovingObjectAdapter(IUObject obj)
        {
            _item = obj;
        }

        public SpaceBattle.Point Location
        {
            get => Ioc.Resolve<SpaceBattle.Point>("Properties.Location", _item);
            set => Ioc.Resolve<App.ICommand>("Properties.Location.Set", _item, value).Execute();
        }

        public SpaceBattle.Vector Velocity
        {
            get => Ioc.Resolve<SpaceBattle.Vector>("Properties.Velocity", _item);
        }
    }

    public static class DependencyRegistrar
    {
        public static void RegisterAll()
        {
            // Регистрация адаптера
            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                "Adapter.SpaceBattle_IMovingObject",
                (object[] args) => new Generated.SpaceBattle_IMovingObjectAdapter((IUObject)args[0])
            ).Execute();

            // Регистрация однопараметрической команды
            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                "Commands.SpaceBattle_MoveCommand",
                (object[] args) => new SpaceBattle.MoveCommand(
                    Ioc.Resolve<SpaceBattle.IMovingObject>("Adapter.SpaceBattle_IMovingObject", args[0])
                )
            ).Execute();

            // Регистрация многопараметрической команды со смешанными типами параметров
            Ioc.Resolve<App.ICommand>(
                "IoC.Register",
                "Commands.SpaceBattle_AccelerateCommand",
                (object[] args) => new SpaceBattle.AccelerateCommand(
                    Ioc.Resolve<SpaceBattle.IMovingObject>("Adapter.SpaceBattle_IMovingObject", args[0]),
                    (System.Int32)args[1]
                )
            ).Execute();
        }
    }
}
```

---

## 4. Особые технические требования и граничные случаи (Edge Cases)
1. **Вложенные типы и Generics в именах типов:** При генерации C#-кода для типов свойств и параметров необходимо корректно форматировать имена типов (например, заменять `+` на `.` для вложенных классов/структур, корректно разворачивать `Nullable<T>` и generic-типы вроде `List<int>`, а не просто использовать `Type.FullName`, который для дженериков содержит `` `1[...] ``). Рекомендуется выделить утилиту `TypeNameFormatter`.
2. **Области видимости (Accessibility):** Все сканируемые команды, интерфейсы адаптеров и типы их свойств должны быть `public` (или `internal` с атрибутом `[assembly: InternalsVisibleTo("GeneratedAssembly")]`), иначе динамически скомпилированная сборка не сможет к ним обратиться.
3. **Зависимости NuGet и расположение кода:** Модули генератора и пакет `Microsoft.CodeAnalysis.CSharp` добавляются в проект `SpaceBattle.Lib` (`Game/`), а юнит- и интеграционные тесты — в проект `SpaceBattle.Lib.Test` (`GameTest/`).
4. **Покрытие тестами:**
   * Юнит-тесты на `NamingConventions` и `TypeNameFormatter`.
   * Юнит-тесты на `MetadataScanner` (проверка фильтрации классов, конструкторов с 1 и несколькими параметрами, смешанных параметров).
   * Юнит-тесты на `AdapterCodeBuilder` и `RegistrationCodeBuilder` (проверка генерируемых строк).
   * Интеграционный тест полного цикла: запуск `RegisterGeneratedDependenciesCommand` на тестовой сборке, создание мок-объекта `IUObject`, разрешение команды через `Ioc.Resolve<App.ICommand>("Commands...", uObj, 10)` и проверка вызова `Execute()`.