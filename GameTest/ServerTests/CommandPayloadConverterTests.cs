using System.Text.Json;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class CommandPayloadConverterTests
{
    private readonly CommandPayloadConverter _converter = new();

    private static JsonElement Parse(string json)
    {
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static CommandSchema Schema(params CommandParameterSchema[] parameters)
    {
        var objectCount = parameters.Count(p => p.IsObjectReference && p.WireName == "targetIds")
            + parameters.Count(p => p.IsObjectReference && p.WireName == "targetId");
        return new CommandSchema("TestCommand", parameters, objectCount);
    }

    [Fact]
    public void Convert_ConvertsTargetAndPrimitiveVectorAngleAndList()
    {
        var schema = Schema(
            new CommandParameterSchema("targetId", typeof(IMovable), true),
            new CommandParameterSchema("delta", typeof(int), false),
            new CommandParameterSchema("velocity", typeof(Vector), false),
            new CommandParameterSchema("angle", typeof(MyAngle), false),
            new CommandParameterSchema("tags", typeof(List<string>), false),
            new CommandParameterSchema("meta", typeof(Dictionary<string, object?>), false),
            new CommandParameterSchema("maybe", typeof(int?), false));
        var args = Parse("""
            {
              "targetId": "ship-1",
              "delta": 7,
              "velocity": [3, -5],
              "angle": { "numerator": 6, "denominator": 4 },
              "tags": ["a", "b"],
              "meta": { "count": 2, "name": "x", "flags": [true, null] },
              "maybe": null
            }
            """);

        var converted = _converter.Convert(schema, args);

        Assert.Equal("ship-1", converted["targetId"]);
        Assert.Equal(7, converted["delta"]);
        Assert.Equal(new Vector(3, -5), converted["velocity"]);
        Assert.Equal(new MyAngle(3, 2), converted["angle"]);
        Assert.Equal(new List<string> { "a", "b" }, converted["tags"]);
        var meta = Assert.IsType<Dictionary<string, object?>>(converted["meta"]);
        Assert.Equal(2L, meta["count"]);
        Assert.Equal("x", meta["name"]);
        Assert.Null(converted["maybe"]);
    }

    [Fact]
    public void Convert_ConvertsMultipleObjectReferences()
    {
        var schema = new CommandSchema(
            "PairCommand",
            [
                new CommandParameterSchema("targetIds", typeof(IMovable), true),
                new CommandParameterSchema("targetIds", typeof(IMovable), true)
            ],
            2);

        var converted = _converter.Convert(schema, Parse("""{ "targetIds": ["a", "b"] }"""));

        Assert.Equal(new[] { "a", "b" }, converted["targetIds"]);
    }

    public static IEnumerable<object?[]> PrimitiveParameterValues()
    {
        yield return new object?[] { typeof(byte), "1", (byte)1 };
        yield return new object?[] { typeof(sbyte), "-1", (sbyte)-1 };
        yield return new object?[] { typeof(short), "-2", (short)-2 };
        yield return new object?[] { typeof(ushort), "2", (ushort)2 };
        yield return new object?[] { typeof(int), "-3", -3 };
        yield return new object?[] { typeof(uint), "3", 3u };
        yield return new object?[] { typeof(long), "-4", -4L };
        yield return new object?[] { typeof(ulong), "4", 4UL };
        yield return new object?[] { typeof(float), "1.5", 1.5f };
        yield return new object?[] { typeof(double), "2.5", 2.5d };
        yield return new object?[] { typeof(decimal), "3.5", 3.5m };
    }

    [Theory]
    [MemberData(nameof(PrimitiveParameterValues))]
    public void Convert_ConvertsPrimitiveParameterTypes(Type type, string json, object expected)
    {
        var schema = Schema(new CommandParameterSchema("value", type, false));

        var converted = _converter.Convert(schema, Parse($$"""{ "value": {{json}} }"""));

        Assert.Equal(expected, converted["value"]);
    }

    public static IEnumerable<object?[]> InvalidPrimitiveParameterValues()
    {
        yield return new object?[] { typeof(byte), "999" };
        yield return new object?[] { typeof(sbyte), "999" };
        yield return new object?[] { typeof(short), "999999" };
        yield return new object?[] { typeof(ushort), "-1" };
        yield return new object?[] { typeof(uint), "-1" };
        yield return new object?[] { typeof(long), "9999999999999999999999" };
        yield return new object?[] { typeof(ulong), "-1" };
        yield return new object?[] { typeof(float), "1e100" };
        yield return new object?[] { typeof(double), "1e1000" };
        yield return new object?[] { typeof(decimal), "1e100" };
    }

    [Theory]
    [MemberData(nameof(InvalidPrimitiveParameterValues))]
    public void Convert_RejectsOutOfRangePrimitiveParameterTypes(Type type, string json)
    {
        var schema = Schema(new CommandParameterSchema("value", type, false));

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema,
                Parse($$"""{ "value": {{json}} }"""))).Kind);
    }

    [Fact]
    public void Convert_RejectsDuplicateMissingAndInvalidTargetIds()
    {
        var targetSchema = Schema(new CommandParameterSchema("targetId", typeof(IMovable), true));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(targetSchema,
                Parse("""{ "targetId": "a", "targetId": "b" }"""))).Kind);

        var intSchema = Schema(new CommandParameterSchema("delta", typeof(int), false));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(intSchema, Parse("""{}"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(intSchema, Parse("""{ "delta": null }"""))).Kind);

        var pairSchema = new CommandSchema(
            "PairCommand",
            [
                new CommandParameterSchema("targetIds", typeof(IMovable), true),
                new CommandParameterSchema("targetIds", typeof(IMovable), true)
            ],
            2);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(pairSchema,
                Parse("""{ "targetIds": "a" }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(pairSchema,
                Parse("""{ "targetIds": ["a"] }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(pairSchema,
                Parse("""{ "targetIds": [1, "b"] }"""))).Kind);
    }

    [Fact]
    public void Convert_RejectsInvalidBoolStringArrayListDictionaryAndUnsupportedValues()
    {
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("flag", typeof(bool), false)),
                Parse("""{ "flag": "yes" }"""))).Kind);
        Assert.Equal(true, _converter.Convert(
            Schema(new CommandParameterSchema("flag", typeof(bool), false)),
            Parse("""{ "flag": true }"""))["flag"]);

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("name", typeof(string), false)),
                Parse("""{ "name": 1 }"""))).Kind);

        var numbers = _converter.Convert(
            Schema(new CommandParameterSchema("numbers", typeof(int[]), false)),
            Parse("""{ "numbers": [1, 2] }"""));
        Assert.Equal(new[] { 1, 2 }, numbers["numbers"]);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("numbers", typeof(int[]), false)),
                Parse("""{ "numbers": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("values", typeof(List<int>), false)),
                Parse("""{ "values": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("meta", typeof(Dictionary<string, object?>), false)),
                Parse("""{ "meta": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(
                Schema(new CommandParameterSchema("set", typeof(HashSet<int>), false)),
                Parse("""{ "set": [1] }"""))).Kind);

        var nested = _converter.Convert(
            Schema(new CommandParameterSchema("meta", typeof(Dictionary<string, object?>), false)),
            Parse("""{ "meta": { "flag": false, "nested": { "x": 1 }, "ratio": 1.5 } }"""))["meta"];
        var meta = Assert.IsType<Dictionary<string, object?>>(nested);
        Assert.Equal(false, meta["flag"]);
        Assert.Equal(1.5d, meta["ratio"]);
        Assert.Equal(1L, Assert.IsType<Dictionary<string, object?>>(meta["nested"])["x"]);
    }

    [Fact]
    public void Convert_RejectsInvalidVectorAndAngleShapesAndUnsupportedPrimitive()
    {
        var vectorSchema = Schema(new CommandParameterSchema("velocity", typeof(Vector), false));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(vectorSchema,
                Parse("""{ "velocity": "x" }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(vectorSchema,
                Parse("""{ "velocity": [1, "x"] }"""))).Kind);

        var angleSchema = Schema(new CommandParameterSchema("angle", typeof(MyAngle), false));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(angleSchema,
                Parse("""{ "angle": { "numerator": 1 } }"""))).Kind);

        var pointerSchema = Schema(new CommandParameterSchema("value", typeof(IntPtr), false));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(pointerSchema,
                Parse("""{ "value": 1 }"""))).Kind);

        var intSchema = Schema(new CommandParameterSchema("value", typeof(int), false));
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(intSchema,
                Parse("""{ "value": 9999999999 }"""))).Kind);
    }

    [Fact]
    public void Convert_RejectsMissingWrongAndUnknownFields()
    {
        var schema = Schema(new CommandParameterSchema("targetId", typeof(IMovable), true));

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema, Parse("""{}"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema, Parse("""{ "targetId": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema, Parse("""{ "targetId": "a", "extra": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema, Parse("""[]"""))).Kind);
    }

    [Fact]
    public void Convert_RejectsBadVectorAngleAndNullableValues()
    {
        var schema = Schema(
            new CommandParameterSchema("velocity", typeof(Vector), false),
            new CommandParameterSchema("angle", typeof(MyAngle), false),
            new CommandParameterSchema("count", typeof(int?), false));

        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema,
                Parse("""{ "velocity": [], "angle": { "numerator": 1, "denominator": 2 }, "count": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema,
                Parse("""{ "velocity": [1], "angle": { "numerator": 1, "denominator": 0 }, "count": 1 }"""))).Kind);
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() => _converter.Convert(schema,
                Parse("""{ "velocity": [1], "angle": { "numerator": 1, "denominator": 2 }, "count": "x" }"""))).Kind);
    }
}
