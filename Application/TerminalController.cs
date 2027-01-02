using System.ComponentModel;
using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Owns channel operations on the application owner context, independently of presentation.</summary>
public sealed class TerminalController
{
    private readonly TerminalConfiguration configuration;
    private readonly JournalWriter journal = new();
    public JournalReader? Journal => journal.Reader;
    public JournalState JournalState => journal.State;
    public event Action? JournalStateChanged
    {
        add => journal.StateChanged += value;
        remove => journal.StateChanged -= value;
    }
    public Exception? RecordingFailure => journal.State.Failure;
    public bool Recording => journal.State.Lifecycle == JournalLifecycle.Recording;
    private SerialChannel? channel;
    public SerialChannel? Channel => channel;
    public bool ConnectionOperation { get; private set; }
    public event Action<SerialSignalState>? SignalsChanged;
    public TerminalController(TerminalConfiguration configuration)
    {
        this.configuration = configuration;
        configuration.PropertyChanged += ConfigurationPropertyChanged;
        configuration.Changed += Configuration_Changed;
        configuration.PhysicalSettingsLocked = () => PhysicalSettingsLocked;
    }
    private void ConfigurationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (IsTimingProperty(e.PropertyName)) ApplyTimingConfiguration();
        else if (IsProtocolProperty(e.PropertyName)) ApplyProtocolConfiguration();
    }
    public Task<bool> ToggleConnectionAsync() =>
        channel?.ConnectionRequested == true ? DisconnectAsync() : ConnectAsync();

    /// <summary>Requests connection; the result is the channel operation result, not a guarantee of continuing availability.</summary>
    public async Task<bool> ConnectAsync()
    {
        if (ConnectionOperation) return false;
        if (channel?.ConnectionRequested == true) return true;
        ConnectionOperation = true;
        try
        {
            if (!configuration.TryCreateChannelConfiguration(out var cfg, out var error))
            {
                journal.EnqueueDiagnostic(error!, true);
                return false;
            }
            journal.EnqueueDiagnostic($"Connection configuration: {configuration.Describe()}");
            if (channel is null)
            {
                channel = new SerialChannel(cfg!);
                channel.Trace += CaptureTrace;
                channel.Error += CaptureTrace;
                channel.SignalsChanged += ForwardSignals;
                channel.DataReceived += ForwardReceived;
            }
            else
            {
                channel.PortSettings = cfg!.PortSettings;
                ApplyTimingConfiguration();
                channel.StageProtocolSettings(cfg.ProtocolSettings);
            }
            return await Task.Run(channel.Connect);
        }
        catch (Exception e) { journal.EnqueueDiagnostic($"Connection operation failed: {e}", true); return false; }
        finally { ConnectionOperation = false; }
    }

    public async Task<bool> DisconnectAsync()
    {
        if (ConnectionOperation) return false;
        if (channel?.ConnectionRequested != true) return true;
        ConnectionOperation = true;
        try { return await Task.Run(channel.Disconnect); }
        catch (Exception e) { journal.EnqueueDiagnostic($"Disconnection failed: {e}", true); return false; }
        finally { ConnectionOperation = false; }
    }

    public void ApplySetting(ConfigurationSetter.Setting setting) =>
        setting.Apply(configuration, PhysicalSettingsLocked);

    public bool PhysicalSettingsLocked => ConnectionOperation || channel?.ConnectionRequested == true;

    public event Action<ReceivedData>? DataReceived;
    private void ForwardReceived(ReceivedData data) => DataReceived?.Invoke(data);

    public Task<TransmissionResult> SendAsync(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (channel is null) throw new InvalidOperationException("No channel has been created.");
        return channel.CommandAsync(bytes);
    }

    public bool Send(byte[] bytes)
    {
        if (channel is null)
        {
            journal.EnqueueDiagnostic("Send rejected: no connection requested.", true);
            return false;
        }
        return channel.Command(bytes);
    }
    private volatile bool latestReceiveCheckFailed;
    /// <summary>Whether the most recent live receive candidate failed its check, including suppressed candidates.</summary>
    public bool LatestReceiveCheckFailed => latestReceiveCheckFailed;

    private void CaptureTrace(TraceRecord record)
    {
        if (record.Observation is ReceivedFrameTrace rx)
            latestReceiveCheckFailed = rx.Data.CheckValid == false;
        journal.Enqueue(record);
    }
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
            journal.EnqueueDiagnostic($"Protocol configuration not applied: {error}", true);
            return;
        }
        channel.StageProtocolSettings(protocol!);
    }

    private void Configuration_Changed(object? sender, ConfigurationChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TerminalConfiguration.IncludeDetailedTransportEvents) or nameof(TerminalConfiguration.LogSignals)
            or nameof(TerminalConfiguration.DiagnosticWordWrap) or nameof(TerminalConfiguration.ReceivedDataFormat)) return;
        journal.EnqueueDiagnostic($"Configuration changed: {e.PropertyName}: {FormatConfigurationValue(e.OldValue)} -> {FormatConfigurationValue(e.NewValue)}");
    }
    private static string FormatConfigurationValue(object? value) => value switch { null => "(null)", string text => $"\"{text}\"", bool b => b ? "true" : "false", _ => value.ToString() ?? "(null)" };

    public Task NewJournalAsync(string folder) =>
        OpenJournalAsync(SessionWorkspace.CreateAutomaticPath(folder, DateTime.Now));

    public Task OpenJournalAsync(string path, bool overwrite = false) => journal.OpenAsync(path, overwrite);
    public Task PublishJournalAsync() => journal.PublishAsync();

    public void RecordDiagnostic(string message, bool error = false) =>
        journal.EnqueueDiagnostic(message, error);

    public async Task<bool> ShutdownAsync(Action<string>? reportWaiting = null)
    {
        var channelComplete = await ShutdownChannelAsync();
        var stop = journal.StopAsync();
        if (await Task.WhenAny(stop, Task.Delay(1000)) != stop)
            reportWaiting?.Invoke("Waiting for journal publication and close...");
        try { await stop.WaitAsync(TimeSpan.FromSeconds(4)); }
        catch (TimeoutException) { return false; }
        return channelComplete && RecordingFailure is null;
    }

    private async Task<bool> ShutdownChannelAsync()
    {
        configuration.PropertyChanged -= ConfigurationPropertyChanged;
        configuration.Changed -= Configuration_Changed;
        configuration.PhysicalSettingsLocked = null;
        if (channel is not { } current) return true;
        try
        {
            await Task.Run(current.Dispose).WaitAsync(TimeSpan.FromSeconds(8));
            await current.NotificationDeliveryCompleted.WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch (Exception ex)
        {
            journal.EnqueueDiagnostic($"Channel shutdown/notification drain incomplete: {ex.Message}", true);
            return false;
        }
        finally
        {
            current.Trace -= CaptureTrace;
            current.Error -= CaptureTrace;
            current.SignalsChanged -= ForwardSignals;
            current.DataReceived -= ForwardReceived;
        }
    }
}
