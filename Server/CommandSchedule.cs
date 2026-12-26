namespace SpaceBattle.Server;

/// <summary>
/// Scheduling metadata attached to an accepted client intent. A schedule is
/// always evaluated against the game clock and fires on a later tick.
/// </summary>
public sealed record CommandSchedule(
    long DelayTicks = 0,
    long? EveryTicks = null,
    int? RepeatCount = null);
