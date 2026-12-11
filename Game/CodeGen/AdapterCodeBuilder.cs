namespace SpaceBattle.Lib;

/// <summary>
/// Generates C# source code for a single adapter class implementing a role interface over <see cref="IUObject"/>
/// and its factory using a Scriban <c>.txt</c> template.
/// </summary>
public sealed class AdapterCodeBuilder : IAdapterCodeBuilder
{
    private readonly INamingConventions _naming;
    private readonly ITemplateRenderer _renderer;

    public AdapterCodeBuilder(INamingConventions naming, ITemplateRenderer renderer)
    {
        _naming = naming ?? throw new ArgumentNullException(nameof(naming));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    }

    public string Build(AdapterInterfaceMetadata adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);

        var properties = new List<AdapterPropertyModel>();
        foreach (var prop in adapter.Properties)
        {
            if (!prop.CanRead && !prop.CanWrite)
            {
                continue;
            }

            properties.Add(new AdapterPropertyModel(
                Name: prop.Name,
                TypeName: TypeNameFormatter.Format(prop.PropertyType),
                CanRead: prop.CanRead,
                CanWrite: prop.CanWrite,
                GetKey: _naming.GetPropertyGetKey(prop.Name),
                SetKey: _naming.GetPropertySetKey(prop.Name)));
        }

        var model = new AdapterTemplateModel(
            AdapterName: _naming.GetAdapterName(adapter.InterfaceType),
            FactoryName: _naming.GetAdapterFactoryName(adapter.InterfaceType),
            InterfaceFullName: TypeNameFormatter.Format(adapter.InterfaceType),
            UObjectFullName: TypeNameFormatter.Format(typeof(IUObject)),
            Properties: properties);

        return _renderer.Render(model);
    }

    private sealed record AdapterTemplateModel(
        string AdapterName,
        string FactoryName,
        string InterfaceFullName,
        string UObjectFullName,
        IReadOnlyList<AdapterPropertyModel> Properties);

    private sealed record AdapterPropertyModel(
        string Name,
        string TypeName,
        bool CanRead,
        bool CanWrite,
        string GetKey,
        string SetKey);
}
