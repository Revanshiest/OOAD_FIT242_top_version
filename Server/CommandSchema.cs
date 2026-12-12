using System.Reflection;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed record CommandParameterSchema(
    string WireName,
    Type ParameterType,
    bool IsObjectReference);

public sealed record CommandSchema(
    string CommandType,
    IReadOnlyList<CommandParameterSchema> Parameters,
    int ObjectReferenceCount);

/// <summary>
/// Client-visible command schemas assembled once at startup from command
/// metadata. Commands whose constructor cannot be represented on the wire are
/// simply not exposed to clients.
/// </summary>
public sealed class CommandSchemaRegistry
{
    private readonly Dictionary<string, CommandSchema> _schemas;

    private CommandSchemaRegistry(Dictionary<string, CommandSchema> schemas)
    {
        _schemas = schemas;
    }

    public IReadOnlyCollection<CommandSchema> Schemas => _schemas.Values;

    public static CommandSchemaRegistry Build(
        Assembly assembly,
        IMetadataScanner scanner,
        INamingConventions naming)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(naming);

        var schemas = new Dictionary<string, CommandSchema>(StringComparer.Ordinal);
        foreach (var command in scanner.Scan(assembly).Commands)
        {
            if (!TryBuildSchema(command, naming, out var schema))
            {
                continue;
            }

            if (!schemas.TryAdd(schema.CommandType, schema))
            {
                throw new InvalidOperationException($"Duplicate command schema '{schema.CommandType}'.");
            }
        }

        return new CommandSchemaRegistry(schemas);
    }

    public bool TryGet(string commandType, out CommandSchema? schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandType);
        var found = _schemas.TryGetValue(commandType, out var value);
        schema = value;
        return found;
    }

    private static bool TryBuildSchema(
        CommandMetadata command,
        INamingConventions naming,
        out CommandSchema schema)
    {
        var parameters = command.ConstructorParameters.OrderBy(p => p.Index).ToList();
        var objectReferenceCount = parameters.Count(p => p.IsAdapterInterface);

        foreach (var parameter in parameters)
        {
            if (!parameter.IsAdapterInterface && !IsSupportedWireType(parameter.ParameterType))
            {
                schema = null!;
                return false;
            }
        }

        var wireParameters = new List<CommandParameterSchema>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (parameter.IsAdapterInterface)
            {
                var wireName = objectReferenceCount == 1 ? "targetId" : "targetIds";
                wireParameters.Add(new CommandParameterSchema(wireName, parameter.ParameterType, true));
            }
            else
            {
                var wireName = string.IsNullOrWhiteSpace(parameter.Name)
                    ? $"arg{parameter.Index}"
                    : parameter.Name;
                wireParameters.Add(new CommandParameterSchema(wireName, parameter.ParameterType, false));
            }
        }

        schema = new CommandSchema(
            naming.GetCommandName(command.CommandType),
            wireParameters,
            objectReferenceCount);
        return true;
    }

    private static readonly IReadOnlyList<IWireTypeSupport> WireTypeSupports =
    [
        new ExactWireTypeSupport(),
        new ArrayWireTypeSupport(),
        new GenericListWireTypeSupport(),
        new GenericDictionaryWireTypeSupport()
    ];

    private static bool IsSupportedWireType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return WireTypeSupports.Any(support => support.CanSupport(underlying, IsSupportedWireType));
    }

    private interface IWireTypeSupport
    {
        bool CanSupport(Type type, Func<Type, bool> isSupported);
    }

    private sealed class ExactWireTypeSupport : IWireTypeSupport
    {
        public bool CanSupport(Type type, Func<Type, bool> isSupported)
        {
            return type == typeof(string) ||
                   type == typeof(bool) ||
                   type == typeof(Vector) ||
                   type == typeof(MyAngle) ||
                   type.IsPrimitive ||
                   type == typeof(decimal);
        }
    }

    private sealed class ArrayWireTypeSupport : IWireTypeSupport
    {
        public bool CanSupport(Type type, Func<Type, bool> isSupported)
        {
            return type.IsArray && isSupported(type.GetElementType()!);
        }
    }

    private sealed class GenericListWireTypeSupport : IWireTypeSupport
    {
        public bool CanSupport(Type type, Func<Type, bool> isSupported)
        {
            if (!type.IsGenericType)
            {
                return false;
            }

            var definition = type.GetGenericTypeDefinition();
            return (definition == typeof(List<>) ||
                    definition == typeof(IList<>) ||
                    definition == typeof(IReadOnlyList<>) ||
                    definition == typeof(IEnumerable<>)) &&
                   isSupported(type.GetGenericArguments()[0]);
        }
    }

    private sealed class GenericDictionaryWireTypeSupport : IWireTypeSupport
    {
        public bool CanSupport(Type type, Func<Type, bool> isSupported)
        {
            if (!type.IsGenericType)
            {
                return false;
            }

            var definition = type.GetGenericTypeDefinition();
            var arguments = type.GetGenericArguments();
            return (definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>)) &&
                   arguments[0] == typeof(string) &&
                   arguments[1] == typeof(object);
        }
    }
}
