using System.Collections;

namespace SpaceBattle.Server;

/// <summary>
/// Builds visible snapshots from allowlisted properties and produces at most
/// one diff per capture when the visible state actually changed.
/// </summary>
public sealed class GameSnapshotBuilder
{
    private readonly HashSet<string> _allowedProperties;
    private readonly ISnapshotValueConverter _converter;

    public GameSnapshotBuilder(
        IReadOnlySet<string> allowedProperties,
        ISnapshotValueConverter converter)
    {
        ArgumentNullException.ThrowIfNull(allowedProperties);
        ArgumentNullException.ThrowIfNull(converter);
        _allowedProperties = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        _converter = converter;
    }

    public GameDiff? Capture(GameContext game)
    {
        ArgumentNullException.ThrowIfNull(game);

        var current = BuildObjects(game);
        var previous = game.CurrentSnapshot;
        var fromVersion = previous?.Version ?? 0;

        List<string> removed = previous is null
            ? []
            : previous.Objects.Keys.Where(id => !current.ContainsKey(id)).ToList();
        removed.Sort(StringComparer.Ordinal);

        var upsert = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var (objectId, properties) in current)
        {
            if (previous is null || !previous.Objects.TryGetValue(objectId, out var previousProperties))
            {
                upsert[objectId] = properties;
                continue;
            }

            var changed = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var propertyName in _allowedProperties)
            {
                var hasCurrent = properties.TryGetValue(propertyName, out var currentValue);
                var hasPrevious = previousProperties.TryGetValue(propertyName, out var previousValue);

                if (!hasCurrent && !hasPrevious)
                {
                    continue;
                }

                if (hasCurrent && hasPrevious && ValuesEqual(currentValue, previousValue))
                {
                    continue;
                }

                changed[propertyName] = hasCurrent ? currentValue : null;
            }

            if (changed.Count > 0)
            {
                upsert[objectId] = changed;
            }
        }

        if (previous is not null && upsert.Count == 0 && removed.Count == 0)
        {
            return null;
        }

        var toVersion = fromVersion + 1;
        game.CurrentSnapshot = new GameSnapshot(toVersion, current);
        return new GameDiff(fromVersion, toVersion, upsert, removed);
    }

    private Dictionary<string, IReadOnlyDictionary<string, object?>> BuildObjects(GameContext game)
    {
        var objects = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);

        foreach (var (objectId, obj) in game.Items)
        {
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var propertyName in _allowedProperties)
            {
                object? rawValue;
                try
                {
                    rawValue = obj.getProperty(propertyName);
                }
                catch (KeyNotFoundException)
                {
                    continue;
                }

                properties[propertyName] = _converter.Convert(rawValue);
            }

            objects[objectId] = properties;
        }

        return objects;
    }

    private static readonly IReadOnlyList<(
        Func<object, object, bool> CanCompare,
        Func<object, object, bool> Compare)> EqualityStrategies =
    [
        (static (left, right) => left is IDictionary<string, object?> && right is IDictionary<string, object?>,
            static (left, right) => DictionariesEqual(
                (IDictionary<string, object?>)left,
                (IDictionary<string, object?>)right)),
        (static (left, right) => left is IEnumerable && right is IEnumerable && left is not string && right is not string,
            static (left, right) => SequencesEqual((IEnumerable)left, (IEnumerable)right)),
        (static (_, _) => true,
            static (left, right) => Equals(left, right))
    ];

    private static bool ValuesEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        var strategy = EqualityStrategies.First(strategy => strategy.CanCompare(left, right));
        return strategy.Compare(left, right);
    }

    private static bool DictionariesEqual(
        IDictionary<string, object?> left,
        IDictionary<string, object?> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        return left.All(pair =>
            right.TryGetValue(pair.Key, out var rightValue) &&
            ValuesEqual(pair.Value, rightValue));
    }

    private static bool SequencesEqual(IEnumerable left, IEnumerable right)
    {
        var leftEnumerator = left.GetEnumerator();
        var rightEnumerator = right.GetEnumerator();
        try
        {
            while (true)
            {
                var hasLeft = leftEnumerator.MoveNext();
                var hasRight = rightEnumerator.MoveNext();

                if (hasLeft != hasRight)
                {
                    return false;
                }

                if (!hasLeft)
                {
                    return true;
                }

                if (!ValuesEqual(leftEnumerator.Current, rightEnumerator.Current))
                {
                    return false;
                }
            }
        }
        finally
        {
            (leftEnumerator as IDisposable)?.Dispose();
            (rightEnumerator as IDisposable)?.Dispose();
        }
    }
}
