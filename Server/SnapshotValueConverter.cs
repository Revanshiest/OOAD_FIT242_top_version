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
    public object? Convert(object? value)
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
            float single => single,
            double precision => precision,
            decimal money => money,
            Vector vector => vector.vector.ToArray(),
            MyAngle angle => ConvertAngle(angle),
            IDictionary<string, object?> dictionary => ConvertDictionary(dictionary),
            IEnumerable sequence => ConvertSequence(sequence),
            _ => throw new InvalidOperationException(
                $"Unsupported snapshot property type '{value.GetType().FullName}'.")
        };
    }

    private static SnapshotAngle ConvertAngle(MyAngle angle)
    {
        return new SnapshotAngle(
            GetPrivateIntField(angle, "n"),
            GetPrivateIntField(angle, "m"));
    }

    private static int GetPrivateIntField(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;

        return (int)field.GetValue(instance)!;
    }

    private object ConvertDictionary(IDictionary<string, object?> dictionary)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in dictionary)
        {
            result[pair.Key] = Convert(pair.Value);
        }

        return result;
    }

    private object?[] ConvertSequence(IEnumerable sequence)
    {
        var result = new List<object?>();
        foreach (var item in sequence)
        {
            result.Add(Convert(item));
        }

        return result.ToArray();
    }
}
