using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameResultStoreTests
{
    private static GameSnapshot Snapshot(long version)
    {
        return new GameSnapshot(
            version,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>());
    }

    private static GameDiff Diff(long from, long to)
    {
        return new GameDiff(from, to, new Dictionary<string, IReadOnlyDictionary<string, object?>>(), []);
    }

    [Fact]
    public void Publish_StoresLatestSnapshotAndBoundedDiffHistory()
    {
        var store = new GameResultStore();
        store.Publish("game-1", Snapshot(1), Diff(0, 1), retainedVersions: 2);
        store.Publish("game-1", Snapshot(2), Diff(1, 2), retainedVersions: 2);
        store.Publish("game-1", Snapshot(3), Diff(2, 3), retainedVersions: 2);

        Assert.Equal(3, store.GetCurrentVersion("game-1"));
        Assert.Equal(3, store.GetSnapshot("game-1")!.Version);
        Assert.True(store.TryGetSince("game-1", 1, 3, out var diffs));
        Assert.NotNull(diffs);
        Assert.Equal(2, diffs!.Count);
        Assert.Equal(1, diffs[0].FromVersion);

        Assert.False(store.TryGetSince("game-1", 0, 3, out var stale));
        Assert.Null(stale);
    }

    [Fact]
    public void Publish_WithoutDiffKeepsHistoryAndAllowsSameVersionPoll()
    {
        var store = new GameResultStore();
        store.Publish("game-1", Snapshot(1), null, retainedVersions: 5);

        Assert.Equal(1, store.GetCurrentVersion("game-1"));
        Assert.True(store.TryGetSince("game-1", 1, 1, out var diffs));
        Assert.Empty(diffs!);
        Assert.False(store.TryGetSince("game-1", 2, 1, out _));
    }

    [Fact]
    public void TrimToWatermark_RemovesAcknowledgedDiffsAndRaisesFloor()
    {
        var store = new GameResultStore();
        store.Publish("game-1", Snapshot(1), Diff(0, 1), retainedVersions: 5);
        store.Publish("game-1", Snapshot(2), Diff(1, 2), retainedVersions: 5);
        store.Publish("game-1", Snapshot(3), Diff(2, 3), retainedVersions: 5);

        store.TrimToWatermark("game-1", 2);

        Assert.False(store.TryGetSince("game-1", 1, 3, out _));
        Assert.True(store.TryGetSince("game-1", 2, 3, out var diffs));
        Assert.Single(diffs!);
        Assert.Equal(2, diffs![0].FromVersion);

        store.TrimToWatermark("game-1", 3);
        Assert.True(store.TryGetSince("game-1", 3, 3, out var empty));
        Assert.Empty(empty!);
    }

    [Fact]
    public void UnknownAndRemovedGamesAreNotServed()
    {
        var store = new GameResultStore();
        Assert.Null(store.GetSnapshot("missing"));
        Assert.Equal(0, store.GetCurrentVersion("missing"));
        Assert.False(store.TryGetSince("missing", 0, 0, out _));
        store.TrimToWatermark("missing", 1);
        Assert.False(store.Remove("missing"));

        store.Publish("game-1", Snapshot(1), Diff(0, 1), retainedVersions: 5);
        Assert.True(store.Remove("game-1"));
        Assert.Null(store.GetSnapshot("game-1"));
        Assert.Equal(0, store.GetCurrentVersion("game-1"));
    }

    [Fact]
    public void ExportAndImportGame_PreservesLatestSnapshotAndHistory()
    {
        var store = new GameResultStore();
        store.Publish("game-1", Snapshot(1), Diff(0, 1), retainedVersions: 5);
        store.Publish("game-1", Snapshot(2), Diff(1, 2), retainedVersions: 5);
        store.TrimToWatermark("game-1", 1);

        var state = store.ExportGame("game-1");

        Assert.NotNull(state);
        Assert.Equal(2, state!.Snapshot!.Version);
        Assert.Equal(1, state.DiffFloorVersion);
        Assert.Single(state.Diffs);
        Assert.Null(store.GetSnapshot("game-1"));
        Assert.Null(store.ExportGame("game-1"));

        store.ImportGame("game-1", state);
        Assert.Equal(2, store.GetCurrentVersion("game-1"));
        Assert.True(store.TryGetSince("game-1", 1, 2, out var diffs));
        Assert.Single(diffs!);
        Assert.False(store.TryGetSince("game-1", 0, 2, out _));
        Assert.Throws<InvalidOperationException>(() => store.ImportGame("game-1", state));

        var empty = store.ExportGame("game-1");
        Assert.NotNull(empty);
        store.ImportGame("game-1", new GameResultState(null, 7, []));
        Assert.Equal(0, store.GetCurrentVersion("game-1"));
        Assert.False(store.TryGetSince("game-1", 0, 0, out _));
        Assert.Throws<ArgumentException>(() => store.ExportGame(" "));
        Assert.Throws<ArgumentException>(() => store.ImportGame(" ", state));
        Assert.Throws<ArgumentNullException>(() => store.ImportGame("game-1", null!));
    }

    [Fact]
    public void Store_RejectsInvalidArguments()
    {
        var store = new GameResultStore();
        Assert.Throws<ArgumentException>(() => store.Publish(" ", Snapshot(1), null, 1));
        Assert.Throws<ArgumentNullException>(() => store.Publish("game-1", null!, null, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Publish("game-1", Snapshot(1), null, 0));
        Assert.Throws<ArgumentException>(() => store.GetSnapshot(" "));
        Assert.Throws<ArgumentException>(() => store.GetCurrentVersion(" "));
        Assert.Throws<ArgumentException>(() => store.TryGetSince(" ", 0, 0, out _));
        Assert.Throws<ArgumentException>(() => store.TrimToWatermark(" ", 1));
        Assert.Throws<ArgumentException>(() => store.Remove(" "));
    }
}
