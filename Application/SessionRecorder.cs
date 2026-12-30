using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Maps the complementary channel diagnostic streams to one authoritative session sequence.</summary>
/// <remarks>Never parse diagnostic strings or reconstruct a frame from current protocol settings.
/// Record on the journal owner's context; neither store nor recorder is a concurrent collection.</remarks>
public sealed class SessionRecorder
{
    private readonly SessionStore store;

    public SessionRecorder(SessionStore store) => this.store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Raised after a complete record has been admitted to the store.</summary>
    public event Action<int, SessionRecord>? EventAppended;

    public int RecordTrace(TraceRecord trace) => Record(MapTrace(trace));

    internal static SessionRecord MapTrace(TraceRecord trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        SessionRecord record = trace.Observation switch
        {
            TransmittedFrameTrace tx => new TxSessionRecord(trace.TimestampUtc, tx.PrefixBytes.ToArray(), tx.PayloadBytes.ToArray(), tx.SuffixBytes.ToArray()),
            ReceivedFrameTrace rx => new RxSessionRecord(trace.TimestampUtc, rx.Data.CheckValid switch
            {
                false => SessionCheckValidity.Invalid,
                true => SessionCheckValidity.Valid,
                null => SessionCheckValidity.Ignore,
            }, rx.Data.PrefixBytes.ToArray(), rx.Data.PayloadBytes.ToArray(), rx.Data.SuffixBytes.ToArray())
            {
                FramingValid = rx.Data.FramingValid,
                Suppressed = rx.Suppressed,
                CheckBytes = rx.Data.CheckBytes.ToArray(),
                ReceivedCheckCode = rx.Data.ReceivedCheckCode,
                CalculatedResidue = rx.Data.CalculatedResidue,
                ExpectedResidue = rx.Data.ExpectedResidue,
            },
            // Non-frame observations retain their supplied human-readable diagnostic and metadata.
            // In particular, an invalid Rx candidate is not also recorded as diagnostic text.
            _ => new DiagnosticSessionRecord(trace.TimestampUtc, trace.ToString()),
        };
        return record with { EndpointName = trace.EndpointName, Flags = trace.Flags, IsError = trace.IsError, Category = trace.Category };
    }

    public int Record(SessionRecord record)
    {
        var ordinal = store.Append(record);
        EventAppended?.Invoke(ordinal, record);
        return ordinal;
    }

    public int RecordTx(DateTime timestampUtc, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> suffix) =>
        Record(new TxSessionRecord(timestampUtc, prefix.ToArray(), payload.ToArray(), suffix.ToArray()));

    public int RecordRx(DateTime timestampUtc, SessionCheckValidity checkValidity,
        ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> suffix) =>
        Record(new RxSessionRecord(timestampUtc, checkValidity, prefix.ToArray(), payload.ToArray(), suffix.ToArray()));

    public int RecordDiagnostic(DateTime timestampUtc, string text) => Record(new DiagnosticSessionRecord(timestampUtc, text));
}
