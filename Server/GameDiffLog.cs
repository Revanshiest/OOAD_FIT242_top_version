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

    public void Append(GameDiff diff, int retainedVersions)
    {
        ArgumentNullException.ThrowIfNull(diff);
        if (retainedVersions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retainedVersions));
        }

        _diffs.Add(diff);
        while (_diffs.Count > retainedVersions)
        {
            _diffs.RemoveAt(0);
        }

        FloorVersion = _diffs[0].FromVersion;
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

    public void TrimToWatermark(long watermark)
    {
        _diffs.RemoveAll(diff => diff.ToVersion <= watermark);
        FloorVersion = _diffs.Count > 0 ? _diffs[0].FromVersion : watermark;
    }
}
