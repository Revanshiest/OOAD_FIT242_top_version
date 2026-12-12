using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameDiffLogTests
{
    private static GameDiff Diff(long from, long to)
    {
        return new GameDiff(
            from,
            to,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            []);
    }

    [Fact]
    public void Append_TrimsToRetentionAndAdvancesFloor()
    {
        var log = new GameDiffLog();
        log.Append(Diff(0, 1), retainedVersions: 2);
        log.Append(Diff(1, 2), retainedVersions: 2);
        log.Append(Diff(2, 3), retainedVersions: 2);

        Assert.Equal(2, log.Count);
        Assert.Equal(1, log.FloorVersion);
        Assert.False(log.TryGetSince(0, 3, out _));
        Assert.True(log.TryGetSince(1, 3, out var diffs));
        Assert.Equal(2, diffs!.Count);
    }

    [Fact]
    public void TryGetSince_HandlesCurrentAndAheadCursors()
    {
        var log = new GameDiffLog();
        log.Append(Diff(0, 1), retainedVersions: 10);

        Assert.True(log.TryGetSince(1, 1, out var empty));
        Assert.Empty(empty!);
        Assert.False(log.TryGetSince(2, 1, out _));
    }

    [Fact]
    public void TrimToWatermark_RemovesConfirmedDiffs()
    {
        var log = new GameDiffLog();
        log.Append(Diff(0, 1), retainedVersions: 10);
        log.Append(Diff(1, 2), retainedVersions: 10);

        log.TrimToWatermark(1);

        Assert.Equal(1, log.Count);
        Assert.Equal(1, log.FloorVersion);
        Assert.False(log.TryGetSince(0, 2, out _));
        Assert.True(log.TryGetSince(1, 2, out var diffs));
        Assert.Single(diffs!);
    }

    [Fact]
    public void GuardClauses_ThrowForInvalidArguments()
    {
        var log = new GameDiffLog();
        Assert.Throws<ArgumentNullException>(() => log.Append(null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => log.Append(Diff(0, 1), 0));
    }
}
