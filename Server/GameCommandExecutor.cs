using SpaceBattle.Lib;

namespace SpaceBattle.Server;

/// <summary>
/// Turns one queued descriptor into a real command inside its game: object
/// references are resolved from that game's dictionary, other values are
/// passed positionally to the registered command factory.
/// </summary>
public sealed class GameCommandExecutor
{
    private readonly CommandSchemaRegistry _schemas;
    private readonly Func<string, object?[], ICommand> _resolveCommand;

    public GameCommandExecutor(
        CommandSchemaRegistry schemas,
        Func<string, object?[], ICommand> resolveCommand)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(resolveCommand);
        _schemas = schemas;
        _resolveCommand = resolveCommand;
    }

    public void Execute(GameContext game, CommandDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(descriptor);

        if (!_schemas.TryGet(descriptor.CommandType, out var schema))
        {
            throw new InvalidOperationException($"Unknown command type '{descriptor.CommandType}'.");
        }

        var args = BuildArgs(game, schema!, descriptor);
        var command = _resolveCommand($"Commands.{descriptor.CommandType}", args);
        command.Execute();
    }

    private static object?[] BuildArgs(GameContext game, CommandSchema schema, CommandDescriptor descriptor)
    {
        var args = new List<object?>(schema.Parameters.Count);
        var objectIndex = 0;

        foreach (var parameter in schema.Parameters)
        {
            if (parameter.IsObjectReference)
            {
                args.Add(ResolveObject(game, descriptor, schema, objectIndex));
                objectIndex++;
                continue;
            }

            if (!descriptor.Args.TryGetValue(parameter.WireName, out var value))
            {
                throw new InvalidOperationException($"Missing argument '{parameter.WireName}' for command '{schema.CommandType}'.");
            }

            args.Add(value);
        }

        return args.ToArray();
    }

    private static IUObject ResolveObject(
        GameContext game,
        CommandDescriptor descriptor,
        CommandSchema schema,
        int objectIndex)
    {
        string objectId;
        if (schema.ObjectReferenceCount == 1)
        {
            if (!descriptor.Args.TryGetValue("targetId", out var raw) || raw is not string text)
            {
                throw new InvalidOperationException($"Missing object reference 'targetId' for command '{schema.CommandType}'.");
            }

            objectId = text;
        }
        else
        {
            if (!descriptor.Args.TryGetValue("targetIds", out var raw) ||
                raw is not IReadOnlyList<string> ids ||
                objectIndex >= ids.Count)
            {
                throw new InvalidOperationException($"Missing object reference 'targetIds[{objectIndex}]' for command '{schema.CommandType}'.");
            }

            objectId = ids[objectIndex];
        }

        if (!game.Items.TryGetValue(objectId, out var obj))
        {
            throw new InvalidOperationException($"Object '{objectId}' was not found in game '{game.GameId}'.");
        }

        return obj;
    }
}
