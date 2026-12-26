namespace SpaceBattle.Server;

/// <summary>
/// Thread-safe collector of game results. Shard workers publish immutable
/// snapshots and diffs here; the HTTP read path serves them without touching
/// the game context owned by a worker thread.
/// </summary>
public sealed class GameResultStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly IGameStateSizeEstimator _estimator;
    private readonly long _maxDiffBytesPerGame;

    public GameResultStore(IGameStateSizeEstimator? estimator = null, long maxDiffBytesPerGame = 0)
    {
        if (maxDiffBytesPerGame < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDiffBytesPerGame));
        }

        _estimator = estimator ?? new DefaultGameStateSizeEstimator();
        _maxDiffBytesPerGame = maxDiffBytesPerGame;
    }

    public void Publish(string gameId, GameSnapshot snapshot, GameDiff? diff, int retainedVersions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (retainedVersions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(retainedVersions));
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(gameId, out var entry))
            {
                entry = new Entry();
                _entries.Add(gameId, entry);
            }

            entry.Latest = snapshot;
            entry.SnapshotBytes = _estimator.EstimateSnapshot(snapshot);
            if (diff is not null)
            {
                var addedBytes = _estimator.EstimateDiff(diff);
                var removedByRetention = entry.Diffs.Append(diff, retainedVersions);
                entry.DiffBytes += addedBytes;
                foreach (var removed in removedByRetention)
                {
                    entry.DiffBytes -= _estimator.EstimateDiff(removed);
                }

                if (_maxDiffBytesPerGame > 0)
                {
                    TrimDiffBytesLocked(entry);
                }
            }
        }
    }

    public long GetEstimatedBytes(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _entries.TryGetValue(gameId, out var entry)
                ? entry.SnapshotBytes + entry.DiffBytes
                : 0;
        }
    }

    public long GetDiffHistoryBytes(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _entries.TryGetValue(gameId, out var entry)
                ? entry.DiffBytes
                : 0;
        }
    }

    public GameSnapshot? GetSnapshot(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _entries.TryGetValue(gameId, out var entry) ? entry.Latest : null;
        }
    }

    public long GetCurrentVersion(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _entries.TryGetValue(gameId, out var entry) && entry.Latest is not null
                ? entry.Latest.Version
                : 0;
        }
    }

    public bool TryGetSince(
        string gameId,
        long after,
        long currentVersion,
        out IReadOnlyList<GameDiff>? diffs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (!_entries.TryGetValue(gameId, out var entry) || entry.Latest is null)
            {
                diffs = null;
                return false;
            }

            return entry.Diffs.TryGetSince(after, currentVersion, out diffs);
        }
    }

    public void TrimToWatermark(string gameId, long watermark)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (_entries.TryGetValue(gameId, out var entry))
            {
                var removed = entry.Diffs.TrimToWatermark(watermark);
                foreach (var diff in removed)
                {
                    entry.DiffBytes -= _estimator.EstimateDiff(diff);
                }
            }
        }
    }

    public bool Remove(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            return _entries.Remove(gameId);
        }
    }

    public GameResultState? ExportGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        lock (_gate)
        {
            if (!_entries.TryGetValue(gameId, out var entry))
            {
                return null;
            }

            _entries.Remove(gameId);
            return new GameResultState(entry.Latest, entry.Diffs.FloorVersion, entry.Diffs.CopyDiffs());
        }
    }

    public void ImportGame(string gameId, GameResultState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            if (_entries.ContainsKey(gameId))
            {
                throw new InvalidOperationException($"Results for game '{gameId}' already exist.");
            }

            var entry = new Entry
            {
                Latest = state.Snapshot,
                SnapshotBytes = state.Snapshot is null ? 0 : _estimator.EstimateSnapshot(state.Snapshot)
            };
            entry.Diffs.Restore(state.Diffs, state.DiffFloorVersion);
            foreach (var diff in state.Diffs)
            {
                entry.DiffBytes += _estimator.EstimateDiff(diff);
            }

            if (_maxDiffBytesPerGame > 0)
            {
                TrimDiffBytesLocked(entry);
            }

            _entries.Add(gameId, entry);
        }
    }

    private void TrimDiffBytesLocked(Entry entry)
    {
        while (entry.DiffBytes > _maxDiffBytesPerGame && entry.Diffs.Count > 1)
        {
            var removed = entry.Diffs.RemoveOldest();
            entry.DiffBytes -= _estimator.EstimateDiff(removed);
        }
    }

    private sealed class Entry
    {
        public GameSnapshot? Latest { get; set; }
        public long SnapshotBytes { get; set; }
        public long DiffBytes { get; set; }
        public GameDiffLog Diffs { get; } = new();
    }
}
