using System.Reflection;
using SerialBench.Application;
using SerialCommunications.Serial;

namespace SerialBench.Tests;

public sealed class SessionCaptureTests
{
    [Fact]
    public void TypedObservationsPersistExactlyOnceWithSourceMetadataAndSuppression()
    {
        var path = TempPath();
        try
        {
            var time = DateTime.UnixEpoch.AddTicks(123);
            byte[] prefix = Enumerable.Repeat((byte)0x02, 300).ToArray();
            byte[] payload = [0x41, 0x03];
            byte[] suffix = [0x03, 0x12, 0x34];
            byte[] wire = [.. prefix, .. payload, .. suffix];
            var constructor = typeof(ReceivedData).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var data = (ReceivedData)constructor.Invoke([wire, prefix, payload, suffix, true, false, 0x1234, (ushort)0x5678, (ushort)0x0000, new byte[] { 0x12, 0x34 }]);

            using (var journal = new SessionJournalCapture(path))
            {
                Assert.True(journal.Enqueue(new TraceRecord(time, "TEST", TraceFlags.None, false,
                    new TransmittedFrameTrace(wire, prefix.Length, payload.Length))));
                Assert.True(journal.Enqueue(new TraceRecord(time.AddTicks(1), "TEST", TraceFlags.None, true,
                    new ReceivedFrameTrace(data, true))));
                Assert.True(journal.Enqueue(new TraceRecord(time.AddTicks(2), "TEST", TraceFlags.Noisy, true,
                    new TraceText(TraceCategory.Transport, "noisy failure"))));
                Assert.True(journal.Enqueue(new TraceRecord(time.AddTicks(3), "TEST", TraceFlags.None, true,
                    new ReceivedFrameTrace(data, false))));
                Assert.Equal(0, journal.Workspace.Store.EventCount);
                Assert.Equal(4, journal.Drain(10));
                Assert.Equal(4, journal.Workspace.Store.EventCount);
                Assert.Equal(1, journal.Workspace.Received.Count);
                Assert.Equal(time.AddTicks(3), journal.Workspace.Store.ReadRxMessage(0).TimestampUtc);
            }

            using var store = new SessionStore(path);
            Assert.Equal(4, store.EventCount);
            Assert.Equal([3], store.RxMessageEvents);
            var tx = Assert.IsType<TxSessionRecord>(store.ReadEvent(0));
            Assert.Equal(wire, tx.Prefix.Concat(tx.Payload).Concat(tx.Suffix).ToArray());
            Assert.Equal(time, tx.TimestampUtc);
            Assert.Equal("TEST", tx.EndpointName);
            var rx = Assert.IsType<RxSessionRecord>(store.ReadEvent(1));
            Assert.Equal(prefix, rx.Prefix);
            Assert.Equal(payload, rx.Payload);
            Assert.Equal(suffix, rx.Suffix);
            Assert.Equal(SessionCheckValidity.Invalid, rx.CheckValidity);
            Assert.True(rx.FramingValid);
            Assert.True(rx.Suppressed);
            Assert.True(rx.IsError);
            Assert.Equal(new byte[] { 0x12, 0x34 }, rx.CheckBytes);
            Assert.Equal(0x1234, rx.ReceivedCheckCode);
            Assert.Equal((ushort)0x5678, rx.CalculatedResidue);
            Assert.Equal((ushort)0, rx.ExpectedResidue);
            var diagnostic = Assert.IsType<DiagnosticSessionRecord>(store.ReadEvent(2));
            Assert.Equal(TraceFlags.Noisy, diagnostic.Flags);
            Assert.True(diagnostic.IsError);
            Assert.Equal(TraceCategory.Transport, diagnostic.Category);
            Assert.DoesNotContain("noisy failure", SessionTextRenderer.RenderTraceWindow([diagnostic], true, false));
            Assert.Contains("noisy failure", SessionTextRenderer.RenderTraceWindow([diagnostic], false, true));
            Assert.Contains("DELIVERY SUPPRESSED", SessionTextRenderer.RenderTrace(rx));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SwitchingAndClosingPreserveAcceptedObservations()
    {
        var first = TempPath();
        var second = TempPath();
        try
        {
            using (var journal = new SessionJournalCapture(first))
            {
                journal.EnqueueDiagnostic("before switch");
                journal.Open(second);
                journal.EnqueueDiagnostic("before close");
                Assert.Equal(0, journal.Workspace.Store.EventCount);
            }
            using var left = new SessionStore(first);
            using var right = new SessionStore(second);
            Assert.Equal("before switch", Assert.IsType<DiagnosticSessionRecord>(left.ReadEvent(0)).Text);
            Assert.Equal("before close", Assert.IsType<DiagnosticSessionRecord>(right.ReadEvent(0)).Text);
        }
        finally { File.Delete(first); File.Delete(second); }
    }

    [Fact]
    public void RecordingFailureStopsFurtherAdmissionAndIsVisible()
    {
        var path = TempPath();
        try
        {
            using var journal = new SessionJournalCapture(path);
            journal.Enqueue(new TraceRecord(DateTime.Now, "TEST", TraceFlags.None, false, new TraceText(TraceCategory.Transport, "invalid timestamp")));
            Assert.Equal(0, journal.Drain(10));
            Assert.NotNull(journal.Failure);
            Assert.False(journal.EnqueueDiagnostic("must not silently continue"));
            Assert.Equal(0, journal.Workspace.Store.EventCount);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SwitchingCannotHideNewlyDiscoveredRecordingFailure(bool samePath)
    {
        var first = TempPath();
        var second = TempPath();
        try
        {
            using (var journal = new SessionJournalCapture(first))
            {
                journal.EnqueueDiagnostic("valid before failure");
                journal.Enqueue(new TraceRecord(DateTime.Now, "TEST", TraceFlags.None, false,
                    new TraceText(TraceCategory.Transport, "invalid timestamp")));
                var failure = Assert.Throws<IOException>(() => journal.Open(samePath ? first : second));
                Assert.Same(journal.Failure, failure.InnerException);
                Assert.Equal(first, journal.Workspace.Path);
                Assert.False(File.Exists(second));
                Assert.False(journal.EnqueueDiagnostic("must not admit after failure"));
                Assert.Throws<IOException>(() => journal.Open(first));

                journal.Open(second);
                Assert.Null(journal.Failure);
                Assert.True(journal.EnqueueDiagnostic("new recording"));
            }
            using var left = new SessionStore(first);
            using var right = new SessionStore(second);
            Assert.Equal(1, left.EventCount);
            Assert.Equal("valid before failure", Assert.IsType<DiagnosticSessionRecord>(left.ReadEvent(0)).Text);
            Assert.Equal(1, right.EventCount);
            Assert.Equal("new recording", Assert.IsType<DiagnosticSessionRecord>(right.ReadEvent(0)).Text);
        }
        finally { File.Delete(first); File.Delete(second); }
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"SerialBench-{Guid.NewGuid():N}.sbss");
}
