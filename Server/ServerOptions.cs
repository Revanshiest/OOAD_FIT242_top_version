namespace SpaceBattle.Server;

public sealed record SchedulerOptions(int CommandsPerGamePerPass = 1);

public sealed record RouterOptions(int MessagesPerPass = 64);

public sealed record ThreadQueueOptions(int Capacity = 1000, int SoftLimit = 750);

public sealed record DiffLogOptions(int RetainedVersions = 1000, long MaxBytesPerGame = 1024 * 1024);

public sealed record SessionOptions(int IdleTimeoutSeconds = 30);

public sealed record LimitsOptions(int MaxMessageBytes = 65536);

public sealed record RoomOptions(int IdleTimeoutSeconds = 1800);

public sealed record ShardOptions(
    int ShardCount = 2,
    int MaxGamesPerShard = 1000,
    int MaintenanceIntervalSeconds = 10,
    long SoftLimitBytes = 20 * 1024 * 1024,
    long HardLimitBytes = 25 * 1024 * 1024,
    long ReserveBytes = 5 * 1024 * 1024);

/// <summary>Startup configuration seam; a host will bind this from its config file.</summary>
public sealed class ServerOptions
{
    public static ServerOptions Default { get; } = new();

    public SchedulerOptions Scheduler { get; init; } = new();

    public RouterOptions Router { get; init; } = new();

    public ThreadQueueOptions ThreadQueue { get; init; } = new();

    public DiffLogOptions DiffLog { get; init; } = new();

    public SessionOptions Sessions { get; init; } = new();

    public LimitsOptions Limits { get; init; } = new();

    public RoomOptions Rooms { get; init; } = new();

    public ShardOptions Shards { get; init; } = new();
}
