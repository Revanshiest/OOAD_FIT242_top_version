namespace SpaceBattle.Lib;

/// <summary>
/// Defines naming and IoC key conventions for generated adapters, commands, and properties.
/// </summary>
public interface INamingConventions
{
    string GetCommandName(Type commandType);
    string GetCommandIoCKey(Type commandType);
    string GetAdapterName(Type interfaceType);
    string GetAdapterIoCKey(Type interfaceType);
    string GetAdapterFactoryName(Type interfaceType);
    string GetAdapterFactoryIoCKey(Type interfaceType);
    string GetPropertyGetKey(string propertyName);
    string GetPropertySetKey(string propertyName);
}
