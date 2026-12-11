namespace SpaceBattle.Lib;

/// <summary>
/// Default naming conventions for IoC registration keys and generated type names.
/// </summary>
public sealed class NamingConventions : INamingConventions
{
    public string GetCommandName(Type commandType)
    {
        ArgumentNullException.ThrowIfNull(commandType);
        return SanitizeTypeName(commandType);
    }

    public string GetCommandIoCKey(Type commandType)
    {
        return $"Commands.{GetCommandName(commandType)}";
    }

    public string GetAdapterName(Type interfaceType)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        return $"{SanitizeTypeName(interfaceType)}Adapter";
    }

    public string GetAdapterIoCKey(Type interfaceType)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        return $"Adapter.{SanitizeTypeName(interfaceType)}";
    }

    public string GetAdapterFactoryName(Type interfaceType)
    {
        return $"{GetAdapterName(interfaceType)}Factory";
    }

    public string GetAdapterFactoryIoCKey(Type interfaceType)
    {
        ArgumentNullException.ThrowIfNull(interfaceType);
        return $"AdapterFactory.{SanitizeTypeName(interfaceType)}";
    }

    public string GetPropertyGetKey(string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        return $"Properties.{propertyName}";
    }

    public string GetPropertySetKey(string propertyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
        return $"Properties.{propertyName}.Set";
    }

    private static string SanitizeTypeName(Type type)
    {
        var raw = type.FullName ?? type.Name;
        return raw.Replace('.', '_').Replace('+', '_');
    }
}
