using SerialBench.Application;

namespace SerialBench.Tests;

public sealed class SessionViewportTests
{
    [Theory]
    [InlineData(0, 100, null, SessionViewportState.Empty)]
    [InlineData(20, 100, 120.0, SessionViewportState.TailAligned)]
    [InlineData(20, 100, 120.4, SessionViewportState.TailAligned)]
    [InlineData(20, 100, 119.6, SessionViewportState.TailAligned)]
    [InlineData(20, 100, 80.0, SessionViewportState.TailVisible)]
    [InlineData(20, 100, 20.0, SessionViewportState.TailVisible)]
    [InlineData(20, 100, 121.0, SessionViewportState.Historical)]
    [InlineData(20, 100, 2000.0, SessionViewportState.Historical)]
    public void StateUsesActualTailEnd(double top, double height, double? tail, SessionViewportState expected)
        => Assert.Equal(expected, new SessionViewport(top, height, tail).State);

    [Fact]
    public void UnstagedTailIsHistorical()
        => Assert.Equal(SessionViewportState.Historical, new SessionViewport(0, 100, double.PositiveInfinity).State);

    [Theory]
    [InlineData(120, 150, 50)]
    [InlineData(80, 110, 20)]
    [InlineData(80, 120, 20)]
    [InlineData(80, 150, 50)]
    [InlineData(200, 230, 20)]
    public void ArrivalConsumesSpareSpaceBeforeScrolling(double tail, double newTail, double expected)
        => Assert.Equal(expected, new SessionViewport(20, 100, tail).TopAfterArrival(newTail));

    [Fact]
    public void EnlargingHistoricalViewportResumesFollowing()
    {
        Assert.Equal(SessionViewportState.Historical, new SessionViewport(20, 100, 150).State);
        Assert.Equal(SessionViewportState.TailVisible, new SessionViewport(20, 150, 150).State);
    }

    [Fact]
    public void EmptyProjectionAllowsNoOverscroll()
        => Assert.Equal(0d, SessionViewport.MaximumTop(null));

    [Fact]
    public void OverscrollStopsAtTailEnd()
        => Assert.Equal(150d, SessionViewport.MaximumTop(150));
}
