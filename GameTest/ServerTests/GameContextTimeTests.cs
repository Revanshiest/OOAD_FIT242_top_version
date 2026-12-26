using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class GameContextTimeTests
{
    [Fact]
    public void GameContext_ClockStartsAtZeroAdvancesAndRestores()
    {
        var game = new GameContext("game-1");

        Assert.Equal(0, game.Tick);
        Assert.Empty(game.Schedule.Snapshot());
        Assert.Equal(1, game.AdvanceTick());
        Assert.Equal(1, game.Tick);

        game.RestoreTick(5);
        Assert.Equal(5, game.Tick);
        Assert.Equal(6, game.AdvanceTick());

        Assert.Throws<ArgumentOutOfRangeException>(() => game.RestoreTick(-1));

        game.RestoreTick(long.MaxValue);
        Assert.Throws<OverflowException>(() => game.AdvanceTick());
    }
}
