using System.Collections.Concurrent;
using System.Diagnostics;

namespace SpaceBattle.Server;

/// <summary>
/// Multi-threaded game runtime. Each shard owns a dedicated worker thread,
/// a bounded command queue and its own games; game contexts are created,
/// executed and captured only on their shard thread. Results are published
/// into <see cref="GameResultStore"/> for the polling read path.
/// </summary>
public sealed class ShardedGameRuntime : IGameLifecycle, IDisposable
{
    private readonly SessionService _sessions;
    private readonly GamePlacementService _placement;
    private readonly IGameStateCodec _stateCodec;
    private readonly string _nodeId;
    private readonly ShardMemoryBudget _budget;
    private readonly ShardWorker[] _workers;
    private readonly ShardedMessageQueue _queue;
    private readonly object _gate = new();
    private bool _started;
    private bool _disposed;
    private bool _hardStopped;

    public ShardedGameRuntime(
        SessionService sessions,
        GamePlacementService placement,
        GameCommandExecutor executor,
        ServerOptions options,
        Action<object?> activateScope,
        Func<object?>? getCurrentScope = null,
        ICommandErrorSink? errorSink = null,
        IGameStateCodec? stateCodec = null,
        string nodeId = "local")
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(placement);
        ArgumentNullException.ThrowIfNull(executor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(activateScope);
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        if (options.Shards.ShardCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Shard count must be positive.");
        }

        if (options.Shards.MaxGamesPerShard <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Shard capacity must be positive.");
        }

        if (options.Shards.MaintenanceIntervalSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Maintenance interval must be positive.");
        }

        if (placement.ShardCount != options.Shards.ShardCount)
        {
            throw new ArgumentException("Placement shard count must match runtime shard count.", nameof(placement));
        }

        _sessions = sessions;
        _placement = placement;
        _stateCodec = stateCodec ?? new DefaultGameStateCodec();
        _nodeId = nodeId;
        _budget = new ShardMemoryBudget(
            options.Shards.SoftLimitBytes,
            options.Shards.HardLimitBytes,
            options.Shards.ReserveBytes);
        var effectiveErrorSink = errorSink ?? new BoundedCommandErrorLog();
        _workers = new ShardWorker[options.Shards.ShardCount];
        for (var shardId = 0; shardId < _workers.Length; shardId++)
        {
            _workers[shardId] = new ShardWorker(
                shardId,
                nodeId,
                sessions,
                executor,
                options,
                activateScope,
                getCurrentScope,
                effectiveErrorSink,
                placement,
                _stateCodec,
                _budget);
        }

        _queue = new ShardedMessageQueue(_workers, placement);
    }

    public IMessageProducer CommandQueue => _queue;

    public IReadOnlyList<int> WorkerThreadIds => _workers.Select(worker => worker.ThreadId).ToList();

    public bool IsHardStopped => _hardStopped;

    public ShardLoadSnapshot GetShardLoad(int shardId)
    {
        if (shardId < 0 || shardId >= _workers.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(shardId));
        }

        return _workers[shardId].GetLoadSnapshot();
    }

    public IReadOnlyList<ShardLoadSnapshot> GetShardLoads()
    {
        return _workers.Select(worker => worker.GetLoadSnapshot()).ToList();
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
            foreach (var worker in _workers)
            {
                worker.Start();
            }
        }
    }

    public CreatedGame CreateGame()
    {
        var gameId = Guid.NewGuid().ToString("D");
        var placement = _placement.Assign(gameId);
        return _workers[placement.ShardId].CreateGame(gameId);
    }

    public CreatedGame CreateGame(string gameId, int shardId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        var placement = _placement.AssignAt(gameId, shardId);
        return _workers[placement.ShardId].CreateGame(gameId);
    }

    public JoinedSession JoinGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (!_placement.TryGetShard(gameId, out var shardId))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Game '{gameId}' was not found.");
        }

        return _workers[shardId].JoinGame(gameId);
    }

    public GameStateSnapshot ExportGame(string gameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (!_placement.TryGetShard(gameId, out var shardId) || _sessions.FindGame(gameId) is null)
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Game '{gameId}' was not found.");
        }

        return _workers[shardId].ExportGame(gameId);
    }

    public void ImportGame(GameStateSnapshot state, int shardId)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (shardId < 0 || shardId >= _workers.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(shardId));
        }

        _placement.AssignAt(state.GameId, shardId);
        try
        {
            _workers[shardId].ImportGame(state);
        }
        catch
        {
            _placement.Release(state.GameId);
            throw;
        }
    }

    public void MigrateGame(string gameId, int targetShard)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        if (targetShard < 0 || targetShard >= _workers.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(targetShard));
        }

        if (!_placement.TryGetShard(gameId, out var sourceShard))
        {
            throw new ServerEndpointException(
                ServerEndpointErrorKind.NotFound,
                $"Game '{gameId}' was not found.");
        }

        if (sourceShard == targetShard)
        {
            throw new ArgumentException("Target shard is the current shard.", nameof(targetShard));
        }

        var state = ExportGame(gameId);
        try
        {
            ImportGame(state, targetShard);
        }
        catch
        {
            ImportGame(state, sourceShard);
            throw;
        }
    }

    public DrainResult Stop(TimeSpan softTimeout)
    {
        if (softTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(softTimeout));
        }

        var stopwatch = Stopwatch.StartNew();
        foreach (var worker in _workers)
        {
            worker.RequestStop();
        }

        var allExited = true;
        foreach (var worker in _workers)
        {
            var remaining = softTimeout - stopwatch.Elapsed;
            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            if (!worker.Join(remaining))
            {
                allExited = false;
            }
        }

        if (!allExited)
        {
            _hardStopped = true;
            foreach (var worker in _workers)
            {
                worker.Abort();
            }

            foreach (var worker in _workers)
            {
                worker.Join(TimeSpan.FromSeconds(1));
            }

            return new DrainResult(IsDrained: false, TimedOut: true);
        }

        return new DrainResult(
            IsDrained: _workers.All(worker => worker.ExitedCleanly),
            TimedOut: false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop(TimeSpan.FromSeconds(1));
        foreach (var worker in _workers)
        {
            worker.Dispose();
        }
    }

    private sealed class ShardedMessageQueue(
        ShardWorker[] workers,
        GamePlacementService placement) : IMessageProducer
    {
        public bool IsSoftLimitReached => workers.Any(worker => worker.IsSoftLimitReached);

        public int Count => workers.Sum(worker => worker.Count);

        public bool TryEnqueue(CommandDescriptor command)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!placement.TryGetShard(command.GameId, out var shardId))
            {
                return false;
            }

            return workers[shardId].TryEnqueue(command);
        }
    }

    private sealed class ShardWorker : IDisposable
    {
        private readonly int _shardId;
        private readonly string _nodeId;
        private readonly SessionService _sessions;
        private readonly GamePlacementService _placement;
        private readonly IGameStateCodec _stateCodec;
        private readonly ShardMemoryBudget _budget;
        private readonly BoundedMessageQueue _queue;
        private readonly MessageRouter _router;
        private readonly GameScheduler _scheduler;
        private readonly ConcurrentQueue<Action> _controlRequests = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<GameStateSnapshot>> _exportWaiters = new(StringComparer.Ordinal);
        private readonly AutoResetEvent _wake = new(initialState: false);
        private readonly Dictionary<string, GameContext> _games = new(StringComparer.Ordinal);
        private Thread? _thread;
        private int _threadId;
        private volatile bool _stopRequested;
        private volatile bool _abortRequested;
        private volatile bool _exitedCleanly = true;

        public ShardWorker(
            int shardId,
            string nodeId,
            SessionService sessions,
            GameCommandExecutor executor,
            ServerOptions options,
            Action<object?> activateScope,
            Func<object?>? getCurrentScope,
            ICommandErrorSink errorSink,
            GamePlacementService placement,
            IGameStateCodec stateCodec,
            ShardMemoryBudget budget)
        {
            _shardId = shardId;
            _nodeId = nodeId;
            _sessions = sessions;
            _placement = placement;
            _stateCodec = stateCodec;
            _budget = budget;
            _queue = new BoundedMessageQueue(
                options.ThreadQueue.Capacity,
                options.ThreadQueue.SoftLimit,
                trackInFlight: true,
                estimator: sessions.SizeEstimator);
            _router = new MessageRouter(
                _queue,
                gameId => _games.TryGetValue(gameId, out var game) ? game : null,
                options.Router.MessagesPerPass,
                onDropped: _queue.Release);
            _scheduler = new GameScheduler(
                sessions,
                executor,
                options.Scheduler.CommandsPerGamePerPass,
                activateScope,
                placement: placement,
                errorSink: errorSink,
                onCommandFinished: _queue.Release,
                getCurrentScope: getCurrentScope,
                onMigration: HandleMigration);
        }

        public int ThreadId => Volatile.Read(ref _threadId);

        public int Count => _queue.Count;

        public bool IsSoftLimitReached => _queue.IsSoftLimitReached;

        public bool ExitedCleanly => _exitedCleanly;

        public ShardLoadSnapshot GetLoadSnapshot()
        {
            return Invoke(() =>
            {
                var games = new List<GameMemoryUsage>(_games.Count);
                var usedBytes = 0L;
                var diffHistoryBytes = 0L;
                foreach (var pair in _games)
                {
                    var resultBytes = _sessions.Results.GetEstimatedBytes(pair.Key);
                    diffHistoryBytes += _sessions.Results.GetDiffHistoryBytes(pair.Key);
                    var gameBytes = pair.Value.EstimatedBytes + resultBytes;
                    games.Add(new GameMemoryUsage(pair.Key, gameBytes));
                    usedBytes += gameBytes;
                }

                usedBytes += _queue.EstimatedBytes;
                return new ShardLoadSnapshot(
                    new ShardAddress(_nodeId, _shardId),
                    usedBytes,
                    _games.Count,
                    _queue.Count,
                    diffHistoryBytes,
                    _budget,
                    games);
            });
        }

        public void Start()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"SpaceBattle.Server.Shard-{_shardId}"
            };
            _thread.Start();
        }

        public bool TryEnqueue(CommandDescriptor command)
        {
            if (!_queue.TryEnqueue(command))
            {
                return false;
            }

            _wake.Set();
            return true;
        }

        public CreatedGame CreateGame(string gameId)
        {
            return Invoke(() =>
            {
                var game = _sessions.CreateGameContext(gameId);
                _sessions.AddGame(game);
                _games.Add(gameId, game);
                return new CreatedGame(gameId, 0);
            });
        }

        public JoinedSession JoinGame(string gameId)
        {
            return Invoke(() =>
            {
                if (!_games.TryGetValue(gameId, out var game))
                {
                    throw new ServerEndpointException(
                        ServerEndpointErrorKind.NotFound,
                        $"Game '{gameId}' was not found.");
                }

                var snapshot = _sessions.CaptureGame(game);
                return _sessions.CreateSession(gameId, snapshot);
            });
        }

        public GameStateSnapshot ExportGame(string gameId)
        {
            var completion = new TaskCompletionSource<GameStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _exportWaiters[gameId] = completion;
            var marker = new CommandDescriptor(
                gameId,
                "system",
                Guid.NewGuid().ToString("D"),
                GameScheduler.MigrationCommandType,
                new Dictionary<string, object?>());
            if (!_queue.TryEnqueue(marker))
            {
                _exportWaiters.TryRemove(gameId, out _);
                throw new ServerEndpointException(
                    ServerEndpointErrorKind.Overloaded,
                    "Shard queue is full.");
            }

            _wake.Set();
            return completion.Task.GetAwaiter().GetResult();
        }

        public void ImportGame(GameStateSnapshot state)
        {
            Invoke(() =>
            {
                var game = _sessions.CreateGameContext(state.GameId);
                game.RestoreTick(state.ClockTick);
                foreach (var objectState in state.Objects)
                {
                    var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var property in objectState.Properties)
                    {
                        properties[property.Key] = _stateCodec.Decode(property.Value);
                    }

                    game.RestoreObject(objectState.ObjectId, PropertyBagObject.FromProperties(properties));
                }

                var scheduledCommands = new List<ScheduledGameCommand>(state.ScheduledCommands.Count);
                foreach (var scheduled in state.ScheduledCommands)
                {
                    var args = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var pair in scheduled.Args)
                    {
                        args[pair.Key] = _stateCodec.Decode(pair.Value);
                    }

                    scheduledCommands.Add(new ScheduledGameCommand(
                        scheduled.SessionId,
                        scheduled.MessageId,
                        scheduled.Sequence,
                        scheduled.DueTick,
                        new CommandDescriptor(
                            state.GameId,
                            scheduled.SessionId,
                            scheduled.MessageId,
                            scheduled.CommandType,
                            args),
                        scheduled.EveryTicks,
                        scheduled.RemainingRepeats));
                }

                game.Schedule.Restore(scheduledCommands);
                game.CurrentSnapshot = state.Results.Snapshot;
                game.LastProgressAt = new DateTimeOffset(state.LastProgressUtcTicks, TimeSpan.Zero);
                foreach (var pending in state.PendingCommands)
                {
                    var args = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var pair in pending.Args)
                    {
                        args[pair.Key] = _stateCodec.Decode(pair.Value);
                    }

                    if (!_queue.TryEnqueue(new CommandDescriptor(
                            pending.GameId,
                            pending.SessionId,
                            pending.MessageId,
                            pending.CommandType,
                            args,
                            pending.Schedule)))
                    {
                        throw new ServerEndpointException(
                            ServerEndpointErrorKind.Overloaded,
                            "Shard queue is full.");
                    }
                }

                _games.Add(state.GameId, game);
                _sessions.AddGame(game);
                _sessions.Results.ImportGame(state.GameId, state.Results);
                _sessions.ImportSessions(state.Sessions);
                return true;
            });
        }

        public void RequestStop()
        {
            _stopRequested = true;
            _wake.Set();
        }

        public void Abort()
        {
            _abortRequested = true;
            _stopRequested = true;
            _wake.Set();
        }

        public bool Join(TimeSpan timeout)
        {
            return _thread is null || _thread.Join(timeout);
        }

        public void Dispose()
        {
            _wake.Dispose();
        }

        private T Invoke<T>(Func<T> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _controlRequests.Enqueue(() =>
            {
                try
                {
                    completion.SetResult(operation());
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            });
            _wake.Set();
            return completion.Task.GetAwaiter().GetResult();
        }

        private void Run()
        {
            _threadId = Environment.CurrentManagedThreadId;
            while (true)
            {
                ProcessControlRequests();
                var routed = _router.RoutePending();
                var executed = _scheduler.RunPass(_games.Values.ToList());

                if (_abortRequested)
                {
                    _exitedCleanly = false;
                    break;
                }

                if (_stopRequested && IsDrained())
                {
                    _exitedCleanly = true;
                    break;
                }

                if (routed == 0 && executed == 0)
                {
                    _wake.WaitOne(TimeSpan.FromMilliseconds(20));
                }
            }
        }

        private void ProcessControlRequests()
        {
            while (_controlRequests.TryDequeue(out var request))
            {
                request();
            }
        }

        private bool IsDrained()
        {
            return _queue.ActiveCount == 0 && _games.Values.All(game => game.PendingCount == 0);
        }

        private bool HandleMigration(CommandDescriptor descriptor)
        {
            _exportWaiters.TryRemove(descriptor.GameId, out var completion);
            try
            {
                var game = _games[descriptor.GameId];
                completion!.SetResult(BuildExportState(game));
            }
            catch (Exception ex)
            {
                completion!.SetException(ex);
            }

            return true;
        }

        private GameStateSnapshot BuildExportState(GameContext game)
        {
            var objects = new List<GameObjectState>(game.Items.Count);
            foreach (var pair in game.Items)
            {
                var bag = (PropertyBagObject)pair.Value;
                var properties = new Dictionary<string, GameStateValue>(StringComparer.Ordinal);
                foreach (var property in bag.Properties)
                {
                    properties[property.Key] = _stateCodec.Encode(property.Value);
                }

                objects.Add(new GameObjectState(pair.Key, properties));
            }

            var scheduled = new List<GameScheduledCommandState>(game.Schedule.Count);
            foreach (var entry in game.Schedule.Snapshot())
            {
                var args = new Dictionary<string, GameStateValue>(StringComparer.Ordinal);
                foreach (var pair in entry.Command.Args)
                {
                    args[pair.Key] = _stateCodec.Encode(pair.Value);
                }

                scheduled.Add(new GameScheduledCommandState(
                    game.GameId,
                    entry.SessionId,
                    entry.MessageId,
                    entry.Sequence,
                    entry.DueTick,
                    entry.Command.CommandType,
                    args,
                    entry.EveryTicks,
                    entry.RemainingRepeats));
            }

            var pendingDescriptors = new List<CommandDescriptor>();
            while (game.TryDequeue(out var pendingDescriptor))
            {
                pendingDescriptors.Add(pendingDescriptor!);
            }

            try
            {
                var pending = new List<GameCommandState>(pendingDescriptors.Count);
                foreach (var descriptor in pendingDescriptors)
                {
                    var args = new Dictionary<string, GameStateValue>(StringComparer.Ordinal);
                    foreach (var pair in descriptor.Args)
                    {
                        args[pair.Key] = _stateCodec.Encode(pair.Value);
                    }

                    pending.Add(new GameCommandState(
                        descriptor.GameId,
                        descriptor.SessionId,
                        descriptor.MessageId,
                        descriptor.CommandType,
                        args,
                        descriptor.Schedule));
                }

                var sessions = _sessions.ExportSessions(game.GameId);
                var results = _sessions.Results.ExportGame(game.GameId)
                    ?? new GameResultState(game.CurrentSnapshot, 0, []);
                _sessions.RemoveGame(game.GameId);
                _games.Remove(game.GameId);
                foreach (var _ in pendingDescriptors)
                {
                    _queue.Release();
                }

                return new GameStateSnapshot(
                    game.GameId,
                    _shardId,
                    objects,
                    pending,
                    game.LastProgressAt.UtcDateTime.Ticks,
                    results,
                    sessions,
                    game.Tick,
                    scheduled);
            }
            catch
            {
                foreach (var descriptor in pendingDescriptors.AsEnumerable().Reverse())
                {
                    game.Enqueue(descriptor);
                }

                throw;
            }
        }
    }
}
