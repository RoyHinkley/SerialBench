using SerialBench.Application;
using Xunit;

namespace SerialBench.Tests;

public class CommandHistoryTests
{
    [Fact]
    public void EditedReplayAdvancesWithoutChangingOriginal()
    {
        var h = new CommandHistory();
        h.Record("A"); h.Record("B"); h.Record("C");
        Assert.Equal("C", h.Recall(-1, ""));
        Assert.Equal("B", h.Recall(-1, "C"));
        Assert.Equal("C", h.Record("B edited"));
        Assert.Equal("B edited", h.Record("C"));
        Assert.Equal("C", h.Record("B edited"));
    }

    [Fact]
    public void DraftRestoredOnReturningToEnd()
    {
        var h = new CommandHistory();
        h.Record("A");
        Assert.Equal("A", h.Recall(-1, "draft"));
        Assert.Equal("draft", h.Recall(1, "edited"));
        Assert.False(h.Replaying);
    }

    [Fact]
    public void CapacityTrimPreservesNextEntry()
    {
        var h = new CommandHistory { Capacity = 3 };
        h.Record("A"); h.Record("B"); h.Record("C");
        h.Recall(-1, ""); h.Recall(-1, ""); h.Recall(-1, "");
        Assert.Equal("B", h.Record("A edited"));
        Assert.Equal("C", h.Record("B edited"));
        Assert.Equal(3, h.Count);
    }

    [Fact]
    public void ResetCursorPreservesHistoryAndDiscardsDraft()
    {
        var h = new CommandHistory();
        h.Record("A"); h.Record("B");
        h.Recall(-1, "draft");
        h.ResetCursor();
        Assert.False(h.Replaying);
        Assert.Equal(2, h.Count);
        Assert.Equal("B", h.Recall(-1, ""));
        Assert.Equal("", h.Recall(1, "B"));
    }

    [Fact]
    public void ClearAndZeroCapacity()
    {
        var h = new CommandHistory();
        h.Record("A"); h.Recall(-1, "");
        h.Clear();
        Assert.False(h.Replaying);
        Assert.Null(h.Recall(-1, ""));
        h.Capacity = 0;
        Assert.Null(h.Record("B"));
        Assert.Equal(0, h.Count);
    }
}
