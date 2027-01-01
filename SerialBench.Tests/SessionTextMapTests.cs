using SerialBench.Application;

namespace SerialBench.Tests;

public sealed class SessionTextMapTests
{
    private static RxSessionRecord Rx(params byte[] payload) =>
        new(DateTime.UnixEpoch, SessionCheckValidity.Ignore, [], payload, []);

    [Fact]
    public void PayloadAnchorSurvivesRepresentationAndWindowChanges()
    {
        var record = Rx(65, 13, 255, 92, 66);
        var text = SessionTextMap.Received(10, new[] { Rx(90), record }, ReceivedDataFormat.Text);
        var hex = SessionTextMap.Received(11, new[] { record }, ReceivedDataFormat.Bytes);
        var anchor = text.Capture(1 + Environment.NewLine.Length + 5);
        Assert.Equal(new SessionTextPosition(11, 2), anchor!.Value);
        Assert.Equal(6, hex.Resolve(anchor.Value)!.Value);
        Assert.Equal(anchor, hex.Capture(7));
    }

    [Fact]
    public void EveryByteRoundTripsInBothRepresentations()
    {
        var record = Rx(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        foreach (var format in new[] { ReceivedDataFormat.Text, ReceivedDataFormat.Bytes })
        {
            var map = SessionTextMap.Received(42, new[] { record }, format);
            Assert.Equal(SessionTextRenderer.RenderReceived(record, format), map.Text);
            for (var i = 0; i <= 256; i++)
            {
                var anchor = new SessionTextPosition(42, i);
                Assert.Equal(anchor, map.Capture(map.Resolve(anchor)!.Value)!.Value);
            }
        }
    }

    [Fact]
    public void TraceAnchorUsesEventOrdinalAcrossFilters()
    {
        var a = new DiagnosticSessionRecord(DateTime.UnixEpoch, "First");
        var b = new DiagnosticSessionRecord(DateTime.UnixEpoch, "Second");
        var all = SessionTextMap.Trace(0, new SessionRecord[] { a, b }, i => i + 10);
        var filtered = SessionTextMap.Trace(0, new SessionRecord[] { b }, _ => 11);
        var anchor = all.Capture(SessionTextRenderer.RenderTrace(a).Length + Environment.NewLine.Length + 4);
        Assert.Equal(new SessionTextPosition(11, 4), anchor!.Value);
        Assert.Equal(4, filtered.Resolve(anchor.Value)!.Value);
        Assert.Null(filtered.Resolve(new(10, 0)));
    }

    [Fact]
    public void EmptyWindowAndEmptyPayloadAreDistinct()
    {
        var empty = SessionTextMap.Received(0, Array.Empty<RxSessionRecord>(), ReceivedDataFormat.Text);
        Assert.Null(empty.Capture(0));
        var record = SessionTextMap.Received(7, new[] { Rx() }, ReceivedDataFormat.Text);
        Assert.Equal(new SessionTextPosition(7, 0), record.Capture(0)!.Value);
    }
}
