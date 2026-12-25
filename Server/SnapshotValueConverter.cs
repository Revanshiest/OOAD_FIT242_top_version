using System.Collections;
using System.Reflection;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>Converts a live property value into a snapshot-safe immutable value.</summary>
public interface ISnapshotValueConverter
{
    object? Convert(object? value);
}

/// <summary>
/// Converts the property types used by the game core. Unsupported types fail
/// loudly instead of silently disappearing from the snapshot.
/// </summary>
public sealed class DefaultSnapshotValueConverter : ISnapshotValueConverter
{
    private static readonly FieldInfo AngleNumeratorField =
        typeof(MyAngle).GetField("n", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo AngleDenominatorField =
        typeof(MyAngle).GetField("m", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public object? Convert(object? value)
    {
        return ConvertCore(value, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    private object? ConvertCore(object? value, HashSet<object> activeContainers)
    {
        return value switch
        {
            null => null,
            string text => text,
            bool flag => flag,
            byte number => number,
            sbyte signedByte => signedByte,
            short signedShort => signedShort,
            ushort unsignedShort => unsignedShort,
            int integer => integer,
            uint unsignedInteger => unsignedInteger,
            long longInteger => longInteger,
            ulong unsignedLong => unsignedLong,
            float single => float.IsFinite(single)
                ? single
                : throw new InvalidOperationException($"Non-finite float value '{single}' is not supported in snapshots."),
            double precision => double.IsFinite(precision)
                ? precision
                : throw new InvalidOperationException($"Non-finite double value '{precision}' is not supported in snapshots."),
            decimal money => money,
            Vector vector => vector.vector.ToArray(),
            MyAngle angle => ConvertAngle(angle),
            IDictionary<string, object?> dictionary => ConvertDictionary(dictionary, activeContainers),
            IEnumerable sequence => ConvertSequence(sequence, activeContainers),
            _ => throw new InvalidOperationException(
                $"Unsupported snapshot property type '{value.GetType().FullName}'.")
        };
    }

    private static SnapshotAngle ConvertAngle(MyAngle angle)
    {
        return new SnapshotAngle(
            (int)AngleNumeratorField.GetValue(angle)!,
            (int)AngleDenominatorField.GetValue(angle)!);
    }

    private object ConvertDictionary(IDictionary<string, object?> dictionary, HashSet<object> activeContainers)
    {
        if (!activeContainers.Add(dictionary))
        {
            throw new InvalidOperationException("Circular reference detected in snapshot dictionary.");
        }

        try
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in dictionary)
            {
                result[pair.Key] = ConvertCore(pair.Value, activeContainers);
            }

            return result;
        }
        finally
        {
            activeContainers.Remove(dictionary);
        }
    }

    private object?[] ConvertSequence(IEnumerable sequence, HashSet<object> activeContainers)
    {
        if (!activeContainers.Add(sequence))
        {
            throw new InvalidOperationException("Circular reference detected in snapshot sequence.");
        }

        try
        {
            var result = new List<object?>();
            foreach (var item in sequence)
            {
                result.Add(ConvertCore(item, activeContainers));
            }

            return result.ToArray();
        }
        finally
        {
            activeContainers.Remove(sequence);
        }
    }
}
