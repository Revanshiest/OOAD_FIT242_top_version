using System.Collections;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public interface IGameStateSizeEstimator
{
    long EstimateValue(object? value);

    long EstimateCommand(CommandDescriptor command);

    long EstimateScheduledCommand(ScheduledGameCommand command);

    long EstimateSnapshot(GameSnapshot snapshot);

    long EstimateDiff(GameDiff diff);
}

/// <summary>
/// Fast deterministic in-memory size estimate used by shard memory accounting.
/// Values are approximate bytes including a small structural overhead.
/// </summary>
public sealed class DefaultGameStateSizeEstimator : IGameStateSizeEstimator
{
    public long EstimateValue(object? value)
    {
        return value switch
        {
            null => 0,
            string text => 24 + 2L * text.Length,
            bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double => 8,
            decimal => 16,
            Vector vector => 32 + 4L * vector.Size,
            MyAngle => 16,
            IReadOnlyDictionary<string, object?> dictionary => EstimateDictionary(dictionary),
            IEnumerable sequence => 32 + EstimateSequence(sequence),
            _ => 64
        };
    }

    public long EstimateCommand(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return 96
            + EstimateValue(command.GameId)
            + EstimateValue(command.SessionId)
            + EstimateValue(command.MessageId)
            + EstimateValue(command.CommandType)
            + EstimateDictionary(command.Args)
            + (command.Schedule is null ? 0 : 48);
    }

    public long EstimateScheduledCommand(ScheduledGameCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return 64
            + EstimateValue(command.SessionId)
            + EstimateValue(command.MessageId)
            + EstimateCommand(command.Command)
            + EstimateValue(command.EveryTicks)
            + EstimateValue(command.RemainingRepeats);
    }

    public long EstimateSnapshot(GameSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var total = 64L;
        foreach (var pair in snapshot.Objects)
        {
            total += EstimateValue(pair.Key) + 48 + EstimateReadOnlyDictionary(pair.Value);
        }

        return total;
    }

    public long EstimateDiff(GameDiff diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        var total = 64L;
        foreach (var pair in diff.Upsert)
        {
            total += EstimateValue(pair.Key) + 48 + EstimateReadOnlyDictionary(pair.Value);
        }

        foreach (var removed in diff.Removed)
        {
            total += EstimateValue(removed);
        }

        return total;
    }

    private long EstimateDictionary(IReadOnlyDictionary<string, object?> dictionary)
    {
        var total = 48L;
        foreach (var pair in dictionary)
        {
            total += EstimateValue(pair.Key) + EstimateValue(pair.Value);
        }

        return total;
    }

    private long EstimateReadOnlyDictionary(IReadOnlyDictionary<string, object?> dictionary)
    {
        var total = 0L;
        foreach (var pair in dictionary)
        {
            total += EstimateValue(pair.Key) + EstimateValue(pair.Value);
        }

        return total;
    }

    private long EstimateSequence(IEnumerable sequence)
    {
        var total = 0L;
        foreach (var item in sequence)
        {
            total += EstimateValue(item);
        }

        return total;
    }
}
