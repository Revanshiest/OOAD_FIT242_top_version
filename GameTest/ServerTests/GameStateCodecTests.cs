using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameStateCodecTests
{
    [Fact]
    public void EncodeDecode_RoundTripsSupportedValues()
    {
        var codec = new DefaultGameStateCodec();

        Assert.Null(codec.Decode(codec.Encode(null)));

        var values = new object[]
        {
            "abc",
            true,
            42,
            42L,
            1.5,
            2.5m,
            new Vector(1, 2),
            new MyAngle(2, 4),
            new[] { 1, 2 },
            new[] { "a", "b" }
        };

        foreach (var value in values)
        {
            Assert.Equal(value, codec.Decode(codec.Encode(value)));
        }
    }

    [Fact]
    public void Encode_UnsupportedValueThrowsInvalidOperation()
    {
        var codec = new DefaultGameStateCodec();

        var ex = Assert.Throws<InvalidOperationException>(() => codec.Encode(new IntPtr(1)));
        Assert.Contains("Unsupported", ex.Message);
    }

    [Fact]
    public void Decode_UnknownOrMalformedValueThrowsInvalidOperation()
    {
        var codec = new DefaultGameStateCodec();

        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("unknown", "")));
        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("vector", "not-json")));
        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("angle", "not-json")));
        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("vector", "null")));
        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("angle", "null")));
        Assert.Throws<InvalidOperationException>(() =>
            codec.Decode(new GameStateValue("angle", "[1,2,3]")));
        Assert.Throws<ArgumentNullException>(() => codec.Decode(null!));
    }
}
