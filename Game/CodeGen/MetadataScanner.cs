using System.Reflection;

namespace SpaceBattle.Lib;

/// <summary>
/// Scans a target assembly via reflection and produces pure metadata DTOs
/// for commands and adapter interfaces.
/// </summary>
public sealed class MetadataScanner : IMetadataScanner
{
    private static readonly HashSet<Type> DefaultInfrastructureInterfaces =
    [
        typeof(App.ICommand),
        typeof(ICommand),
        typeof(IUObject),
        typeof(IHandler),
        typeof(IStrategy),
        typeof(IInjectable)
    ];

    private readonly HashSet<Type> _excludedInterfaces;
    private readonly Func<Type, bool>? _customAdapterFilter;

    public MetadataScanner(
        IEnumerable<Type>? additionalExcludedInterfaces = null,
        Func<Type, bool>? customAdapterFilter = null)
    {
        _excludedInterfaces = new HashSet<Type>(DefaultInfrastructureInterfaces);
        if (additionalExcludedInterfaces is not null)
        {
            foreach (var excluded in additionalExcludedInterfaces)
            {
                _excludedInterfaces.Add(excluded);
            }
        }

        _customAdapterFilter = customAdapterFilter;
    }

    public MetadataScanResult Scan(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var commands = new List<CommandMetadata>();
        var adapterTypes = new HashSet<Type>();

        var commandTypes = assembly.GetTypes()
            .Where(t => t.IsClass
                        && !t.IsAbstract
                        && t.IsVisible
                        && typeof(App.ICommand).IsAssignableFrom(t)
                        && t.Name.EndsWith("Command", StringComparison.Ordinal))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var commandType in commandTypes)
        {
            var ctor = SelectConstructor(commandType);
            if (ctor is null)
            {
                continue;
            }

            var parameters = ctor.GetParameters();
            var paramMetadata = new List<ParameterMetadata>(parameters.Length);

            foreach (var param in parameters)
            {
                var isAdapter = IsAdapterInterfaceCore(param.ParameterType);
                if (isAdapter)
                {
                    adapterTypes.Add(param.ParameterType);
                }

                paramMetadata.Add(new ParameterMetadata(
                    param.Position,
                    param.ParameterType,
                    isAdapter,
                    param.Name!));
            }

            commands.Add(new CommandMetadata(commandType, paramMetadata));
        }

        var adapters = adapterTypes
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .Select(BuildAdapterMetadata)
            .ToList();

        return new MetadataScanResult(commands, adapters);
    }

    public static bool IsAdapterInterface(Type type)
    {
        return IsAdapterInterface(type, DefaultInfrastructureInterfaces);
    }

    private bool IsAdapterInterfaceCore(Type type)
    {
        return IsAdapterInterface(type, _excludedInterfaces)
            && (_customAdapterFilter is null || _customAdapterFilter(type));
    }

    private static bool IsAdapterInterface(Type type, IReadOnlySet<Type> excludedInterfaces)
    {
        ArgumentNullException.ThrowIfNull(type);

        if (!type.IsInterface || !type.IsVisible)
        {
            return false;
        }

        if (type.Namespace is not null &&
            (type.Namespace.Equals("System", StringComparison.Ordinal) ||
             type.Namespace.StartsWith("System.", StringComparison.Ordinal)))
        {
            return false;
        }

        if (excludedInterfaces.Contains(type))
        {
            return false;
        }

        return HasOnlyPropertyAccessors(type)
            && type.GetInterfaces().All(HasOnlyPropertyAccessors);
    }

    private static bool HasOnlyPropertyAccessors(Type interfaceType)
    {
        return interfaceType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .All(m => m.IsSpecialName);
    }

    private static ConstructorInfo? SelectConstructor(Type commandType)
    {
        var constructors = commandType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0)
        {
            return null;
        }

        return constructors
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
    }

    private static AdapterInterfaceMetadata BuildAdapterMetadata(Type interfaceType)
    {
        var properties = interfaceType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => new PropertyMetadata(
                p.Name,
                p.PropertyType,
                p.GetGetMethod(nonPublic: false) is not null,
                p.GetSetMethod(nonPublic: false) is not null))
            .ToList();

        return new AdapterInterfaceMetadata(interfaceType, properties);
    }
}
