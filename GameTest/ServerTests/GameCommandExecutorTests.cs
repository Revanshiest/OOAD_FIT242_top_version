using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameCommandExecutorTests
{
    private sealed class StubCommand : ICommand
    {
        public void Execute()
        {
        }
    }

    private static CommandSchemaRegistry BuildSchemas()
    {
        return CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
    }

    [Fact]
    public void Execute_ResolvesTargetAndBuildsPositionalArgs()
    {
        var game = new GameContext("game-1");
        var ship = new PropertyBagObject();
        var shipId = game.AddObject(ship);
        object?[]? received = null;
        var executor = new GameCommandExecutor(
            BuildSchemas(),
            (key, args) =>
            {
                Assert.Equal("Commands.SpaceBattle_Lib_MoveCommand", key);
                received = args;
                return new StubCommand();
            });
        var descriptor = new CommandDescriptor(
            "game-1",
            "session-1",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = shipId });

        executor.Execute(game, descriptor);

        Assert.NotNull(received);
        Assert.Same(ship, received![0]);
    }

    [Fact]
    public void Execute_ThrowsForUnknownSchemaMissingTargetAndMissingArg()
    {
        var game = new GameContext("game-1");
        var executor = new GameCommandExecutor(BuildSchemas(), (_, _) => new StubCommand());

        Assert.Throws<InvalidOperationException>(() => executor.Execute(game,
            new CommandDescriptor("game-1", "s", "m1", "NoSuchCommand", new Dictionary<string, object?>())));
        Assert.Throws<InvalidOperationException>(() => executor.Execute(game,
            new CommandDescriptor("game-1", "s", "m2", "SpaceBattle_Lib_MoveCommand",
                new Dictionary<string, object?> { ["targetId"] = "missing" })));
        Assert.Throws<InvalidOperationException>(() => executor.Execute(game,
            new CommandDescriptor("game-1", "s", "m3", "SpaceBattle_Lib_MoveCommand", new Dictionary<string, object?>())));
    }

    [Fact]
    public void Execute_ResolvesMultipleTargetsInOrder()
    {
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new StubScanner(new CommandMetadata(typeof(MoveCommand), [
                new ParameterMetadata(0, typeof(IMovable), true, "first"),
                new ParameterMetadata(1, typeof(IRotatable), true, "second")
            ])),
            new NamingConventions());
        var game = new GameContext("game-1");
        var first = new PropertyBagObject();
        var second = new PropertyBagObject();
        var firstId = game.AddObject(first);
        var secondId = game.AddObject(second);
        object?[]? received = null;
        var executor = new GameCommandExecutor(schemas, (_, args) =>
        {
            received = args;
            return new StubCommand();
        });
        var descriptor = new CommandDescriptor(
            "game-1",
            "s",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetIds"] = new[] { firstId, secondId } });

        executor.Execute(game, descriptor);

        Assert.Same(first, received![0]);
        Assert.Same(second, received[1]);
    }

    [Fact]
    public void Execute_ResolvesNonObjectArgsAndRejectsMissingArg()
    {
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new StubScanner(new CommandMetadata(typeof(MoveCommand), [
                new ParameterMetadata(0, typeof(IMovable), true, "obj"),
                new ParameterMetadata(1, typeof(int), false, "delta")
            ])),
            new NamingConventions());
        var game = new GameContext("game-1");
        var ship = new PropertyBagObject();
        var shipId = game.AddObject(ship);
        object?[]? received = null;
        var executor = new GameCommandExecutor(schemas, (_, args) =>
        {
            received = args;
            return new StubCommand();
        });

        executor.Execute(game, new CommandDescriptor(
            "game-1",
            "s",
            "m1",
            "SpaceBattle_Lib_MoveCommand",
            new Dictionary<string, object?> { ["targetId"] = shipId, ["delta"] = 7 }));

        Assert.Same(ship, received![0]);
        Assert.Equal(7, received[1]);

        Assert.Throws<InvalidOperationException>(() => executor.Execute(game,
            new CommandDescriptor(
                "game-1",
                "s",
                "m2",
                "SpaceBattle_Lib_MoveCommand",
                new Dictionary<string, object?> { ["targetId"] = shipId })));
    }

    [Fact]
    public void Execute_RejectsMissingMultipleTargets()
    {
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new StubScanner(new CommandMetadata(typeof(MoveCommand), [
                new ParameterMetadata(0, typeof(IMovable), true, "first"),
                new ParameterMetadata(1, typeof(IRotatable), true, "second")
            ])),
            new NamingConventions());
        var game = new GameContext("game-1");
        var executor = new GameCommandExecutor(schemas, (_, _) => new StubCommand());

        Assert.Throws<InvalidOperationException>(() => executor.Execute(game,
            new CommandDescriptor("game-1", "s", "m1", "SpaceBattle_Lib_MoveCommand", new Dictionary<string, object?>())));
    }

    [Fact]
    public void Executor_RejectsNullDependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new GameCommandExecutor(null!, (_, _) => null!));
        Assert.Throws<ArgumentNullException>(() => new GameCommandExecutor(BuildSchemas(), null!));
    }

    private sealed class StubScanner(params CommandMetadata[] commands) : IMetadataScanner
    {
        public MetadataScanResult Scan(System.Reflection.Assembly assembly) => new(commands, []);
    }
}
