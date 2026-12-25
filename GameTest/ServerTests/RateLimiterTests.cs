using SpaceBattle.Server;

namespace SpaceBattle.Lib.Test;

public class RateLimiterTests
{
    [Fact]
    public void TryAcquire_EnforcesLimitPerKeyAndWindow()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var limiter = new RateLimiter(() => now);

        Assert.True(limiter.TryAcquire("a", 2, TimeSpan.FromSeconds(60)));
        Assert.True(limiter.TryAcquire("a", 2, TimeSpan.FromSeconds(60)));
        Assert.False(limiter.TryAcquire("a", 2, TimeSpan.FromSeconds(60)));
        Assert.True(limiter.TryAcquire("b", 2, TimeSpan.FromSeconds(60)));

        now = now.AddSeconds(61);

        Assert.Equal(0, limiter.Prune(TimeSpan.FromSeconds(60)) - 2);
        Assert.Equal(0, limiter.TrackedKeyCount);
        Assert.True(limiter.TryAcquire("a", 2, TimeSpan.FromSeconds(60)));
        Assert.Equal(1, limiter.TrackedKeyCount);
    }

    [Fact]
    public void RateLimiter_RejectsInvalidArguments()
    {
        var limiter = new RateLimiter(() => DateTimeOffset.UtcNow);
        Assert.Throws<ArgumentException>(() => limiter.TryAcquire(" ", 1, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => limiter.TryAcquire("a", 0, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => limiter.TryAcquire("a", 1, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => limiter.Prune(TimeSpan.Zero));
        Assert.Throws<ArgumentNullException>(() => new RateLimiter(null!));
    }
}
