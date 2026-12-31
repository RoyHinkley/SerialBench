using SerialBench.Application;

namespace SerialBench.Tests;

public sealed class JournalWriterTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sbss");
    private static Task Bound(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task PublicationAndSwitchPreserveIngressOrder()
    {
        var first = TempPath();
        var second = TempPath();
        var writer = new JournalWriter();
        try
        {
            await Bound(writer.OpenAsync(first));
            var old = writer.Reader!;
            Assert.True(writer.EnqueueDiagnostic("before"));
            await Bound(writer.PublishAsync());
            Assert.Equal("before", Assert.IsType<DiagnosticSessionRecord>(old.Read(JournalSequence.All, 0)).Text);
            var range = old.ReadRange(JournalSequence.All, 0, 100);
            Assert.True(writer.EnqueueDiagnostic("also before"));
            await Bound(writer.PublishAsync());
            Assert.Single(range);
            var change = writer.OpenAsync(second);
            Assert.True(writer.EnqueueDiagnostic("after"));
            await Bound(change);
            await Bound(writer.PublishAsync());
            Assert.Throws<ObjectDisposedException>(() => old.Read(JournalSequence.All, 0));
            Assert.Equal("after", Assert.IsType<DiagnosticSessionRecord>(writer.Reader!.Read(JournalSequence.All, 0)).Text);
            await Bound(writer.StopAsync());
            using var reopened = new SessionStore(first);
            Assert.Equal(2, reopened.EventCount);
        }
        finally { await Bound(writer.StopAsync()); File.Delete(first); File.Delete(second); }
    }

    [Fact]
    public async Task OversizedObservationProducesPersistentGap()
    {
        var path = TempPath();
        var writer = new JournalWriter(1024);
        try
        {
            await Bound(writer.OpenAsync(path));
            Assert.True(writer.EnqueueDiagnostic(new string('x', 2048)));
            await Bound(writer.PublishAsync());
            Assert.False(writer.State.Complete);
            Assert.Equal(1L, writer.State.DroppedCount);
            var marker = Assert.IsType<DiagnosticSessionRecord>(writer.Reader!.Read(JournalSequence.All, 0));
            Assert.True(marker.IsError);
            Assert.Contains("JOURNAL DISCONTINUITY", marker.Text);
            await Bound(writer.StopAsync());
            var reopened = new JournalWriter();
            try
            {
                await Bound(reopened.OpenAsync(path));
                Assert.False(reopened.State.Complete);
            }
            finally { await Bound(reopened.StopAsync()); }
        }
        finally { await Bound(writer.StopAsync()); File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentPublicationDoesNotExposePartialRecords()
    {
        var path = TempPath();
        var writer = new JournalWriter();
        try
        {
            await Bound(writer.OpenAsync(path));
            var reader = writer.Reader!;
            var producer = Task.Run(() =>
            {
                for (int i = 0; i < 2000; i++) Assert.True(writer.EnqueueDiagnostic(i.ToString()));
            });
            var consumer = Task.Run(async () =>
            {
                int next = 0;
                while (next < 2000)
                {
                    int count = reader.Count(JournalSequence.All);
                    foreach (var record in reader.ReadRange(JournalSequence.All, next, count - next))
                        Assert.Equal((next++).ToString(), Assert.IsType<DiagnosticSessionRecord>(record).Text);
                    if (next < 2000) await Task.Delay(1);
                }
            });
            await Bound(producer);
            await Bound(writer.PublishAsync());
            await Bound(consumer);
            Assert.Equal(2000, writer.State.PublishedCount);
        }
        finally { await Bound(writer.StopAsync()); File.Delete(path); }
    }

    [Fact]
    public async Task InvalidReplacementLeavesCurrentJournalAvailable()
    {
        var path = TempPath();
        var bad = TempPath();
        var writer = new JournalWriter();
        try
        {
            File.WriteAllText(bad, "not a journal");
            await Bound(writer.OpenAsync(path));
            var reader = writer.Reader;
            await Assert.ThrowsAsync<InvalidDataException>(() => Bound(writer.OpenAsync(bad)));
            Assert.Same(reader, writer.Reader);
            Assert.True(writer.EnqueueDiagnostic("still recording"));
            await Bound(writer.PublishAsync());
            Assert.Equal(1, writer.State.PublishedCount);
        }
        finally { await Bound(writer.StopAsync()); File.Delete(path); File.Delete(bad); }
    }
}
