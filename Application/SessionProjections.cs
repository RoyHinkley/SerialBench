namespace SerialBench.Application;

/// <summary>Bounded Received projection over the Rx-message index of a session store.</summary>
public sealed class ReceivedSessionProjection
{
    private readonly Func<int> count;
    private readonly SessionRecordWindow<RxSessionRecord> window;

    public ReceivedSessionProjection(SessionStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        count = () => store.RxMessageCount;
        window = new SessionRecordWindow<RxSessionRecord>(store.ReadRxMessage);
    }

    public ReceivedSessionProjection(JournalReader reader)
    {
        count = () => reader.Count(JournalSequence.Received);
        window = new SessionRecordWindow<RxSessionRecord>(ordinal => (RxSessionRecord)reader.Read(JournalSequence.Received, ordinal));
    }

    public int Count => count();
    public int StartOrdinal => window.StartOrdinal;
    public int EndOrdinal => window.EndOrdinal;
    public IReadOnlyList<RxSessionRecord> Records => window.Records;

    public void EnsureVisibleRange(int firstVisibleOrdinal, int lastVisibleOrdinal) =>
        window.EnsureVisibleRange(firstVisibleOrdinal, lastVisibleOrdinal, Count);

    public void ShowTail(int visibleRecordCount)
    {
        if (visibleRecordCount < 0) throw new ArgumentOutOfRangeException(nameof(visibleRecordCount));
        var total = Count;
        if (total == 0) { window.Clear(); return; }
        var last = total - 1;
        var first = Math.Max(0, total - Math.Max(1, visibleRecordCount));
        window.EnsureVisibleRange(first, last, total);
    }

    /// <summary>Incorporates a newly appended Rx record without rereading it when the staged window reaches the old tail.</summary>
    public bool TryAppendTail(int rxOrdinal, RxSessionRecord record) => window.TryAppendTail(rxOrdinal, record);

    public string Render(ReceivedDataFormat format) => SessionTextRenderer.RenderReceivedWindow(window.Records, format);
}

/// <summary>Bounded chronological Trace projection over every event in a session store.</summary>
public sealed class TraceSessionProjection
{
    private readonly SessionStore? store;
    private readonly JournalReader? reader;
    private JournalSequence sequence = JournalSequence.All;
    private readonly SessionRecordWindow<SessionRecord> window;
    private IReadOnlyList<int>? filteredIndex;

    public TraceSessionProjection(SessionStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        window = new SessionRecordWindow<SessionRecord>(ordinal => store.ReadEvent(EventOrdinal(ordinal)));
    }

    public TraceSessionProjection(JournalReader reader)
    {
        this.reader = reader ?? throw new ArgumentNullException(nameof(reader));
        window = new SessionRecordWindow<SessionRecord>(ordinal => reader.Read(sequence, ordinal));
    }

    public int Count => reader?.Count(sequence) ?? filteredIndex?.Count ?? store!.EventCount;
    public int EventOrdinal(int projectionOrdinal) => reader is not null ? reader.EventOrdinal(sequence, projectionOrdinal) :
        filteredIndex is null ? projectionOrdinal : filteredIndex[projectionOrdinal];
    public int FindOrdinal(int eventOrdinal) => reader is not null ? reader.FindOrdinal(sequence, eventOrdinal) :
        throw new InvalidOperationException("Requires a published journal reader.");

    public void SetFilter(bool includeDetail, bool includeNoisy)
    {
        if (reader is not null)
        {
            var selected = includeDetail && includeNoisy ? JournalSequence.All : includeDetail ? JournalSequence.Detailed :
                includeNoisy ? JournalSequence.Noisy : JournalSequence.Ordinary;
            if (sequence != selected) { sequence = selected; window.Clear(); }
            return;
        }
        var next = store!.TraceIndex(includeDetail, includeNoisy);
        if (ReferenceEquals(filteredIndex, next)) return;
        filteredIndex = next;
        window.Clear();
    }
    public int StartOrdinal => window.StartOrdinal;
    public int EndOrdinal => window.EndOrdinal;
    public IReadOnlyList<SessionRecord> Records => window.Records;

    public void EnsureVisibleRange(int firstVisibleOrdinal, int lastVisibleOrdinal) =>
        window.EnsureVisibleRange(firstVisibleOrdinal, lastVisibleOrdinal, Count);

    public void ShowTail(int visibleRecordCount)
    {
        if (visibleRecordCount < 0) throw new ArgumentOutOfRangeException(nameof(visibleRecordCount));
        var total = Count;
        if (total == 0) { window.Clear(); return; }
        var last = total - 1;
        var first = Math.Max(0, total - Math.Max(1, visibleRecordCount));
        window.EnsureVisibleRange(first, last, total);
    }

    /// <summary>Incorporates a newly appended event without rereading it when the staged window reaches the old tail.</summary>
    public bool TryAppendTail(int eventOrdinal, SessionRecord record)
    {
        if (Count == 0 || EventOrdinal(Count - 1) != eventOrdinal) return false;
        return window.TryAppendTail(Count - 1, record);
    }

    public string Render() => SessionTextRenderer.RenderTraceWindow(window.Records);
}
