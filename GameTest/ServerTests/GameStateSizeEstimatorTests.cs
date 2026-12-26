using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameStateSizeEstimatorTests
{
    private static readonly GameSnapshot EmptySnapshot =
        new(1, new Dictionary<string, IReadOnlyDictionary<string, object?>>());

    private static readonly GameDiff EmptyDiff =
        new(0, 1, new Dictionary<string, IReadOnlyDictionary<string, object?>>(), []);

    [Fact]
    public void EstimateValue_CoversScalarsCollectionsGameTypesAndFallback()
    {
        var estimator = new DefaultGameStateSizeEstimator();

        Assert.Equal(0, estimator.EstimateValue(null));
        Assert.True(estimator.EstimateValue("abcd") > estimator.EstimateValue("ab"));
        Assert.True(estimator.EstimateValue("ab") > 0);
        Assert.True(estimator.EstimateValue(true) > 0);
        Assert.True(estimator.EstimateValue(42) > 0);
        Assert.True(estimator.EstimateValue(42L) > 0);
        Assert.True(estimator.EstimateValue(1.5) > 0);
        Assert.True(estimator.EstimateValue(2.5m) > 0);
        Assert.True(estimator.EstimateValue(new Vector(1, 2)) > 0);
        Assert.True(estimator.EstimateValue(new MyAngle(1, 2)) > 0);
        Assert.True(estimator.EstimateValue(new[] { 1, 2 }) > estimator.EstimateValue(new[] { 1 }));
        Assert.True(estimator.EstimateValue(new[] { "a", "b" }) > estimator.EstimateValue(new[] { "a" }));
        Assert.True(estimator.EstimateValue(new Dictionary<string, object?> { ["a"] = "b" }) > 0);
        Assert.True(estimator.EstimateValue(new object()) > 0);
    }

    [Fact]
    public void EstimateCommandSnapshotAndDiff_ArePositiveAndGrowWithPayload()
    {
        var estimator = new DefaultGameStateSizeEstimator();
        var small = new CommandDescriptor(
            "g",
            "s",
            "m",
            "Move",
            new Dictionary<string, object?> { ["x"] = 1 });
        var big = new CommandDescriptor(
            "game-with-long-id",
            "session-with-long-id",
            "message-with-long-id",
            "MoveCommand",
            new Dictionary<string, object?> { ["x"] = "long-value-string" });

        Assert.True(estimator.EstimateCommand(small) > 0);
        Assert.True(estimator.EstimateCommand(big) > estimator.EstimateCommand(small));

        var emptySnapshot = new GameSnapshot(
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>());
        var filledSnapshot = new GameSnapshot(
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["ship"] = new Dictionary<string, object?> { ["Pos"] = new Vector(1, 2) }
            });
        Assert.True(estimator.EstimateSnapshot(emptySnapshot) > 0);
        Assert.True(estimator.EstimateSnapshot(filledSnapshot) > estimator.EstimateSnapshot(emptySnapshot));

        var emptyDiff = new GameDiff(
            0,
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            []);
        var filledDiff = new GameDiff(
            0,
            1,
            new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["ship"] = new Dictionary<string, object?> { ["Pos"] = new[] { 1, 2 } }
            },
            ["removed"]);
        Assert.True(estimator.EstimateDiff(emptyDiff) > 0);
        Assert.True(estimator.EstimateDiff(filledDiff) > estimator.EstimateDiff(emptyDiff));
    }

    [Fact]
    public void EstimateMethods_RejectNullArguments()
    {
        var estimator = new DefaultGameStateSizeEstimator();

        Assert.Throws<ArgumentNullException>(() => estimator.EstimateCommand(null!));
        Assert.Throws<ArgumentNullException>(() => estimator.EstimateSnapshot(null!));
        Assert.Throws<ArgumentNullException>(() => estimator.EstimateDiff(null!));
    }
}
