namespace SpaceBattle.Server;

/// <summary>
/// Bounded per-game journal of snapshot diffs. The floor is the lowest
/// <c>FromVersion</c> still retained; older cursors must resync by snapshot.
/// </summary>
public sealed class GameDiffLog
{
    private readonly List<GameDiff> _diffs = [];

    public long FloorVersion { get; private set; }

    public int Count => _diffs.Count;

    public IReadOnlyList<GameDiff> Append(GameDiff diff, int retainedVersions)
    {
        ArgumentNullException.ThrowIfNull(diff);
        if (retainedVersions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retainedVersions));
        }

        _diffs.Add(diff);
        var removed = new List<GameDiff>();
        while (_diffs.Count > retainedVersions)
        {
            removed.Add(_diffs[0]);
            _diffs.RemoveAt(0);
        }

        FloorVersion = _diffs[0].FromVersion;
        return removed;
    }

    public bool TryGetSince(long after, long currentVersion, out IReadOnlyList<GameDiff>? diffs)
    {
        diffs = null;
        if (after > currentVersion)
        {
            return false;
        }

        if (after == currentVersion)
        {
            diffs = [];
            return true;
        }

        if (after < FloorVersion)
        {
            return false;
        }

        diffs = _diffs.Where(diff => diff.FromVersion >= after).ToList();
        return true;
    }

    public IReadOnlyList<GameDiff> TrimToWatermark(long watermark)
    {
        var removed = _diffs.Where(diff => diff.ToVersion <= watermark).ToList();
        _diffs.RemoveAll(diff => diff.ToVersion <= watermark);
        FloorVersion = _diffs.Count > 0 ? _diffs[0].FromVersion : watermark;
        return removed;
    }

    internal GameDiff RemoveOldest()
    {
        var oldest = _diffs[0];
        _diffs.RemoveAt(0);
        FloorVersion = _diffs[0].FromVersion;
        return oldest;
    }

    internal IReadOnlyList<GameDiff> CopyDiffs()
    {
        return _diffs.ToList();
    }

    internal void Restore(IReadOnlyList<GameDiff> diffs, long floorVersion)
    {
        ArgumentNullException.ThrowIfNull(diffs);
        _diffs.Clear();
        _diffs.AddRange(diffs);
        FloorVersion = _diffs.Count > 0 ? _diffs[0].FromVersion : floorVersion;
    }
}
