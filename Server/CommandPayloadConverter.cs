using System.Collections;
using System.Text.Json;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>
/// Validates a named JSON argument object against a command schema and
/// converts it to serializable descriptor values.
/// </summary>
public sealed class CommandPayloadConverter
{
    private readonly IReadOnlyDictionary<Type, Func<JsonElement, string, object?>> _scalarConverters;
    private readonly IReadOnlyList<(Func<Type, bool> CanConvert, Func<JsonElement, Type, string, object?> Convert)> _shapeConverters;

    public CommandPayloadConverter()
    {
        _scalarConverters = new Dictionary<Type, Func<JsonElement, string, object?>>
        {
            [typeof(string)] = static (value, wireName) => RequireKind(value, JsonValueKind.String, wireName).GetString(),
            [typeof(bool)] = ConvertBool,
            [typeof(byte)] = ConvertByte,
            [typeof(sbyte)] = ConvertSByte,
            [typeof(short)] = ConvertInt16,
            [typeof(ushort)] = ConvertUInt16,
            [typeof(int)] = ConvertInt32,
            [typeof(uint)] = ConvertUInt32,
            [typeof(long)] = ConvertInt64,
            [typeof(ulong)] = ConvertUInt64,
            [typeof(float)] = ConvertSingle,
            [typeof(double)] = ConvertDouble,
            [typeof(decimal)] = ConvertDecimal,
            [typeof(Vector)] = static (value, wireName) => ConvertVector(value, wireName),
            [typeof(MyAngle)] = static (value, wireName) => ConvertAngle(value, wireName)
        };
        _shapeConverters =
        [
            (static type => type.IsArray,
                (value, type, wireName) => ConvertArray(value, type.GetElementType()!, wireName)),
            (static type => IsGenericDictionary(type, out _),
                (value, _, wireName) => ConvertDictionary(value, wireName)),
            (static type => IsGenericList(type, out _),
                (value, type, wireName) =>
                {
                    IsGenericList(type, out var elementType);
                    return ConvertList(value, type, elementType!, wireName);
                })
        ];
    }

    public IReadOnlyDictionary<string, object?> Convert(CommandSchema schema, JsonElement args)
    {
        ArgumentNullException.ThrowIfNull(schema);

        if (args.ValueKind != JsonValueKind.Object)
        {
            throw BadRequest("args must be a JSON object.");
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in args.EnumerateObject())
        {
            if (!fields.TryAdd(property.Name, property.Value))
            {
                throw BadRequest($"Duplicate field '{property.Name}'.");
            }
        }

        var expected = new HashSet<string>(StringComparer.Ordinal);
        if (schema.ObjectReferenceCount == 1)
        {
            expected.Add("targetId");
        }
        else if (schema.ObjectReferenceCount > 1)
        {
            expected.Add("targetIds");
        }

        foreach (var parameter in schema.Parameters.Where(p => !p.IsObjectReference))
        {
            expected.Add(parameter.WireName);
        }

        var unknown = fields.Keys.Where(name => !expected.Contains(name)).OrderBy(name => name, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            throw BadRequest($"Unknown field '{unknown[0]}'.");
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        ConvertObjectReferences(schema, fields, result);

        foreach (var parameter in schema.Parameters.Where(p => !p.IsObjectReference))
        {
            if (!fields.TryGetValue(parameter.WireName, out var value))
            {
                throw BadRequest($"Missing required field '{parameter.WireName}'.");
            }

            result[parameter.WireName] = ConvertValue(value, parameter.ParameterType, parameter.WireName);
        }

        return result;
    }

    private static void ConvertObjectReferences(
        CommandSchema schema,
        IReadOnlyDictionary<string, JsonElement> fields,
        Dictionary<string, object?> result)
    {
        if (schema.ObjectReferenceCount == 0)
        {
            return;
        }

        if (schema.ObjectReferenceCount == 1)
        {
            result["targetId"] = RequireObjectReference(fields, "targetId");
            return;
        }

        if (!fields.TryGetValue("targetIds", out var array) ||
            array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() != schema.ObjectReferenceCount)
        {
            throw BadRequest($"Field 'targetIds' must be an array of {schema.ObjectReferenceCount} object ids.");
        }

        result["targetIds"] = array.EnumerateArray()
            .Select((item, index) => RequireObjectReference(item, $"targetIds[{index}]"))
            .ToArray();
    }

    private static string RequireObjectReference(
        IReadOnlyDictionary<string, JsonElement> fields,
        string wireName)
    {
        if (!fields.TryGetValue(wireName, out var value))
        {
            throw BadRequest($"Missing required field '{wireName}'.");
        }

        return RequireObjectReference(value, wireName);
    }

    private static string RequireObjectReference(JsonElement value, string wireName)
    {
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw BadRequest($"Field '{wireName}' must be a non-empty object id string.");
        }

        return value.GetString()!;
    }

    private object? ConvertValue(JsonElement value, Type targetType, string wireName)
    {
        var underlying = Nullable.GetUnderlyingType(targetType);
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (underlying is not null)
            {
                return null;
            }

            throw BadRequest($"Field '{wireName}' must not be null.");
        }

        var type = underlying ?? targetType;

        if (_scalarConverters.TryGetValue(type, out var scalarConverter))
        {
            return scalarConverter(value, wireName);
        }

        foreach (var (canConvert, convert) in _shapeConverters)
        {
            if (canConvert(type))
            {
                return convert(value, type, wireName);
            }
        }

        throw BadRequest($"Field '{wireName}' has unsupported type '{targetType.FullName}'.");
    }

    private static object ConvertBool(JsonElement value, string wireName)
    {
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw BadRequest($"Field '{wireName}' must be a boolean.");
        }

        return value.GetBoolean();
    }

    private static object ConvertByte(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "Byte") && value.TryGetByte(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Byte.");
    }

    private static object ConvertSByte(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "SByte") && value.TryGetSByte(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid SByte.");
    }

    private static object ConvertInt16(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "Int16") && value.TryGetInt16(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Int16.");
    }

    private static object ConvertUInt16(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "UInt16") && value.TryGetUInt16(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid UInt16.");
    }

    private static object ConvertInt32(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "Int32") && value.TryGetInt32(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Int32.");
    }

    private static object ConvertUInt32(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "UInt32") && value.TryGetUInt32(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid UInt32.");
    }

    private static object ConvertInt64(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "Int64") && value.TryGetInt64(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Int64.");
    }

    private static object ConvertUInt64(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "UInt64") && value.TryGetUInt64(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid UInt64.");
    }

    private static object ConvertSingle(JsonElement value, string wireName)
    {
        RequireNumber(value, wireName, "Single");
        var result = value.GetSingle();
        return float.IsFinite(result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Single.");
    }

    private static object ConvertDouble(JsonElement value, string wireName)
    {
        RequireNumber(value, wireName, "Double");
        var result = value.GetDouble();
        return double.IsFinite(result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Double.");
    }

    private static object ConvertDecimal(JsonElement value, string wireName)
    {
        return RequireNumber(value, wireName, "Decimal") && value.TryGetDecimal(out var result)
            ? result
            : throw BadRequest($"Field '{wireName}' must be a valid Decimal.");
    }

    private static bool RequireNumber(JsonElement value, string wireName, string typeName)
    {
        if (value.ValueKind != JsonValueKind.Number)
        {
            throw BadRequest($"Field '{wireName}' must be a valid {typeName}.");
        }

        return true;
    }

    private static Vector ConvertVector(JsonElement value, string wireName)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw BadRequest($"Field '{wireName}' must be an array of integers.");
        }

        var numbers = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var number))
            {
                throw BadRequest($"Field '{wireName}' must be an array of integers.");
            }

            numbers.Add(number);
        }

        return ConvertOrBadRequest(
            () => new Vector(numbers.ToArray()),
            $"Field '{wireName}' must be a non-empty array of integers.");
    }

    private static MyAngle ConvertAngle(JsonElement value, string wireName)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("numerator", out var numerator) || numerator.ValueKind != JsonValueKind.Number || !numerator.TryGetInt32(out var n) ||
            !value.TryGetProperty("denominator", out var denominator) || denominator.ValueKind != JsonValueKind.Number || !denominator.TryGetInt32(out var d))
        {
            throw BadRequest($"Field '{wireName}' must be an object with integer numerator and denominator.");
        }

        return ConvertOrBadRequest(
            () => new MyAngle(n, d),
            $"Field '{wireName}' has an invalid angle.");
    }

    private static T ConvertOrBadRequest<T>(Func<T> convert, string message)
    {
        try
        {
            return convert();
        }
        catch (ArgumentException)
        {
            throw BadRequest(message);
        }
    }

    private object ConvertArray(JsonElement value, Type elementType, string wireName)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw BadRequest($"Field '{wireName}' must be an array.");
        }

        var items = value.EnumerateArray().ToList();
        var array = Array.CreateInstance(elementType, items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            array.SetValue(ConvertValue(items[i], elementType, $"{wireName}[{i}]"), i);
        }

        return array;
    }

    private object ConvertList(JsonElement value, Type targetType, Type elementType, string wireName)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw BadRequest($"Field '{wireName}' must be an array.");
        }

        var listType = typeof(List<>).MakeGenericType(elementType);
        var list = (IList)Activator.CreateInstance(listType)!;
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            list.Add(ConvertValue(item, elementType, $"{wireName}[{index}]"));
            index++;
        }

        return list;
    }

    private static Dictionary<string, object?> ConvertDictionary(JsonElement value, string wireName)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw BadRequest($"Field '{wireName}' must be an object.");
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            result[property.Name] = ConvertGenericJson(property.Value);
        }

        return result;
    }

    private static object? ConvertGenericJson(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => ConvertGenericNumber(value),
            JsonValueKind.Array => value.EnumerateArray().Select(ConvertGenericJson).ToArray(),
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(
                p => p.Name,
                p => ConvertGenericJson(p.Value),
                StringComparer.Ordinal),
            _ => null
        };
    }

    private static object ConvertGenericNumber(JsonElement value)
    {
        if (value.TryGetInt64(out var integer))
        {
            return integer;
        }

        return value.GetDouble();
    }

    private static bool IsGenericList(Type type, out Type? elementType)
    {
        elementType = null;
        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        if (definition != typeof(List<>) &&
            definition != typeof(IList<>) &&
            definition != typeof(IReadOnlyList<>) &&
            definition != typeof(IEnumerable<>))
        {
            return false;
        }

        elementType = type.GetGenericArguments()[0];
        return true;
    }

    private static bool IsGenericDictionary(Type type, out Type? valueType)
    {
        valueType = null;
        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if ((definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>)) &&
            arguments[0] == typeof(string) &&
            arguments[1] == typeof(object))
        {
            valueType = arguments[1];
            return true;
        }

        return false;
    }

    private static JsonElement RequireKind(JsonElement value, JsonValueKind kind, string wireName)
    {
        if (value.ValueKind != kind)
        {
            throw BadRequest($"Field '{wireName}' has an invalid JSON kind.");
        }

        return value;
    }

    private static ServerEndpointException BadRequest(string message)
    {
        return new ServerEndpointException(ServerEndpointErrorKind.BadRequest, message);
    }
}
