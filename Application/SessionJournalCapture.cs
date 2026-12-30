using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Accepts live observations from the channel dispatcher; one application context owns the workspace,
/// appends, reads, flushes and switching/closing. No file I/O or rendering runs on a channel callback.</summary>
public sealed class SessionJournalCapture : IDisposable
{
    private readonly object ingressGate = new();
    private Queue<Ingress> ingress = new();
    private bool accepting = true;
    private bool disposed;
    private readonly record struct Ingress(TraceRecord? Trace, DiagnosticSessionRecord? Diagnostic);

    public SessionJournalCapture(string path) => Workspace = new SessionWorkspace(path);
    public SessionWorkspace Workspace { get; }
    public Exception? Failure { get; private set; }
    public int PendingCount { get { lock (ingressGate) return ingress.Count; } }

    /// <summary>Queues evidence without copying, encoding, filtering, or waiting for the journal owner.</summary>
    public bool Enqueue(TraceRecord trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        lock (ingressGate)
        {
            if (!accepting) return false;
            ingress.Enqueue(new Ingress(trace, null));
            return true;
        }
    }

    public bool EnqueueDiagnostic(string text, bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (ingressGate)
        {
            if (!accepting) return false;
            ingress.Enqueue(new Ingress(null, new DiagnosticSessionRecord(DateTime.UtcNow, text) { IsError = isError }));
            return true;
        }
    }

    /// <summary>Appends a bounded batch on the owner context. A storage failure stops admission
    /// and cannot silently turn into an incomplete but apparently healthy recording.</summary>
    public int Drain(int maximumRecords)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumRecords);
        if (Failure is not null) return 0;
        var count = 0;
        try
        {
            while (count < maximumRecords)
            {
                Ingress item;
                lock (ingressGate)
                    if (!ingress.TryDequeue(out item)) break;
                if (item.Trace is { } trace) Workspace.Recorder.RecordTrace(trace);
                else Workspace.Recorder.Record(item.Diagnostic!);
                count++;
            }
        }
        catch (Exception e) { MarkFailure(e); }
        return count;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Failure is not null) return;
        try { Workspace.Store.Flush(); }
        catch (Exception e) { MarkFailure(e); }
    }

    private void MarkFailure(Exception e)
    {
        Failure ??= e;
        lock (ingressGate)
        {
            accepting = false;
            ingress = new Queue<Ingress>(); // Do not retain an unbounded backlog after recording fails.
        }
    }

    /// <summary>Switches the current file at the ingress boundary. Already accepted observations
    /// belong to the old journal; observations accepted after this boundary belong to the replacement.
    /// Source timestamps can precede the boundary because notification delivery is asynchronous.</summary>
    public void Open(string path)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Failure is not null && string.Equals(System.IO.Path.GetFullPath(path), Workspace.Path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new IOException("Choose a new journal after recording has failed.");
        if (Failure is null)
        {
            // Only this owner ever removes records. Producers added after this snapshot remain queued.
            Drain(PendingCount);
            Flush();
            // Do not let a switch implicitly acknowledge a newly discovered recording failure.
            // Leave the failed journal selected; the operator can explicitly choose another file.
            if (Failure is { } failure)
                throw new IOException($"Recording failed before switching sessions: {failure.Message}", failure);
        }
        Workspace.Open(path);
        Failure = null;
        lock (ingressGate) accepting = true;
    }

    /// <summary>After the channel's bounded notification drain, prevent further admission and
    /// append/flush all observations already accepted by the application.</summary>
    public void Dispose()
    {
        if (disposed) return;
        lock (ingressGate) accepting = false;
        try
        {
            Drain(PendingCount);
            Flush();
            Workspace.Dispose();
        }
        catch (Exception e) { MarkFailure(e); }
        finally { disposed = true; }
    }
}
