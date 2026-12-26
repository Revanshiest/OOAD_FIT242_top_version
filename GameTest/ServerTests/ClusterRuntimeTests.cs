using System.Collections.Concurrent;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class ClusterRuntimeTests
{
    private sealed class RecordingMoveCommand(IUObject target, ConcurrentBag<int> threadIds) : ICommand
    {
        public void Execute()
        {
            threadIds.Add(Environment.CurrentManagedThreadId);
            var pos = (Vector)target.getProperty("Pos");
            target.setProperty("Pos", pos + new Vector(1, 0));
        }
    }

    private sealed class BlockingExportTransport(IClusterNodeTransport inner) : IClusterNodeTransport
    {
        public ManualResetEventSlim ExportStarted { get; } = new(false);
        public ManualResetEventSlim ReleaseExport { get; } = new(false);

        public CreatedGame CreateGame(ShardAddress target, string gameId) => inner.CreateGame(target, gameId);

        public JoinedSession JoinGame(ShardAddress target, string gameId) => inner.JoinGame(target, gameId);

        public PostMessageResult PostMessage(ShardAddress target, string sessionId, string accessToken, MessageEnvelope envelope) =>
            inner.PostMessage(target, sessionId, accessToken, envelope);

        public StatePollResult GetState(ShardAddress target, string gameId, string sessionId, string accessToken, long after) =>
            inner.GetState(target, gameId, sessionId, accessToken, after);

        public GameSnapshot GetSnapshot(ShardAddress target, string gameId, string sessionId, string accessToken) =>
            inner.GetSnapshot(target, gameId, sessionId, accessToken);

        public GameStateSnapshot ExportGame(ShardAddress source, string gameId)
        {
            ExportStarted.Set();
            ReleaseExport.Wait(TimeSpan.FromSeconds(5));
            return inner.ExportGame(source, gameId);
        }

        public void ImportGame(ShardAddress target, GameStateSnapshot state) => inner.ImportGame(target, state);

        public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId) => inner.GetShardLoads(nodeId);
    }

    private sealed class FailingCreateTransport(IClusterNodeTransport inner) : IClusterNodeTransport
    {
        public CreatedGame CreateGame(ShardAddress target, string gameId) =>
            throw new InvalidOperationException("Create failed.");

        public JoinedSession JoinGame(ShardAddress target, string gameId) => inner.JoinGame(target, gameId);

        public PostMessageResult PostMessage(ShardAddress target, string sessionId, string accessToken, MessageEnvelope envelope) =>
            inner.PostMessage(target, sessionId, accessToken, envelope);

        public StatePollResult GetState(ShardAddress target, string gameId, string sessionId, string accessToken, long after) =>
            inner.GetState(target, gameId, sessionId, accessToken, after);

        public GameSnapshot GetSnapshot(ShardAddress target, string gameId, string sessionId, string accessToken) =>
            inner.GetSnapshot(target, gameId, sessionId, accessToken);

        public GameStateSnapshot ExportGame(ShardAddress source, string gameId) => inner.ExportGame(source, gameId);

        public void ImportGame(ShardAddress target, GameStateSnapshot state) => inner.ImportGame(target, state);

        public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId) => inner.GetShardLoads(nodeId);
    }

    private sealed class FailingExportTransport(IClusterNodeTransport inner) : IClusterNodeTransport
    {
        public CreatedGame CreateGame(ShardAddress target, string gameId) => inner.CreateGame(target, gameId);

        public JoinedSession JoinGame(ShardAddress target, string gameId) => inner.JoinGame(target, gameId);

        public PostMessageResult PostMessage(ShardAddress target, string sessionId, string accessToken, MessageEnvelope envelope) =>
            inner.PostMessage(target, sessionId, accessToken, envelope);

        public StatePollResult GetState(ShardAddress target, string gameId, string sessionId, string accessToken, long after) =>
            inner.GetState(target, gameId, sessionId, accessToken, after);

        public GameSnapshot GetSnapshot(ShardAddress target, string gameId, string sessionId, string accessToken) =>
            inner.GetSnapshot(target, gameId, sessionId, accessToken);

        public GameStateSnapshot ExportGame(ShardAddress source, string gameId) =>
            throw new InvalidOperationException("Export failed.");

        public void ImportGame(ShardAddress target, GameStateSnapshot state) => inner.ImportGame(target, state);

        public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId) => inner.GetShardLoads(nodeId);
    }

    private sealed class FailingImportTransport(IClusterNodeTransport inner, string failingNodeId) : IClusterNodeTransport
    {
        public CreatedGame CreateGame(ShardAddress target, string gameId) => inner.CreateGame(target, gameId);

        public JoinedSession JoinGame(ShardAddress target, string gameId) => inner.JoinGame(target, gameId);

        public PostMessageResult PostMessage(ShardAddress target, string sessionId, string accessToken, MessageEnvelope envelope) =>
            inner.PostMessage(target, sessionId, accessToken, envelope);

        public StatePollResult GetState(ShardAddress target, string gameId, string sessionId, string accessToken, long after) =>
            inner.GetState(target, gameId, sessionId, accessToken, after);

        public GameSnapshot GetSnapshot(ShardAddress target, string gameId, string sessionId, string accessToken) =>
            inner.GetSnapshot(target, gameId, sessionId, accessToken);

        public GameStateSnapshot ExportGame(ShardAddress source, string gameId) => inner.ExportGame(source, gameId);

        public void ImportGame(ShardAddress target, GameStateSnapshot state)
        {
            if (target.NodeId == failingNodeId)
            {
                throw new InvalidOperationException("Import failed.");
            }

            inner.ImportGame(target, state);
        }

        public IReadOnlyList<ShardLoadSnapshot> GetShardLoads(string nodeId) => inner.GetShardLoads(nodeId);
    }

    private sealed record Bundle(
        GameNode NodeA,
        GameNode NodeB,
        ClusterPlacementService Placement,
        InMemoryClusterTransport Transport,
        ClusterRuntime Cluster,
        ServerHttpAdapter Adapter,
        ConcurrentBag<int> ExecutedThreadIds) : IDisposable
    {
        public void Dispose()
        {
            NodeA.Stop(TimeSpan.FromSeconds(1));
            NodeB.Stop(TimeSpan.FromSeconds(1));
            NodeA.Dispose();
            NodeB.Dispose();
        }
    }

    private static Bundle CreateBundle(
        bool registerNodeB = true,
        bool wrapFailingImport = false,
        Func<IClusterNodeTransport, IClusterNodeTransport>? wrapTransport = null,
        TimeSpan? migrationWaitTimeout = null)
    {
        var options = new ServerOptions
        {
            Shards = new ShardOptions(ShardCount: 1, MaxGamesPerShard: 10, MaintenanceIntervalSeconds: 60),
            Scheduler = new SchedulerOptions(CommandsPerGamePerPass: 1),
            Router = new RouterOptions(MessagesPerPass: 64),
            ThreadQueue = new ThreadQueueOptions(Capacity: 100, SoftLimit: 90),
            DiffLog = new DiffLogOptions(RetainedVersions: 100),
            Sessions = new SessionOptions(IdleTimeoutSeconds: 60),
            Limits = new LimitsOptions(MaxMessageBytes: 65536)
        };
        var builder = new GameSnapshotBuilder(
            new HashSet<string> { "Pos", "Angle" },
            new DefaultSnapshotValueConverter());
        var schemas = CommandSchemaRegistry.Build(
            typeof(MoveCommand).Assembly,
            new MetadataScanner(),
            new NamingConventions());
        var threads = new ConcurrentBag<int>();
        var executor = new GameCommandExecutor(
            schemas,
            (_, args) => new RecordingMoveCommand((IUObject)args[0]!, threads));
        var services = new ClusterNodeServices(
            SnapshotBuilder: builder,
            Schemas: schemas,
            PayloadConverter: new CommandPayloadConverter(),
            Executor: executor,
            Clock: () => DateTimeOffset.UtcNow,
            ActivateScope: _ => { },
            ScopeFactory: () => "scope");
        var nodeA = new GameNode("node-a", options, services);
        var nodeB = new GameNode("node-b", options, services);
        nodeA.Start();
        nodeB.Start();

        var nodes = new List<ClusterNodeRegistration>
        {
            new("node-a", ShardCount: 1, MaxGamesPerShard: 10)
        };
        if (registerNodeB)
        {
            nodes.Add(new ClusterNodeRegistration("node-b", ShardCount: 1, MaxGamesPerShard: 10));
        }

        var placement = new ClusterPlacementService(nodes);
        var inMemory = new InMemoryClusterTransport(nodeA, nodeB);
        IClusterNodeTransport transport = wrapFailingImport
            ? new FailingImportTransport(inMemory, "node-b")
            : inMemory;
        if (wrapTransport is not null)
        {
            transport = wrapTransport(transport);
        }

        var cluster = new ClusterRuntime(placement, transport, migrationWaitTimeout);
        var adapter = new ServerHttpAdapter(cluster);
        return new Bundle(nodeA, nodeB, placement, inMemory, cluster, adapter, threads);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met in time.");
            }

            Thread.Sleep(10);
        }
    }

    private static HttpRequestData Request(
        string method,
        string path,
        string body = "",
        string? sessionId = null,
        string? token = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (sessionId is not null)
        {
            headers["X-Session-Id"] = sessionId;
        }

        if (token is not null)
        {
            headers["Authorization"] = "Bearer " + token;
        }

        return new HttpRequestData(method, path, headers, body);
    }

    private static string Extract(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(property).GetString()!;
    }

    private static long ExtractVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("currentVersion").GetInt64();
    }

    private static string MessageBody(string gameId, string shipId, string messageId)
    {
        return $$"""{ "messageId": "{{messageId}}", "gameId": "{{gameId}}", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "{{shipId}}" } }""";
    }

    private static GameNode OwnerNode(Bundle bundle, string gameId)
    {
        var owner = bundle.Placement.GetPlacement(gameId).Owner;
        return owner.NodeId == "node-a" ? bundle.NodeA : bundle.NodeB;
    }

    [Fact]
    public void Gateway_CreatesJoinsPostsAndPollsOnOwnerNodes()
    {
        using var bundle = CreateBundle();
        var createdA = bundle.Adapter.Handle(Request("POST", "/games"));
        var createdB = bundle.Adapter.Handle(Request("POST", "/games"));
        Assert.Equal(201, createdA.StatusCode);
        Assert.Equal(201, createdB.StatusCode);
        var gameA = Extract(createdA.Body, "gameId");
        var gameB = Extract(createdB.Body, "gameId");
        Assert.Equal("node-a", bundle.Placement.GetPlacement(gameA).Owner.NodeId);
        Assert.Equal("node-b", bundle.Placement.GetPlacement(gameB).Owner.NodeId);

        foreach (var gameId in new[] { gameA, gameB })
        {
            var node = OwnerNode(bundle, gameId);
            var game = node.Sessions.FindGame(gameId)!;
            var ship = new PropertyBagObject();
            ship.setProperty("Pos", new Vector(0, 0));
            var shipId = game.AddObject(ship);
            var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
            Assert.Equal(200, joined.StatusCode);
            var sessionId = Extract(joined.Body, "sessionId");
            var token = Extract(joined.Body, "accessToken");

            var posted = bundle.Adapter.Handle(Request(
                "POST",
                "/messages",
                MessageBody(gameId, shipId, "m1"),
                sessionId,
                token));
            Assert.Equal(202, posted.StatusCode);
            WaitUntil(() => node.Sessions.Results.GetCurrentVersion(gameId) == 2);
            Assert.Contains(node.Runtime.WorkerThreadIds[0], bundle.ExecutedThreadIds);

            var state = bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token));
            Assert.Equal(200, state.StatusCode);
            Assert.Equal(2, ExtractVersion(state.Body));
        }
    }

    [Fact]
    public void MigrateGame_AcrossNodesPreservesSessionsResultsAndContinuesOnTarget()
    {
        using var bundle = CreateBundle();
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var game = bundle.NodeA.Sessions.FindGame(gameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        ship.setProperty("Angle", new MyAngle(1, 2));
        var shipId = game.AddObject(ship);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");
        bundle.Adapter.Handle(Request("POST", "/messages", MessageBody(gameId, shipId, "m1"), sessionId, token));
        WaitUntil(() => bundle.NodeA.Sessions.Results.GetCurrentVersion(gameId) == 2);
        var sourceThread = bundle.ExecutedThreadIds.Single();

        var placement = bundle.Cluster.MigrateGame(gameId, new ShardAddress("node-b", 0));

        Assert.Equal(ClusterGameStatus.Active, placement.Status);
        Assert.Equal(new ShardAddress("node-b", 0), placement.Owner);
        Assert.Null(bundle.NodeA.Sessions.FindGame(gameId));
        Assert.Null(bundle.NodeA.Sessions.Results.GetSnapshot(gameId));
        Assert.False(bundle.NodeA.Placement.TryGetShard(gameId, out _));
        var movedGame = bundle.NodeB.Sessions.FindGame(gameId);
        Assert.NotNull(movedGame);
        Assert.Equal(2, bundle.NodeB.Sessions.Results.GetCurrentVersion(gameId));
        Assert.Equal(new MyAngle(1, 2), ((PropertyBagObject)movedGame!.Items[shipId]).getProperty("Angle"));
        Assert.True(bundle.NodeB.Placement.TryGetShard(gameId, out var localShard));
        Assert.Equal(0, localShard);

        var state = bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token));
        Assert.Equal(200, state.StatusCode);
        Assert.Equal(2, ExtractVersion(state.Body));

        var posted = bundle.Adapter.Handle(Request("POST", "/messages", MessageBody(gameId, shipId, "m2"), sessionId, token));
        Assert.Equal(202, posted.StatusCode);
        WaitUntil(() => bundle.NodeB.Sessions.Results.GetCurrentVersion(gameId) == 3);
        var targetThread = bundle.ExecutedThreadIds.Single(threadId => threadId != sourceThread);
        Assert.Equal(bundle.NodeB.Runtime.WorkerThreadIds[0], targetThread);
        var targetGame = bundle.NodeB.Sessions.FindGame(gameId)!;
        Assert.Equal(new Vector(2, 0), ((PropertyBagObject)targetGame.Items[shipId]).getProperty("Pos"));
    }

    [Fact]
    public void Gateway_BuffersOperationsDuringMigrationAndDeliversThemAfterComplete()
    {
        BlockingExportTransport? blocking = null;
        using var bundle = CreateBundle(wrapTransport: inner =>
        {
            blocking = new BlockingExportTransport(inner);
            return blocking;
        });
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var game = bundle.NodeA.Sessions.FindGame(gameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        var migration = Task.Run(() =>
            bundle.Cluster.MigrateGame(gameId, new ShardAddress("node-b", 0)));
        Assert.True(blocking!.ExportStarted.Wait(TimeSpan.FromSeconds(5)));

        var postTask = Task.Run(() => bundle.Adapter.Handle(Request(
            "POST",
            "/messages",
            MessageBody(gameId, shipId, "m1"),
            sessionId,
            token)));
        var stateTask = Task.Run(() => bundle.Adapter.Handle(Request(
            "GET",
            $"/games/{gameId}/state?after=1",
            "",
            sessionId,
            token)));
        var joinTask = Task.Run(() => bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join")));

        Assert.False(postTask.Wait(100));
        Assert.False(stateTask.Wait(100));
        Assert.False(joinTask.Wait(100));

        blocking.ReleaseExport.Set();
        Assert.True(migration.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(new ShardAddress("node-b", 0), migration.Result.Owner);

        Assert.Equal(202, postTask.Result.StatusCode);
        Assert.Contains(stateTask.Result.StatusCode, new[] { 200, 304 });
        Assert.Equal(200, joinTask.Result.StatusCode);
        WaitUntil(() => bundle.NodeB.Sessions.Results.GetCurrentVersion(gameId) == 2);
        Assert.Equal(bundle.NodeB.Runtime.WorkerThreadIds[0], bundle.ExecutedThreadIds.Single());
    }

    [Fact]
    public void Gateway_TimesOutMigratingOperationsReturns503AndResumesAfterCancel()
    {
        using var bundle = CreateBundle(migrationWaitTimeout: TimeSpan.FromMilliseconds(80));
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var game = bundle.NodeA.Sessions.FindGame(gameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        bundle.Placement.BeginMigration(gameId, new ShardAddress("node-b", 0));

        Assert.Equal(503, bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join")).StatusCode);
        Assert.Equal(503, bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token)).StatusCode);
        Assert.Equal(503, bundle.Adapter.Handle(Request("POST", "/messages", MessageBody(gameId, shipId, "m1"), sessionId, token)).StatusCode);

        bundle.Placement.CancelMigration(gameId);
        Assert.Equal(202, bundle.Adapter.Handle(Request("POST", "/messages", MessageBody(gameId, shipId, "m1"), sessionId, token)).StatusCode);
        WaitUntil(() => bundle.NodeA.Sessions.Results.GetCurrentVersion(gameId) == 2);
    }

    [Fact]
    public void RebalanceAndDrainNode_MoveGamesAndKeepThemPlayable()
    {
        using var bundle = CreateBundle(registerNodeB: false);
        var gameIds = new List<string>();
        var sessions = new List<(string GameId, string SessionId, string Token)>();
        for (var index = 0; index < 3; index++)
        {
            var created = bundle.Adapter.Handle(Request("POST", "/games"));
            var gameId = Extract(created.Body, "gameId");
            gameIds.Add(gameId);
            var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
            sessions.Add((gameId, Extract(joined.Body, "sessionId"), Extract(joined.Body, "accessToken")));
            Assert.Equal("node-a", bundle.Placement.GetPlacement(gameId).Owner.NodeId);
        }

        bundle.Placement.RegisterNode(new ClusterNodeRegistration("node-b", ShardCount: 1, MaxGamesPerShard: 10));

        var rebalanced = bundle.Cluster.Rebalance();
        Assert.NotEmpty(rebalanced);
        Assert.All(rebalanced, item => Assert.Equal(ClusterGameStatus.Active, item.Status));
        Assert.Contains(rebalanced, item => item.Owner.NodeId == "node-b");
        Assert.Empty(bundle.Cluster.Rebalance());
        var remainingOnNodeA = bundle.Placement.GetGamesOnNode("node-a").Count;

        var drained = bundle.Cluster.DrainNode("node-a");
        Assert.Equal(remainingOnNodeA, drained.Count);
        Assert.All(drained, item => Assert.Equal("node-b", item.Owner.NodeId));
        Assert.DoesNotContain("node-a", bundle.Placement.NodeIds);
        Assert.Empty(bundle.NodeA.Sessions.GetGames());
        Assert.Equal(gameIds.Count, bundle.NodeB.Sessions.GetGames().Count);
        foreach (var (gameId, sessionId, token) in sessions)
        {
            var state = bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token));
            Assert.Equal(304, state.StatusCode);
        }

        Assert.Throws<ArgumentException>(() => bundle.Cluster.DrainNode("missing"));
    }

    [Fact]
    public void MigrateGame_RollsBackPlacementAndSourceStateWhenImportFails()
    {
        using var bundle = CreateBundle(wrapFailingImport: true);
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var (shipId, _) = AddShip(bundle.NodeA.Sessions.FindGame(gameId)!);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        Assert.Throws<InvalidOperationException>(() =>
            bundle.Cluster.MigrateGame(gameId, new ShardAddress("node-b", 0)));

        var placement = bundle.Placement.GetPlacement(gameId);
        Assert.Equal(ClusterGameStatus.Active, placement.Status);
        Assert.Equal("node-a", placement.Owner.NodeId);
        Assert.Null(placement.Target);
        Assert.NotNull(bundle.NodeA.Sessions.FindGame(gameId));
        Assert.Null(bundle.NodeB.Sessions.FindGame(gameId));
        Assert.Equal(1, bundle.NodeA.Sessions.Results.GetCurrentVersion(gameId));
        var state = bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token));
        Assert.Equal(304, state.StatusCode);
        Assert.Equal(202, bundle.Adapter.Handle(Request("POST", "/messages", MessageBody(gameId, shipId, "m1"), sessionId, token)).StatusCode);
    }

    [Fact]
    public void Gateway_ValidatesArgumentsAcceptingStateSnapshotAndUnknownGames()
    {
        using var bundle = CreateBundle();
        Assert.Throws<ArgumentNullException>(() => new ClusterRuntime(null!, bundle.Transport));
        Assert.Throws<ArgumentNullException>(() => new ClusterRuntime(bundle.Placement, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ClusterRuntime(bundle.Placement, bundle.Transport, TimeSpan.Zero));
        Assert.Throws<ArgumentNullException>(() =>
            bundle.Cluster.PostMessage("s", "t", null!));

        Assert.True(bundle.Cluster.IsAccepting);
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var game = bundle.NodeA.Sessions.FindGame(gameId)!;
        var ship = new PropertyBagObject();
        ship.setProperty("Pos", new Vector(0, 0));
        var shipId = game.AddObject(ship);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        var snapshot = bundle.Cluster.GetSnapshot(gameId, sessionId, token);
        Assert.Equal(1, snapshot.Version);
        var blankGame = """
            { "messageId": "m0", "gameId": " ", "commandType": "SpaceBattle_Lib_MoveCommand", "args": { "targetId": "ship-1" } }
            """;
        Assert.Equal(400, bundle.Adapter.Handle(Request(
            "POST",
            "/messages",
            blankGame,
            sessionId,
            token)).StatusCode);
        var blankEnvelope = new MessageEnvelope(
            "m0",
            " ",
            "SpaceBattle_Lib_MoveCommand",
            JsonDocument.Parse("""{ "targetId": "ship-1" }""").RootElement.Clone());
        Assert.Equal(ServerEndpointErrorKind.BadRequest,
            Assert.Throws<ServerEndpointException>(() =>
                bundle.Cluster.PostMessage(sessionId, token, blankEnvelope)).Kind);
        Assert.Equal(404, bundle.Adapter.Handle(Request("GET", "/games/missing/state?after=0", "", sessionId, token)).StatusCode);
        Assert.Equal(404, bundle.Adapter.Handle(Request("POST", "/games/missing/join")).StatusCode);

        bundle.Cluster.StopAccepting();
        Assert.False(bundle.Cluster.IsAccepting);
        Assert.Equal(503, bundle.Adapter.Handle(Request(
            "POST",
            "/messages",
            MessageBody(gameId, shipId, "m1"),
            sessionId,
            token)).StatusCode);
        bundle.Cluster.ResumeAccepting();
        Assert.True(bundle.Cluster.IsAccepting);
        Assert.Equal(202, bundle.Adapter.Handle(Request(
            "POST",
            "/messages",
            MessageBody(gameId, shipId, "m1"),
            sessionId,
            token)).StatusCode);
        WaitUntil(() => bundle.NodeA.Sessions.Results.GetCurrentVersion(gameId) == 2);
    }

    [Fact]
    public void Gateway_CreateGameFailureReleasesPlacement()
    {
        using var bundle = CreateBundle(wrapTransport: inner => new FailingCreateTransport(inner));

        Assert.Throws<InvalidOperationException>(() => bundle.Adapter.Handle(Request("POST", "/games")));

        Assert.Equal(0, bundle.Placement.GetShardGameCount(new ShardAddress("node-a", 0)));
        Assert.Equal(0, bundle.Placement.GetShardGameCount(new ShardAddress("node-b", 0)));
    }

    [Fact]
    public void MigrateGame_ExportFailureCancelsPlacementAndKeepsSource()
    {
        using var bundle = CreateBundle(wrapTransport: inner => new FailingExportTransport(inner));
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var (_, _) = AddShip(bundle.NodeA.Sessions.FindGame(gameId)!);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        Assert.Throws<InvalidOperationException>(() =>
            bundle.Cluster.MigrateGame(gameId, new ShardAddress("node-b", 0)));

        var placement = bundle.Placement.GetPlacement(gameId);
        Assert.Equal(ClusterGameStatus.Active, placement.Status);
        Assert.Equal("node-a", placement.Owner.NodeId);
        Assert.Null(placement.Target);
        Assert.NotNull(bundle.NodeA.Sessions.FindGame(gameId));
        Assert.Equal(304, bundle.Adapter.Handle(Request("GET", $"/games/{gameId}/state?after=1", "", sessionId, token)).StatusCode);
    }

    [Fact]
    public void Transport_ValidatesNodesAndUnknownTargets()
    {
        using var bundle = CreateBundle();
        Assert.Throws<ArgumentNullException>(() => new InMemoryClusterTransport((GameNode[])null!));
        Assert.Throws<ArgumentNullException>(() => new InMemoryClusterTransport(new GameNode[] { null! }));
        Assert.Throws<ArgumentException>(() => new InMemoryClusterTransport(bundle.NodeA, bundle.NodeA));
        var transport = new InMemoryClusterTransport(bundle.NodeA);
        Assert.Throws<InvalidOperationException>(() =>
            transport.GetSnapshot(new ShardAddress("missing", 0), "g", "s", "t"));
        Assert.Throws<InvalidOperationException>(() => transport.GetShardLoads("missing"));
    }

    [Fact]
    public void GetShardLoads_AggregatesNodesAndAutoBalancerUsesClusterMigration()
    {
        using var bundle = CreateBundle();
        var created = bundle.Adapter.Handle(Request("POST", "/games"));
        var gameId = Extract(created.Body, "gameId");
        var game = bundle.NodeA.Sessions.FindGame(gameId)!;
        var (shipId, _) = AddShip(game);
        var joined = bundle.Adapter.Handle(Request("POST", $"/games/{gameId}/join"));
        var sessionId = Extract(joined.Body, "sessionId");
        var token = Extract(joined.Body, "accessToken");

        var loads = bundle.Cluster.GetShardLoads();
        Assert.Equal(2, loads.Count);
        var source = Assert.Single(loads, load => load.Address == new ShardAddress("node-a", 0));
        var target = Assert.Single(loads, load => load.Address == new ShardAddress("node-b", 0));
        var gameLoad = Assert.Single(source.Games);
        Assert.Equal(gameId, gameLoad.GameId);
        Assert.True(source.UsedBytes > 0);
        Assert.Equal(0, target.UsedBytes);

        var actions = new[]
        {
            new MemoryRebalanceAction(gameId, source.Address, target.Address, gameLoad.EstimatedBytes)
        };
        var balancer = new ShardAutoBalancer(
            () => bundle.Cluster.GetShardLoads(),
            new FixedPolicy(actions),
            (id, destination) => bundle.Cluster.MigrateGame(id, destination));
        var planned = balancer.RunOnce();

        Assert.Single(planned);
        Assert.Equal(new ShardAddress("node-b", 0), bundle.Placement.GetPlacement(gameId).Owner);
        Assert.Equal(304, bundle.Adapter.Handle(Request(
            "GET",
            $"/games/{gameId}/state?after=1",
            "",
            sessionId,
            token)).StatusCode);
        Assert.NotNull(bundle.NodeB.Sessions.FindGame(gameId));
        Assert.True(bundle.Cluster.GetShardLoads().Single(load => load.Address == new ShardAddress("node-b", 0)).UsedBytes > 0);
    }

    private sealed class FixedPolicy(IReadOnlyList<MemoryRebalanceAction> actions) : IBalancingPolicy
    {
        public IReadOnlyList<MemoryRebalanceAction> Plan(IReadOnlyList<ShardLoadSnapshot> loads) => actions;
    }

    private static (string ShipId, PropertyBagObject Ship) AddShip(GameContext game)
    {
        var ship = new PropertyBagObject();
        ship.setProperty("Name", "ship");
        ship.setProperty("Pos", new Vector(0, 0));
        ship.setProperty("Angle", new MyAngle(1, 2));
        var shipId = game.AddObject(ship);
        return (shipId, ship);
    }
}
