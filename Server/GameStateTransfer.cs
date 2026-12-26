using System.Reflection;
using System.Text.Json;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed record GameStateValue(string Type, string Data);

public sealed record GameObjectState(
    string ObjectId,
    IReadOnlyDictionary<string, GameStateValue> Properties);

public sealed record GameCommandState(
    string GameId,
    string SessionId,
    string MessageId,
    string CommandType,
    IReadOnlyDictionary<string, GameStateValue> Args,
    CommandSchedule? Schedule = null);

public sealed record GameScheduledCommandState(
    string GameId,
    string SessionId,
    string MessageId,
    long Sequence,
    long DueTick,
    string CommandType,
    IReadOnlyDictionary<string, GameStateValue> Args,
    long? EveryTicks,
    int? RemainingRepeats);

public sealed record GameSessionState(
    string GameId,
    string SessionId,
    string AccessToken,
    long CursorVersion,
    DateTimeOffset LastSeen);

public sealed record GameResultState(
    GameSnapshot? Snapshot,
    long DiffFloorVersion,
    IReadOnlyList<GameDiff> Diffs);

public sealed record GameStateSnapshot(
    string GameId,
    int SourceShardId,
    IReadOnlyList<GameObjectState> Objects,
    IReadOnlyList<GameCommandState> PendingCommands,
    long LastProgressUtcTicks,
    GameResultState Results,
    IReadOnlyList<GameSessionState> Sessions,
    long ClockTick,
    IReadOnlyList<GameScheduledCommandState> ScheduledCommands);

public interface IGameStateCodec
{
    GameStateValue Encode(object? value);

    object? Decode(GameStateValue value);
}

/// <summary>
/// Versioned value codec used when a game moves between shards or nodes.
/// Scalars and serializable payloads are stored through System.Text.Json;
/// game core types Vector and MyAngle have explicit reversible envelopes.
/// </summary>
public sealed class DefaultGameStateCodec : IGameStateCodec
{
    private static readonly FieldInfo AngleNumeratorField =
        typeof(MyAngle).GetField("n", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo AngleDenominatorField =
        typeof(MyAngle).GetField("m", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public GameStateValue Encode(object? value)
    {
        if (value is null)
        {
            return new GameStateValue("null", "");
        }

        if (value is Vector vector)
        {
            return new GameStateValue("vector", JsonSerializer.Serialize(vector.vector));
        }

        if (value is MyAngle angle)
        {
            var parts = new[]
            {
                (int)AngleNumeratorField.GetValue(angle)!,
                (int)AngleDenominatorField.GetValue(angle)!
            };
            return new GameStateValue("angle", JsonSerializer.Serialize(parts));
        }

        var type = value.GetType();
        try
        {
            return new GameStateValue(type.AssemblyQualifiedName!, JsonSerializer.Serialize(value, type));
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Unsupported game state value '{type.FullName}'.", ex);
        }
    }

    public object? Decode(GameStateValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        try
        {
            return value.Type switch
            {
                "null" => null,
                "vector" => new Vector(
                    JsonSerializer.Deserialize<int[]>(value.Data)
                    ?? throw new InvalidOperationException("Invalid vector state.")),
                "angle" => DecodeAngle(value.Data),
                _ => DecodeTyped(value)
            };
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Invalid game state value of type '{value.Type}'.", ex);
        }
    }

    private static object? DecodeTyped(GameStateValue value)
    {
        var type = Type.GetType(value.Type)
            ?? throw new InvalidOperationException($"Unsupported game state type '{value.Type}'.");
        return JsonSerializer.Deserialize(value.Data, type);
    }

    private static MyAngle DecodeAngle(string data)
    {
        var parts = JsonSerializer.Deserialize<int[]>(data)
            ?? throw new InvalidOperationException("Invalid angle state.");
        if (parts.Length != 2)
        {
            throw new InvalidOperationException("Invalid angle state.");
        }

        return new MyAngle(parts[0], parts[1]);
    }
}
