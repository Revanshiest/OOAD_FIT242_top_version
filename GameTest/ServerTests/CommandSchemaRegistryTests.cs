using System.Reflection;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class CommandSchemaRegistryTests
{
    private static CommandSchemaRegistry BuildRegistry()
    {
        return CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
    }

    [Fact]
    public void Build_IncludesAdapterCommandWithCanonicalTargetId()
    {
        var registry = BuildRegistry();

        Assert.True(registry.TryGet("SpaceBattle_Lib_MoveCommand", out var schema));
        Assert.NotNull(schema);
        Assert.Equal(1, schema!.ObjectReferenceCount);
        Assert.Contains(schema.Parameters, p => p.WireName == "targetId" && p.IsObjectReference);
        Assert.NotEmpty(registry.Schemas);
    }

    [Fact]
    public void Build_IncludesSupportedPrimitiveArrayListAndDictionaryParameters()
    {
        var command = new CommandMetadata(typeof(MoveCommand), [
            new ParameterMetadata(0, typeof(string), false, "name"),
            new ParameterMetadata(1, typeof(int), false, "delta"),
            new ParameterMetadata(2, typeof(Vector), false, "velocity"),
            new ParameterMetadata(3, typeof(MyAngle), false, "angle"),
            new ParameterMetadata(4, typeof(bool), false, "flag"),
            new ParameterMetadata(5, typeof(int[]), false, "numbers"),
            new ParameterMetadata(6, typeof(List<int>), false, "values"),
            new ParameterMetadata(7, typeof(Dictionary<string, object?>), false, "meta")
        ]);
        var registry = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new StubScanner(command),
            new NamingConventions());

        Assert.True(registry.TryGet("SpaceBattle_Lib_MoveCommand", out var schema));
        Assert.Equal(
            ["name", "delta", "velocity", "angle", "flag", "numbers", "values", "meta"],
            schema!.Parameters.Select(p => p.WireName));
    }

    [Fact]
    public void Build_UsesTargetIdsForMultipleAdaptersAndFallbackNameForUnnamedParameter()
    {
        var command = new CommandMetadata(typeof(MoveCommand), [
            new ParameterMetadata(0, typeof(IMovable), true, "first"),
            new ParameterMetadata(1, typeof(IRotatable), true, "second"),
            new ParameterMetadata(2, typeof(int), false)
        ]);
        var registry = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new StubScanner(command),
            new NamingConventions());

        Assert.True(registry.TryGet("SpaceBattle_Lib_MoveCommand", out var schema));
        Assert.Equal(2, schema!.ObjectReferenceCount);
        Assert.Equal(["targetIds", "targetIds", "arg2"], schema.Parameters.Select(p => p.WireName));
    }

    [Fact]
    public void Build_ThrowsOnDuplicateCommandSchema()
    {
        var command = new CommandMetadata(typeof(MoveCommand), []);
        Assert.Throws<InvalidOperationException>(() =>
            CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new StubScanner(command, command), new NamingConventions()));
    }

    [Fact]
    public void Build_ExcludesCommandsWithNonWireParameters()
    {
        var registry = BuildRegistry();

        Assert.False(registry.TryGet("SpaceBattle_Lib_GameCommand", out _));
        Assert.False(registry.TryGet("SpaceBattle_Lib_MacroCommand", out _));
        Assert.False(registry.TryGet("SpaceBattle_Lib_DetectCollisionCommand", out _));
    }

    private sealed class StubScanner(params CommandMetadata[] commands) : IMetadataScanner
    {
        public MetadataScanResult Scan(Assembly assembly) => new(commands, []);
    }

    [Fact]
    public void Registry_ThrowsForNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() =>
            CommandSchemaRegistry.Build(null!, new MetadataScanner(), new NamingConventions()));
        Assert.Throws<ArgumentNullException>(() =>
            CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, null!, new NamingConventions()));
        Assert.Throws<ArgumentNullException>(() =>
            CommandSchemaRegistry.Build(typeof(MoveCommand).Assembly, new MetadataScanner(), null!));
    }
}
