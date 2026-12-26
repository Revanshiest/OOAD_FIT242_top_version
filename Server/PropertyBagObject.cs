using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>
/// Dictionary-backed <see cref="IUObject"/> for objects owned by a game context.
/// Instances are confined to a single game thread by the scheduler design.
/// </summary>
public sealed class PropertyBagObject : IUObject
{
    private readonly Dictionary<string, object?> _properties = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, object?> Properties =>
        new Dictionary<string, object?>(_properties, StringComparer.Ordinal);

    public static PropertyBagObject FromProperties(IReadOnlyDictionary<string, object?> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var obj = new PropertyBagObject();
        foreach (var pair in properties)
        {
            obj.setProperty(pair.Key, pair.Value!);
        }

        return obj;
    }

    public void setProperty(string key, object value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        _properties[key] = value;
    }

    public object getProperty(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_properties.TryGetValue(key, out var value))
        {
            throw new KeyNotFoundException($"Property '{key}' was not found.");
        }

        return value!;
    }
}
