namespace SpaceBattle.Server;

public sealed record SnapshotAngle(int Numerator, int Denominator);

/// <summary>Immutable visible state of one game at a specific version.</summary>
public sealed record GameSnapshot(
    long Version,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Objects);

/// <summary>Visible changes between two consecutive snapshot versions.</summary>
public sealed record GameDiff(
    long FromVersion,
    long ToVersion,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Upsert,
    IReadOnlyList<string> Removed);
