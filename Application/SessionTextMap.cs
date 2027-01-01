using System.Text;

namespace SerialBench.Application;

/// <summary>Stable position within a record: payload byte for Communications, UTF-16 offset for Trace.</summary>
public readonly record struct SessionTextPosition(int RecordOrdinal, int Offset);

/// <summary>Maps a bounded rendered window to logical record positions, independently of layout.</summary>
public sealed class SessionTextMap
{
    private sealed record Entry(int Ordinal, int Start, int Length, int[]? ByteStarts);
    private readonly List<Entry> entries = [];
    public string Text { get; }

    private SessionTextMap(IEnumerable<(int Ordinal, string Text, int[]? ByteStarts)> records)
    {
        var builder = new StringBuilder();
        foreach (var record in records)
        {
            if (entries.Count != 0) builder.Append(Environment.NewLine);
            entries.Add(new(record.Ordinal, builder.Length, record.Text.Length, record.ByteStarts));
            builder.Append(record.Text);
        }
        Text = builder.ToString();
    }

    public static SessionTextMap Received(int startOrdinal, IEnumerable<RxSessionRecord> records, ReceivedDataFormat format) =>
        new(records.Select((record, i) =>
        {
            var text = SessionTextRenderer.RenderReceived(record, format);
            var starts = new int[record.Payload.Length + 1];
            var position = 0;
            for (var b = 0; b < record.Payload.Length; b++)
            {
                starts[b] = position;
                position += format == ReceivedDataFormat.Bytes ? 3 :
                    record.Payload[b] switch
                    {
                        9 or 10 or 13 or 92 => 2,
                        >= 32 and <= 126 => 1,
                        _ => 4
                    };
            }
            starts[^1] = text.Length;
            return (startOrdinal + i, text, (int[]?)starts);
        }));

    public static SessionTextMap Trace(int startOrdinal, IEnumerable<SessionRecord> records, Func<int, int> eventOrdinal) =>
        new(records.Select((record, i) => (eventOrdinal(startOrdinal + i), SessionTextRenderer.RenderTrace(record), (int[]?)null)));

    public SessionTextPosition? Capture(int characterIndex)
    {
        if (entries.Count == 0) return null;
        characterIndex = Math.Clamp(characterIndex, 0, Text.Length);
        var lo = 0;
        var hi = entries.Count;
        while (lo + 1 < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (entries[mid].Start <= characterIndex) lo = mid;
            else hi = mid;
        }
        var entry = entries[lo];
        var offset = Math.Clamp(characterIndex - entry.Start, 0, entry.Length);
        if (entry.ByteStarts is { } starts)
        {
            var index = Array.BinarySearch(starts, offset);
            offset = index >= 0 ? index : ~index - 1;
        }
        return new(entry.Ordinal, offset);
    }

    /// <summary>Returns null if the anchor record is not staged. Caller resolves filtered-out events.</summary>
    public int? Resolve(SessionTextPosition position)
    {
        var lo = 0;
        var hi = entries.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (entries[mid].Ordinal < position.RecordOrdinal) lo = mid + 1;
            else hi = mid;
        }
        if (lo == entries.Count || entries[lo].Ordinal != position.RecordOrdinal) return null;
        var entry = entries[lo];
        return entry.Start + (entry.ByteStarts is { } starts
            ? starts[Math.Clamp(position.Offset, 0, starts.Length - 1)]
            : Math.Clamp(position.Offset, 0, entry.Length));
    }
}
