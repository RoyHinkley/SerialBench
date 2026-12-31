using System.ComponentModel;
using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Owns channel operations on the application owner context, independently of presentation.</summary>
public sealed class TerminalController
{
    private readonly TerminalConfiguration configuration;
    private SessionJournalCapture? journal;
    private long lastFlush = Environment.TickCount64;
    public SessionWorkspace? Workspace => journal?.Workspace;
    public Exception? RecordingFailure => journal?.Failure;
    public bool Recording => journal is not null && journal.Failure is null;
    private SerialChannel? channel;
    public SerialChannel? Channel => channel;
    public bool ConnectionOperation { get; private set; }
    public event Action<SerialSignalState>? SignalsChanged;
    public TerminalController(TerminalConfiguration configuration)
    {
        this.configuration = configuration;
        configuration.PropertyChanged += ConfigurationPropertyChanged;
        configuration.Changed += Configuration_Changed;
    }
    private void ConfigurationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsTimingProperty(e.PropertyName)) ApplyTimingConfiguration();
        else if (IsProtocolProperty(e.PropertyName)) ApplyProtocolConfiguration();
    }
    public async Task ToggleConnectionAsync()
    {
        if (ConnectionOperation) return;
        if (channel?.ConnectionRequested != true)
        {
            if (journal is null || journal.Failure is not null) return;
            if (!configuration.TryCreateChannelConfiguration(out var cfg, out var error))
            {
                journal.EnqueueDiagnostic(error!, true); return;
            }
            journal.EnqueueDiagnostic($"Connection configuration: {configuration.Describe()}");
            if (channel is null)
            {
                channel = new SerialChannel(cfg!);
                channel.Trace += CaptureTrace;
                channel.Error += CaptureTrace;
                channel.SignalsChanged += ForwardSignals;
            }
            else
            {
                channel.PortSettings = cfg!.PortSettings;
                ApplyTimingConfiguration();
                channel.StageProtocolSettings(cfg.ProtocolSettings);
            }
        }
        var current = channel!;
        ConnectionOperation = true;
        try
        {
            if (current.ConnectionRequested) await Task.Run(current.Disconnect);
            else await Task.Run(current.Connect);
        }
        catch (Exception e) { journal?.EnqueueDiagnostic($"Connection operation failed: {e}", true); }
        finally { ConnectionOperation = false; }
    }
    public bool Send(byte[] bytes)
    {
        if (journal is null || journal.Failure is not null) return false;
        if (channel is null)
        {
            journal.EnqueueDiagnostic("Send rejected: no connection requested.", true);
            return false;
        }
        return channel.Command(bytes);
    }
    private void CaptureTrace(TraceRecord record) => journal?.Enqueue(record);
    private void ForwardSignals(SerialSignalState state) => SignalsChanged?.Invoke(state);

    private static bool IsTimingProperty(string? propertyName) => propertyName is
        nameof(TerminalConfiguration.MillisecondsBetweenMessages) or nameof(TerminalConfiguration.MillisecondsBetweenBytes) or
        nameof(TerminalConfiguration.MaximumMillisecondsSilenceInMessage);

    private void ApplyTimingConfiguration()
    {
        if (this.channel is not { } channel) return;
        channel.MillisecondsBetweenMessages = configuration.MillisecondsBetweenMessages;
        channel.MillisecondsBetweenBytes = configuration.MillisecondsBetweenBytes;
        channel.MaximumMillisecondsSilenceInMessage = configuration.MaximumMillisecondsSilenceInMessage;
    }

    private static bool IsProtocolProperty(string? propertyName) => propertyName is
        nameof(TerminalConfiguration.FrameLayout) or nameof(TerminalConfiguration.StartExpression) or
        nameof(TerminalConfiguration.EndExpression) or nameof(TerminalConfiguration.CheckKind) or
        nameof(TerminalConfiguration.CrcPolynomial) or nameof(TerminalConfiguration.CrcInitialValue) or
        nameof(TerminalConfiguration.CrcExpectedResidue) or nameof(TerminalConfiguration.CrcPostInvert) or
        nameof(TerminalConfiguration.CrcMsBitFirst) or nameof(TerminalConfiguration.CrcMsByteFirst) or
        nameof(TerminalConfiguration.SuppressCrcErrors);

    private void ApplyProtocolConfiguration()
    {
        if (this.channel is not { } channel) return;
        if (!configuration.TryCreateProtocolSettings(out var protocol, out var error))
        {
            journal?.EnqueueDiagnostic($"Protocol configuration not applied: {error}", true);
            return;
        }
        channel.StageProtocolSettings(protocol!);
    }

    private void Configuration_Changed(object? sender, ConfigurationChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalConfiguration.IncludeDetailedTransportEvents) or nameof(TerminalConfiguration.LogSignals)
            or nameof(TerminalConfiguration.DiagnosticWordWrap) or nameof(TerminalConfiguration.ReceivedDataFormat)) return;
        journal?.EnqueueDiagnostic($"Configuration changed: {e.PropertyName}: {FormatConfigurationValue(e.OldValue)} -> {FormatConfigurationValue(e.NewValue)}");
    }
    private static string FormatConfigurationValue(object? value) => value switch { null => "(null)", string text => $"\"{text}\"", bool b => b ? "true" : "false", _ => value.ToString() ?? "(null)" };

    public void NewJournal(string folder) =>
        OpenJournal(SessionWorkspace.CreateAutomaticPath(folder, DateTime.Now));

    public void OpenJournal(string path)
    {
        if (journal is null) journal = new SessionJournalCapture(path);
        else journal.Open(path);
    }

    public void DrainJournal()
    {
        if (journal is not { } capture) return;
        capture.Drain(512);
        var now = Environment.TickCount64;
        if (now - lastFlush >= 1000)
        {
            capture.Flush();
            lastFlush = now;
        }
    }

    public void RecordDiagnostic(string message, bool error = false) =>
        journal?.EnqueueDiagnostic(message, error);

    public async Task<bool> ShutdownAsync()
    {
        try { return await ShutdownChannelAsync(); }
        finally { journal?.Dispose(); }
    }

    private async Task<bool> ShutdownChannelAsync()
    {
        configuration.PropertyChanged -= ConfigurationPropertyChanged;
        configuration.Changed -= Configuration_Changed;
        if (channel is not { } current) return true;
        try
        {
            await Task.Run(current.Dispose).WaitAsync(TimeSpan.FromSeconds(8));
            await current.NotificationDeliveryCompleted.WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch (Exception ex)
        {
            journal?.EnqueueDiagnostic($"Channel shutdown/notification drain incomplete: {ex.Message}", true);
            return false;
        }
        finally
        {
            current.Trace -= CaptureTrace;
            current.Error -= CaptureTrace;
            current.SignalsChanged -= ForwardSignals;
        }
    }
}
