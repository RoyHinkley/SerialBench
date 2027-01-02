using System.Text;
using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Identifies the physical record types stored in a SerialBench session file.</summary>
public enum SessionRecordType : byte { TxMessage = 1, RxMessage = 2, Diagnostic = 3 }

/// <summary>Describes the receive check result recorded with an Rx candidate.</summary>
public enum SessionCheckValidity : byte { Invalid = 0, Valid = 1, Ignore = 2 }

/// <summary>One immutable-by-convention snapshot of a journal observation.</summary>
public abstract record SessionRecord(SessionRecordType Type, DateTime TimestampUtc)
{
    public string EndpointName { get; init; } = string.Empty;
    public TraceFlags Flags { get; init; }
    public bool IsError { get; init; }
    public TraceCategory? Category { get; init; }
}

/// <summary>A transmitted frame decomposed into exact framing prefix, payload, and suffix.</summary>
public sealed record TxSessionRecord(DateTime TimestampUtc, byte[] Prefix, byte[] Payload, byte[] Suffix)
    : SessionRecord(SessionRecordType.TxMessage, TimestampUtc);

/// <summary>A recognized receive candidate, including candidates suppressed from application delivery.</summary>
public sealed record RxSessionRecord(DateTime TimestampUtc, SessionCheckValidity CheckValidity, byte[] Prefix, byte[] Payload, byte[] Suffix)
    : SessionRecord(SessionRecordType.RxMessage, TimestampUtc)
{
    public bool FramingValid { get; init; } = true;
    public bool Suppressed { get; init; }
    public byte[] CheckBytes { get; init; } = [];
    public int? ReceivedCheckCode { get; init; }
    public ushort? CalculatedResidue { get; init; }
    public ushort? ExpectedResidue { get; init; }
}

/// <summary>A diagnostic observation rendered as text, with its original classification and timestamp.</summary>
public sealed record DiagnosticSessionRecord(DateTime TimestampUtc, string Text)
    : SessionRecord(SessionRecordType.Diagnostic, TimestampUtc);

public enum JournalSequence { All, Ordinary, Detailed, Noisy, Received }

/// <summary>Single-owner append-only session store with a record-oriented in-memory pending tail.</summary>
/// <remarks>Version 1.0 is explicitly little-endian. Unsupported files are not modified. An obviously
/// incomplete final append is discarded; structural corruption is reported without modifying the file.
/// Flush writes the pending tail; reading a staged record does not require a disk flush.
/// After a write/flush failure no further record may be appended to this store.</remarks>
public sealed class SessionStore : IDisposable
{
    private static readonly byte[] Magic = "SBJ1"u8.ToArray();
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const byte MajorVersion = 1, MinorVersion = 0;
    private const int FileHeaderLength = 6;
    // Type, total length, UTC ticks, flags, severity, category (255 = application), endpoint length.
    private const int CommonRecordLength = 20;
    private const int TxFixedLength = CommonRecordLength + 12;
    // Three validity/suppression bytes, three optional Int32 values (-1 = absent),
    // check-byte length, and three segment lengths.
    private const int RxFixedLength = CommonRecordLength + 3 + 12 + 4 + 12;
    private const int PendingByteLimit = 1024 * 1024;
    private const byte NoCategory = 255;

    private readonly FileStream stream;
    private readonly BinaryReader reader;
    private readonly MemoryStream pending = new();
    private readonly BinaryReader pendingReader;
    private readonly BinaryWriter pendingWriter;
    private readonly List<long> eventOffsets = [];
    private readonly List<int> rxMessageEvents = [];
    // Three filtered projections; the unfiltered projection uses eventOffsets directly.
    private readonly List<int> ordinaryEvents = [], detailedEvents = [], noisyEvents = [];
    private long flushedEnd;
    private readonly object indexGate = new();
    private readonly object readGate = new();
    private FileStream? publishedStream;
    private BinaryReader? publishedReader;
    private readonly int[] publishedCounts = new int[5];
    private bool disposed, faulted;
    internal const string DiscontinuityPrefix = "JOURNAL DISCONTINUITY: ";
    internal bool HasDiscontinuity { get; private set; }
    private DateTime latestInvalidReceiveUtc, publishedInvalidReceiveUtc;
    internal DateTime LatestPublishedInvalidReceiveUtc { get { lock (indexGate) return publishedInvalidReceiveUtc; } }

    public IReadOnlyList<long> EventOffsets => eventOffsets;
    /// <summary>Event ordinals of recognized Rx candidates not suppressed from application delivery.</summary>
    public IReadOnlyList<int> RxMessageEvents => rxMessageEvents;
    public int EventCount => eventOffsets.Count;
    public int RxMessageCount => rxMessageEvents.Count;
    public bool IsFaulted => faulted;
    internal long PendingBytes => pending.Length;

    public SessionStore(string path, bool overwrite = false)
    {
        // Buffered reads make scanning large histories practical. Appends use explicit-offset
        // writes from our pending buffer, so Dispose cannot retry a failed buffered write.
        stream = new FileStream(path, overwrite ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 64 * 1024);
        reader = new BinaryReader(stream, Utf8, leaveOpen: true);
        pendingReader = new BinaryReader(pending, Utf8, leaveOpen: true);
        pendingWriter = new BinaryWriter(pending, Utf8, leaveOpen: true);
        try
        {
            if (stream.Length == 0)
            {
                stream.Write(Magic);
                stream.WriteByte(MajorVersion);
                stream.WriteByte(MinorVersion);
                stream.Flush();
            }
            else ReadFileHeader();
            ScanAndRecover();
            flushedEnd = stream.Length;
            publishedStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024);
            publishedReader = new BinaryReader(publishedStream, Utf8, leaveOpen: true);
            PublishIndexes();
        }
        catch
        {
            DisposeResources();
            throw;
        }
    }

    public int AppendTxMessage(DateTime timestampUtc, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> suffix) =>
        Append(new TxSessionRecord(timestampUtc, prefix.ToArray(), payload.ToArray(), suffix.ToArray()));

    public int AppendRxMessage(DateTime timestampUtc, SessionCheckValidity checkValidity, ReadOnlySpan<byte> prefix,
        ReadOnlySpan<byte> payload, ReadOnlySpan<byte> suffix) =>
        Append(new RxSessionRecord(timestampUtc, checkValidity, prefix.ToArray(), payload.ToArray(), suffix.ToArray()));

    public int AppendDiagnostic(DateTime timestampUtc, string text) => Append(new DiagnosticSessionRecord(timestampUtc, text));

    /// <summary>Encodes the supplied snapshot before exposing the event ordinal or index.</summary>
    public int Append(SessionRecord record)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted) throw new IOException("The session journal has a previous write failure; further appends are disabled.");
        ArgumentNullException.ThrowIfNull(record);
        ValidateTimestamp(record.TimestampUtc);
        ValidateMetadata(record.Flags, record.Category);
        var endpoint = Utf8.GetBytes(record.EndpointName);
        var textBytes = record is DiagnosticSessionRecord diagnostic ? Utf8.GetBytes(diagnostic.Text) : null;
        int recordLength = record switch
        {
            TxSessionRecord tx => checked(TxFixedLength + endpoint.Length + tx.Prefix.Length + tx.Payload.Length + tx.Suffix.Length),
            RxSessionRecord rx => checked(RxFixedLength + endpoint.Length + rx.Prefix.Length + rx.Payload.Length + rx.Suffix.Length + rx.CheckBytes.Length),
            DiagnosticSessionRecord => checked(CommonRecordLength + endpoint.Length + textBytes!.Length),
            _ => throw new ArgumentOutOfRangeException(nameof(record))
        };
        if (record.Type != (record switch { TxSessionRecord => SessionRecordType.TxMessage, RxSessionRecord => SessionRecordType.RxMessage, _ => SessionRecordType.Diagnostic }))
            throw new ArgumentException("Record type does not match its evidence.", nameof(record));
        if (record is RxSessionRecord candidate)
        {
            if (!IsValidCheckValidity(candidate.CheckValidity)) throw new ArgumentOutOfRangeException(nameof(record));
            if (candidate.ReceivedCheckCode is < 0) throw new ArgumentOutOfRangeException(nameof(record));
        }

        if (pending.Length > 0 && pending.Length + recordLength > PendingByteLimit) Flush();
        var start = pending.Length;
        pending.Position = start;
        try
        {
            pendingWriter.Write((byte)record.Type);
            pendingWriter.Write(recordLength);
            pendingWriter.Write(record.TimestampUtc.Ticks);
            pendingWriter.Write((byte)record.Flags);
            pendingWriter.Write(record.IsError);
            pendingWriter.Write(record.Category is { } category ? (byte)category : NoCategory);
            pendingWriter.Write(endpoint.Length);
            pendingWriter.Write(endpoint);
            switch (record)
            {
                case TxSessionRecord tx:
                    WriteSegments(tx.Prefix, tx.Payload, tx.Suffix);
                    break;
                case RxSessionRecord rx:
                    pendingWriter.Write((byte)rx.CheckValidity);
                    pendingWriter.Write(rx.FramingValid);
                    pendingWriter.Write(rx.Suppressed);
                    pendingWriter.Write(rx.ReceivedCheckCode ?? -1);
                    pendingWriter.Write(rx.CalculatedResidue is { } calculated ? (int)calculated : -1);
                    pendingWriter.Write(rx.ExpectedResidue is { } expected ? (int)expected : -1);
                    pendingWriter.Write(rx.CheckBytes.Length);
                    WriteSegments(rx.Prefix, rx.Payload, rx.Suffix);
                    pendingWriter.Write(rx.CheckBytes);
                    break;
                case DiagnosticSessionRecord:
                    pendingWriter.Write(textBytes!);
                    break;
            }
        }
        catch
        {
            pending.SetLength(start);
            pending.Position = start;
            faulted = true;
            throw;
        }

        var ordinal = eventOffsets.Count;
        Index(flushedEnd + start, record.Flags, record is RxSessionRecord { Suppressed: false });
        if (record is RxSessionRecord { CheckValidity: SessionCheckValidity.Invalid } invalid && invalid.TimestampUtc > latestInvalidReceiveUtc)
            latestInvalidReceiveUtc = invalid.TimestampUtc;
        if (record is DiagnosticSessionRecord diagnosticRecord && diagnosticRecord.IsError && diagnosticRecord.Text.StartsWith(DiscontinuityPrefix, StringComparison.Ordinal))
            HasDiscontinuity = true;
        if (pending.Length >= PendingByteLimit) Flush();
        return ordinal;
    }

    private void Index(long offset, TraceFlags flags, bool received)
    {
        lock (indexGate)
        {
            var ordinal = eventOffsets.Count;
            eventOffsets.Add(offset);
            if (received) rxMessageEvents.Add(ordinal);
            if (flags == TraceFlags.None) ordinaryEvents.Add(ordinal);
            if (flags == TraceFlags.None || (flags & TraceFlags.Detail) != 0) detailedEvents.Add(ordinal);
            if (flags == TraceFlags.None || (flags & TraceFlags.Noisy) != 0) noisyEvents.Add(ordinal);
        }
    }

    internal IReadOnlyList<int>? TraceIndex(bool includeDetail, bool includeNoisy) =>
        includeDetail && includeNoisy ? null : includeDetail ? detailedEvents : includeNoisy ? noisyEvents : ordinaryEvents;

    private void WriteSegments(byte[] prefix, byte[] payload, byte[] suffix)
    {
        pendingWriter.Write(prefix.Length);
        pendingWriter.Write(payload.Length);
        pendingWriter.Write(suffix.Length);
        pendingWriter.Write(prefix);
        pendingWriter.Write(payload);
        pendingWriter.Write(suffix);
    }

    public SessionRecord ReadEvent(int eventOrdinal)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if ((uint)eventOrdinal >= (uint)eventOffsets.Count) throw new ArgumentOutOfRangeException(nameof(eventOrdinal));
        var offset = eventOffsets[eventOrdinal];
        var input = offset >= flushedEnd ? pendingReader : reader;
        input.BaseStream.Position = offset >= flushedEnd ? offset - flushedEnd : offset;
        return Decode(input);
    }

    private static SessionRecord Decode(BinaryReader input)
    {
        var type = (SessionRecordType)input.ReadByte();
        var length = input.ReadInt32();
        var timestamp = new DateTime(input.ReadInt64(), DateTimeKind.Utc);
        var flags = (TraceFlags)input.ReadByte();
        var isError = input.ReadBoolean();
        var category = input.ReadByte();
        var endpointLength = input.ReadInt32();
        var endpoint = Utf8.GetString(ReadBytes(input, endpointLength));
        SessionRecord record = type switch
        {
            SessionRecordType.TxMessage => ReadTx(input, timestamp),
            SessionRecordType.RxMessage => ReadRx(input, timestamp),
            SessionRecordType.Diagnostic => new DiagnosticSessionRecord(timestamp,
                Utf8.GetString(ReadBytes(input, length - CommonRecordLength - endpointLength))),
            _ => throw new InvalidDataException("Invalid session record type.")
        };
        return record with { EndpointName = endpoint, Flags = flags, IsError = isError,
            Category = category == NoCategory ? null : (TraceCategory)category };
    }

    public RxSessionRecord ReadRxMessage(int rxMessageOrdinal)
    {
        if ((uint)rxMessageOrdinal >= (uint)rxMessageEvents.Count) throw new ArgumentOutOfRangeException(nameof(rxMessageOrdinal));
        return (RxSessionRecord)ReadEvent(rxMessageEvents[rxMessageOrdinal]);
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted) throw new IOException("The session journal has a previous write failure.");
        if (pending.Length == 0) return;
        try
        {
            RandomAccess.Write(stream.SafeFileHandle, pending.GetBuffer().AsSpan(0, checked((int)pending.Length)), flushedEnd);
            stream.Flush();
            flushedEnd += pending.Length;
            pending.SetLength(0);
            pending.Position = 0;
            PublishIndexes();
            // Do not retain an exceptional one-off huge frame's backing array indefinitely.
            if (pending.Capacity > PendingByteLimit * 2) pending.Capacity = PendingByteLimit;
        }
        catch { faulted = true; throw; }
    }

    public void FlushToDisk()
    {
        Flush();
        try { stream.Flush(flushToDisk: true); }
        catch { faulted = true; throw; }
    }


    private List<int>? SequenceIndex(JournalSequence sequence) => sequence switch
    {
        JournalSequence.All => null,
        JournalSequence.Ordinary => ordinaryEvents,
        JournalSequence.Detailed => detailedEvents,
        JournalSequence.Noisy => noisyEvents,
        JournalSequence.Received => rxMessageEvents,
        _ => throw new ArgumentOutOfRangeException(nameof(sequence))
    };

    private void PublishIndexes()
    {
        lock (indexGate)
        {
            publishedCounts[(int)JournalSequence.All] = eventOffsets.Count;
            publishedCounts[(int)JournalSequence.Ordinary] = ordinaryEvents.Count;
            publishedCounts[(int)JournalSequence.Detailed] = detailedEvents.Count;
            publishedCounts[(int)JournalSequence.Noisy] = noisyEvents.Count;
            publishedCounts[(int)JournalSequence.Received] = rxMessageEvents.Count;
            publishedInvalidReceiveUtc = latestInvalidReceiveUtc;
        }
    }

    public int GetPublishedCount(JournalSequence sequence)
    {
        lock (indexGate)
        {
            _ = SequenceIndex(sequence);
            return publishedCounts[(int)sequence];
        }
    }

    public int GetPublishedEventOrdinal(JournalSequence sequence, int ordinal)
    {
        lock (indexGate)
        {
            var index = SequenceIndex(sequence);
            if ((uint)ordinal >= (uint)publishedCounts[(int)sequence])
                throw new ArgumentOutOfRangeException(nameof(ordinal));
            return index is null ? ordinal : index[ordinal];
        }
    }

    public int FindPublishedOrdinal(JournalSequence sequence, int eventOrdinal)
    {
        lock (indexGate)
        {
            var index = SequenceIndex(sequence);
            int lo = 0, hi = publishedCounts[(int)sequence];
            if (index is null) return Math.Clamp(eventOrdinal, lo, hi);
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (index[mid] < eventOrdinal) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }

    public SessionRecord ReadPublished(JournalSequence sequence, int ordinal)
    {
        long offset;
        lock (indexGate)
            offset = eventOffsets[GetPublishedEventOrdinal(sequence, ordinal)];
        lock (readGate)
        {
            var input = publishedReader ?? throw new ObjectDisposedException(nameof(SessionStore));
            input.BaseStream.Position = offset;
            return Decode(input);
        }
    }

    public IEnumerable<SessionRecord> ReadPublishedRange(JournalSequence sequence, int start, int count)
    {
        int available = GetPublishedCount(sequence);
        if (start < 0 || start > available) throw new ArgumentOutOfRangeException(nameof(start));
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        return Enumerate(Math.Min(count, available - start));

        IEnumerable<SessionRecord> Enumerate(int length)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
            for (int i = 0; i < length; i++)
                yield return ReadPublished(sequence, start + i);
        }
    }

    private void ReadFileHeader()
    {
        if (stream.Length < FileHeaderLength) throw new InvalidDataException("Incomplete SerialBench session header.");
        stream.Position = 0;
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not a SerialBench session file.");
        var major = reader.ReadByte();
        var minor = reader.ReadByte();
        if (major != MajorVersion || minor > MinorVersion)
            throw new InvalidDataException($"Unsupported SerialBench session format {major}.{minor}; file left unchanged.");
    }

    private void ScanAndRecover()
    {
        var offset = (long)FileHeaderLength;
        var fileLength = stream.Length;
        while (offset < fileLength)
        {
            var remaining = fileLength - offset;
            if (remaining < CommonRecordLength) { TruncateIncompleteTail(offset); return; }
            stream.Position = offset;
            var type = (SessionRecordType)reader.ReadByte();
            if (!Enum.IsDefined(type)) ThrowCorrupt(offset, "invalid record type");
            var length = reader.ReadInt32();
            var minimum = MinimumLength(type);
            if (length < minimum) ThrowCorrupt(offset, "record length is smaller than its fixed fields");
            var ticks = reader.ReadInt64();
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) ThrowCorrupt(offset, "invalid UTC timestamp");
            var flags = (TraceFlags)reader.ReadByte();
            var severity = reader.ReadByte();
            var category = reader.ReadByte();
            int endpointLength = reader.ReadInt32();
            if (!ValidFlags(flags) || severity > 1 ||
                (category != NoCategory && !Enum.IsDefined((TraceCategory)category)) ||
                endpointLength < 0 || (long)minimum + endpointLength > length)
                ThrowCorrupt(offset, "invalid metadata");
            if ((long)minimum + endpointLength > remaining) { TruncateIncompleteTail(offset); return; }
            // Validate the fixed structure before deciding that a short final record is an interrupted
            // append rather than a corrupt length. Never allocate based on untrusted field lengths here.
            stream.Position += endpointLength;
            bool suppressed = false;
            if (type != SessionRecordType.Diagnostic)
            {
                var checkLength = 0;
                if (type == SessionRecordType.RxMessage)
                {
                    var validity = (SessionCheckValidity)reader.ReadByte();
                    var framing = reader.ReadByte();
                    var suppress = reader.ReadByte();
                    var received = reader.ReadInt32();
                    var calculated = reader.ReadInt32();
                    var expected = reader.ReadInt32();
                    checkLength = reader.ReadInt32();
                    if (!IsValidCheckValidity(validity) || framing > 1 || suppress > 1 || received < -1 ||
                        calculated is < -1 or > ushort.MaxValue || expected is < -1 or > ushort.MaxValue || checkLength < 0)
                        ThrowCorrupt(offset, "invalid receive evidence");
                    suppressed = suppress == 1;
                }
                var prefix = reader.ReadInt32();
                var payload = reader.ReadInt32();
                var suffix = reader.ReadInt32();
                if (prefix < 0 || payload < 0 || suffix < 0 ||
                    (long)minimum + endpointLength + prefix + payload + suffix + checkLength != length)
                    ThrowCorrupt(offset, "inconsistent segment lengths");
            }
            if (length > remaining) { TruncateIncompleteTail(offset); return; }
            if (type == SessionRecordType.Diagnostic && severity == 1 && length - CommonRecordLength - endpointLength >= DiscontinuityPrefix.Length)
            {
                var prefix = reader.ReadBytes(DiscontinuityPrefix.Length);
                if (prefix.AsSpan().SequenceEqual("JOURNAL DISCONTINUITY: "u8)) HasDiscontinuity = true;
            }
            Index(offset, flags, type == SessionRecordType.RxMessage && !suppressed);
            offset += length;
        }
    }

    private void TruncateIncompleteTail(long validEnd)
    {
        stream.SetLength(validEnd);
        stream.Position = validEnd;
    }

    private static int MinimumLength(SessionRecordType type) => type switch
    {
        SessionRecordType.TxMessage => TxFixedLength,
        SessionRecordType.RxMessage => RxFixedLength,
        SessionRecordType.Diagnostic => CommonRecordLength,
        _ => int.MaxValue,
    };

    private static void ThrowCorrupt(long offset, string reason) =>
        throw new InvalidDataException($"SerialBench session is corrupt at byte offset {offset}: {reason}.");

    private static (byte[] Prefix, byte[] Payload, byte[] Suffix) ReadSegments(BinaryReader input)
    {
        var prefix = input.ReadInt32();
        var payload = input.ReadInt32();
        var suffix = input.ReadInt32();
        return (ReadBytes(input, prefix), ReadBytes(input, payload), ReadBytes(input, suffix));
    }

    private static TxSessionRecord ReadTx(BinaryReader input, DateTime timestamp)
    {
        var segments = ReadSegments(input);
        return new TxSessionRecord(timestamp, segments.Prefix, segments.Payload, segments.Suffix);
    }

    private static RxSessionRecord ReadRx(BinaryReader input, DateTime timestamp)
    {
        var validity = (SessionCheckValidity)input.ReadByte();
        var framing = input.ReadBoolean();
        var suppressed = input.ReadBoolean();
        var received = input.ReadInt32();
        var calculated = input.ReadInt32();
        var expected = input.ReadInt32();
        var checkLength = input.ReadInt32();
        var segments = ReadSegments(input);
        return new RxSessionRecord(timestamp, validity, segments.Prefix, segments.Payload, segments.Suffix)
        {
            FramingValid = framing,
            Suppressed = suppressed,
            ReceivedCheckCode = received < 0 ? null : received,
            CalculatedResidue = calculated < 0 ? null : (ushort)calculated,
            ExpectedResidue = expected < 0 ? null : (ushort)expected,
            CheckBytes = ReadBytes(input, checkLength),
        };
    }

    private static byte[] ReadBytes(BinaryReader input, int count)
    {
        var bytes = input.ReadBytes(count);
        if (bytes.Length != count) throw new EndOfStreamException();
        return bytes;
    }

    private static void ValidateTimestamp(DateTime timestampUtc)
    {
        if (timestampUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Session timestamps must be UTC DateTime values.", nameof(timestampUtc));
    }

    private static bool ValidFlags(TraceFlags flags) => (flags & ~(TraceFlags.Detail | TraceFlags.Noisy)) == 0;
    private static void ValidateMetadata(TraceFlags flags, TraceCategory? category)
    {
        if (!ValidFlags(flags)) throw new ArgumentOutOfRangeException(nameof(flags));
        if (category is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(category));
    }
    private static bool IsValidCheckValidity(SessionCheckValidity value) =>
        value is SessionCheckValidity.Invalid or SessionCheckValidity.Valid or SessionCheckValidity.Ignore;

    public void Dispose()
    {
        if (disposed) return;
        try { if (!faulted) Flush(); }
        finally { disposed = true; DisposeResources(); }
    }

    private void DisposeResources()
    {
        lock (readGate)
        {
            publishedReader?.Dispose();
            publishedStream?.Dispose();
            publishedReader = null;
            publishedStream = null;
        }
        pendingWriter.Dispose();
        pendingReader.Dispose();
        pending.Dispose();
        reader.Dispose();
        stream.Dispose();
    }
}
