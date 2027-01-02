using SerialCommunications.Serial;

namespace SerialBench.Application;

public enum JournalLifecycle { Opening, Recording, Failed, Closing, Closed }

public sealed record JournalState(string? Path, JournalLifecycle Lifecycle, Exception? Failure,
    int PendingCount, long PendingBytes, long DroppedCount, int PublishedCount, bool Complete);

/// <summary>Read-only view of one journal. A replacement invalidates the old view; no index or writer is exposed.</summary>
public sealed class JournalReader
{
    private readonly SessionStore store;
    internal JournalReader(SessionStore store, string path) { this.store = store; Path = path; }
    public string Path { get; }
    public int Count(JournalSequence sequence) => store.GetPublishedCount(sequence);
    public int EventOrdinal(JournalSequence sequence, int ordinal) => store.GetPublishedEventOrdinal(sequence, ordinal);
    public int FindOrdinal(JournalSequence sequence, int eventOrdinal) => store.FindPublishedOrdinal(sequence, eventOrdinal);
    public SessionRecord Read(JournalSequence sequence, int ordinal) => store.ReadPublished(sequence, ordinal);
    public IEnumerable<SessionRecord> ReadRange(JournalSequence sequence, int start, int count) =>
        store.ReadPublishedRange(sequence, start, count);
    public DateTime LatestInvalidReceiveUtc => store.LatestPublishedInvalidReceiveUtc;
}

/// <summary>One work-driven journal owner. Producers only enqueue immutable evidence and controls.</summary>
public sealed class JournalWriter
{
    private const long DefaultBudget = 64L * 1024 * 1024;
    private readonly long budget;
    private readonly object gate = new();
    private readonly LinkedList<Work> queue = new();
    private readonly Task worker;
    private SessionStore? store; // writer thread only
    private JournalReader? reader;
    private Exception? failure;
    private bool sealedIngress, closed, incomplete;
    private int pendingCount, pendingGaps;
    private long pendingBytes, dropped;
    private bool stateNotificationPending;

    private abstract record Work;
    private sealed record Observation(TraceRecord? Trace, DiagnosticSessionRecord? Diagnostic, long Bytes) : Work
    {
        public DateTime Timestamp => Trace?.TimestampUtc ?? Diagnostic!.TimestampUtc;
    }
    private sealed record Gap(long Count, DateTime Earliest, DateTime Latest) : Work;
    private sealed record Control(string? Path, TaskCompletionSource Completion, bool Overwrite = false) : Work;

    public JournalWriter(long ingressBudgetBytes = DefaultBudget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ingressBudgetBytes, 1024);
        budget = ingressBudgetBytes;
        worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public JournalReader? Reader { get { lock (gate) return reader; } }
    public JournalState State
    {
        get
        {
            lock (gate)
                return new(reader?.Path, closed ? JournalLifecycle.Closed : sealedIngress ? JournalLifecycle.Closing :
                    failure is not null ? JournalLifecycle.Failed : reader is null ? JournalLifecycle.Opening : JournalLifecycle.Recording,
                    failure, pendingCount, pendingBytes, dropped, reader?.Count(JournalSequence.All) ?? 0,
                    !incomplete && pendingGaps == 0 && failure is null);
        }
    }

    /// <summary>Operational changes only; handlers run outside the writer and admission gate.</summary>
    public event Action? StateChanged;

    private void NotifyLocked()
    {
        if (stateNotificationPending) return;
        stateNotificationPending = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (gate) stateNotificationPending = false;
            var handlers = StateChanged;
            if (handlers is null) return;
            foreach (Action handler in handlers.GetInvocationList())
                try { handler(); } catch { /* Consumer faults cannot stop recording. */ }
        });
    }

    public bool Enqueue(TraceRecord trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        return Admit(new Observation(trace, null, Estimate(trace)));
    }

    public bool EnqueueDiagnostic(string text, bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Admit(new Observation(null, new DiagnosticSessionRecord(DateTime.UtcNow, text) { IsError = isError },
            256L + 2L * text.Length));
    }

    private static long Estimate(TraceRecord trace) => 256L + 2L * trace.EndpointName.Length + (trace.Observation switch
    {
        CommandTrace x => x.PayloadBytes.Length + 2L * (x.RejectionReason?.Length ?? 0),
        WriteAttemptTrace x => x.Bytes.Length,
        AcquiredBytesTrace x => x.Bytes.Length,
        TransmittedFrameTrace x => x.WireBytes.Length,
        ReceivedFrameTrace x => (long)x.Data.PrefixBytes.Length + x.Data.PayloadBytes.Length +
            x.Data.SuffixBytes.Length + x.Data.CheckBytes.Length,
        TraceText x => 2L * x.Text.Length,
        _ => 256L
    });

    private bool Admit(Observation item)
    {
        lock (gate)
        {
            if (sealedIngress || failure is not null || reader is null) return false;
            queue.AddLast(item);
            pendingCount++;
            pendingBytes += item.Bytes;
            if (pendingBytes > budget) TrimLocked();
            Monitor.Pulse(gate);
            return true;
        }
    }

    // Replace discarded observations in place. Adjacent gaps coalesce, but never across a control.
    private void TrimLocked()
    {
        var node = queue.First;
        while (pendingBytes > budget - budget / 4 && node is not null)
        {
            var next = node.Next;
            if (node.Value is Observation item)
            {
                pendingCount--;
                pendingBytes -= item.Bytes;
                dropped++;
                var gap = new Gap(1, item.Timestamp, item.Timestamp);
                if (node.Previous is { Value: Gap previous } prior)
                {
                    gap = Merge(previous, gap);
                    queue.Remove(prior);
                    pendingGaps--;
                }
                if (next is { Value: Gap following })
                {
                    gap = Merge(gap, following);
                    next = next.Next;
                    queue.Remove(node.Next!);
                    pendingGaps--;
                }
                node.Value = gap;
                pendingGaps++;
            }
            node = next;
        }
        NotifyLocked();
    }

    private static Gap Merge(Gap a, Gap b) => new(a.Count + b.Count,
        a.Earliest < b.Earliest ? a.Earliest : b.Earliest, a.Latest > b.Latest ? a.Latest : b.Latest);

    public Task OpenAsync(string path, bool overwrite = false) => Request(Path.GetFullPath(path), overwrite);
    public Task PublishAsync() => Request(null);

    private Task Request(string? path, bool overwrite = false)
    {
        lock (gate)
        {
            if (sealedIngress) return Task.FromException(new ObjectDisposedException(nameof(JournalWriter)));
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.AddLast(new Control(path, completion, overwrite));
            Monitor.Pulse(gate);
            return completion.Task;
        }
    }

    public Task StopAsync()
    {
        lock (gate)
        {
            sealedIngress = true;
            NotifyLocked();
            Monitor.Pulse(gate);
            return worker;
        }
    }

    private void Run()
    {
        long lastPublish = Environment.TickCount64;
        try
        {
            while (true)
            {
                Work? work;
                lock (gate)
                {
                    // An idle writer has already published its tail.
                    while (queue.Count == 0 && !sealedIngress && (failure is not null || store is null || store.PendingBytes == 0))
                        Monitor.Wait(gate);
                    if (queue.Count == 0 && sealedIngress) break;
                    work = queue.First?.Value;
                    if (work is not null) queue.RemoveFirst();
                    if (work is Observation item) { pendingBytes -= item.Bytes; pendingCount--; }
                }

                if (work is Control control)
                {
                    try
                    {
                        if (control.Path is { } path) Switch(path, control.Overwrite);
                        else
                        {
                            if (failure is { } error) throw new IOException("Recording failed.", error);
                            try { store?.Flush(); } catch (Exception e) { Fail(e); throw; }
                        }
                        control.Completion.TrySetResult();
                    }
                    catch (Exception e) { if (store is null) Fail(e); control.Completion.TrySetException(e); }
                }
                else if (failure is null && store is { } target)
                {
                    try
                    {
                        if (work is Observation item)
                            target.Append(item.Trace is { } trace ? SessionRecorder.MapTrace(trace) : item.Diagnostic!);
                        else if (work is Gap gap)
                        {
                            lock (gate) incomplete = true;
                            target.Append(new DiagnosticSessionRecord(gap.Earliest, $"{SessionStore.DiscontinuityPrefix}discarded {gap.Count} observations; source UTC {gap.Earliest:O} through {gap.Latest:O}") { IsError = true });
                        }
                        bool empty;
                        lock (gate) empty = queue.Count == 0;
                        if (work is null || empty || Environment.TickCount64 - lastPublish >= 50)
                        {
                            target.Flush();
                            lastPublish = Environment.TickCount64;
                        }
                    }
                    catch (Exception e) { Fail(e); }
                }
                if (work is Gap)
                    lock (gate) { pendingGaps--; NotifyLocked(); }
            }
            if (failure is null)
                try { store?.Flush(); } catch (Exception e) { Fail(e); }
        }
        catch (Exception e) { Fail(e); }
        finally
        {
            try { store?.Dispose(); } catch (Exception e) { Fail(e); }
            lock (gate)
            {
                closed = sealedIngress = true;
                foreach (var work in queue)
                    if (work is Control control)
                        control.Completion.TrySetException(new IOException("Journal writer stopped.", failure));
                queue.Clear();
                pendingCount = pendingGaps = 0;
                pendingBytes = 0;
                NotifyLocked();
            }
        }
    }

    private void Switch(string path, bool overwrite)
    {
        if (reader is { } current && string.Equals(path, current.Path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            if (overwrite)
            {
                // Release both handles before truncating the selected file.
                if (failure is null) store!.Flush();
                store!.Dispose();
                store = null;
                lock (gate) { reader = null; NotifyLocked(); }
                var fresh = new SessionStore(path, true);
                store = fresh;
                lock (gate)
                {
                    reader = new JournalReader(fresh, path);
                    failure = null;
                    incomplete = false;
                    NotifyLocked();
                }
                return;
            }
            if (failure is not null) throw new IOException("Choose a different journal after recording failed.", failure);
            try { store!.Flush(); } catch (Exception e) { Fail(e); throw; }
            return;
        }
        if (failure is null)
            try { store?.Flush(); } catch (Exception e) { Fail(e); throw; }

        // Failed replacement leaves the current reader and file selected.
        var replacement = new SessionStore(path, overwrite);
        try { store?.Dispose(); }
        catch (Exception e)
        {
            replacement.Dispose();
            Fail(e);
            throw;
        }
        store = replacement;
        lock (gate)
        {
            reader = new JournalReader(replacement, path);
            failure = null;
            incomplete = replacement.HasDiscontinuity;
            NotifyLocked();
        }
    }

    private void Fail(Exception error)
    {
        lock (gate)
        {
            failure ??= error;
            incomplete = true;
            NotifyLocked();
        }
    }
}
