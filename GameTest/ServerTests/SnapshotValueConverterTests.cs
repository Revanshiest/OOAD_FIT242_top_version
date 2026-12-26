using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class SnapshotValueConverterTests
{
    private readonly DefaultSnapshotValueConverter _converter = new();

    public static IEnumerable<object?[]> PrimitiveValues()
    {
        yield return new object?[] { null };
        yield return new object?[] { "text" };
        yield return new object?[] { true };
        yield return new object?[] { (byte)1 };
        yield return new object?[] { (sbyte)-1 };
        yield return new object?[] { (short)-2 };
        yield return new object?[] { (ushort)2 };
        yield return new object?[] { -3 };
        yield return new object?[] { 3u };
        yield return new object?[] { -4L };
        yield return new object?[] { 4UL };
        yield return new object?[] { 1.5f };
        yield return new object?[] { 2.5d };
        yield return new object?[] { 3.5m };
    }

    [Theory]
    [MemberData(nameof(PrimitiveValues))]
    public void Convert_ReturnsPrimitiveValues(object? value)
    {
        Assert.Equal(value, _converter.Convert(value));
    }

    [Fact]
    public void Convert_ConvertsGenericDictionaryAndSequence()
    {
        var dictionary = new Dictionary<string, object?>
        {
            ["Pos"] = new Vector(1, 2),
            ["Name"] = "ship"
        };

        var convertedDictionary = Assert.IsType<Dictionary<string, object?>>(_converter.Convert(dictionary));
        Assert.Equal(new[] { 1, 2 }, convertedDictionary["Pos"]);
        Assert.Equal("ship", convertedDictionary["Name"]);

        var convertedSequence = Assert.IsType<object[]>(_converter.Convert(new List<int> { 4, 5 }));
        Assert.Equal(new object?[] { 4, 5 }, convertedSequence);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Convert_ThrowsForNonFiniteFloat(float value)
    {
        Assert.Throws<InvalidOperationException>(() => _converter.Convert(value));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Convert_ThrowsForNonFiniteDouble(double value)
    {
        Assert.Throws<InvalidOperationException>(() => _converter.Convert(value));
    }

    [Fact]
    public void Convert_ThrowsForCircularReferenceButAllowsSharedReference()
    {
        var shared = new List<int> { 1, 2 };
        var container = new Dictionary<string, object?>
        {
            ["a"] = shared,
            ["b"] = shared
        };
        var converted = Assert.IsType<Dictionary<string, object?>>(_converter.Convert(container));
        Assert.Equal(new object?[] { 1, 2 }, converted["a"]);
        Assert.Equal(new object?[] { 1, 2 }, converted["b"]);

        var cyclicList = new List<object?>();
        cyclicList.Add(cyclicList);
        Assert.Throws<InvalidOperationException>(() => _converter.Convert(cyclicList));

        var cyclicDict = new Dictionary<string, object?>();
        cyclicDict["self"] = cyclicDict;
        Assert.Throws<InvalidOperationException>(() => _converter.Convert(cyclicDict));
    }

    [Fact]
    public void Convert_ThrowsForUnsupportedType()
    {
        Assert.Throws<InvalidOperationException>(() => _converter.Convert(new object()));
    }
}
