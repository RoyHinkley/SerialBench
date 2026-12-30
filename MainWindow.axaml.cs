using System.ComponentModel;
using System.IO.Ports;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using SerialBench.Application;
using SerialCommunications.Serial;

namespace SerialBench;

public sealed partial class MainWindow : Window
{
    private const string ApplicationTitle = "Serial Port Terminal";
    private readonly AppSettings settings = AppSettings.Load();
    private readonly TerminalConfiguration configuration = TerminalConfiguration.LoadLast();
    private readonly DispatcherTimer journalTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly List<string> commandHistory = [];
    private SessionJournalCapture? journal;
    private SerialChannel? channel;
    private bool connectionOperation, closing, allowClose;
    private long lastFlush = Environment.TickCount64;
    private int commandHistoryIndex;
    private DateTime lastSendUtc;

    public MainWindow()
    {
        DataContext = configuration; InitializeComponent();
        BaudBox.ItemsSource = new[] { 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200 };
        ParityBox.ItemsSource = Enum.GetValues<SerialParity>(); DataBitsBox.ItemsSource = new[] { 5, 6, 7, 8 }; StopBitsBox.ItemsSource = new[] { SerialStopBits.One, SerialStopBits.OnePointFive, SerialStopBits.Two };
        HandshakeBox.ItemsSource = Enum.GetValues<SerialHandshake>(); ReceivedFormatBox.ItemsSource = new[] { ReceivedDataFormat.Text, ReceivedDataFormat.Bytes };
        FrameLayoutBox.ItemsSource = Enum.GetValues<FrameLayout>(); CheckKindBox.ItemsSource = Enum.GetValues<MessageCheckKind>();
        configuration.PropertyChanged += Configuration_PropertyChanged;
        configuration.Changed += Configuration_Changed;
        RefreshPorts(); ApplyDiagnosticWordWrap(); UpdateSignalDisplay(null);
        NewJournal();
        UpdateConnectionState();
        journalTimer.Tick += (_, _) => DrainJournal();
        journalTimer.Start();
        Closing += MainWindow_Closing;
    }
    private void RefreshPorts_Click(object? sender, RoutedEventArgs eventArgs) => RefreshPorts();
    private void RefreshPorts() { var ports = SerialPort.GetPortNames().OrderBy(PortSortKey).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(); PortBox.ItemsSource = ports; if (string.IsNullOrWhiteSpace(configuration.PortName)) configuration.PortName = ports.FirstOrDefault(); }
    private static int PortSortKey(string p) => p.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(p.AsSpan(3), out var n) ? n : int.MaxValue;
    private async void Connect_Click(object? sender, RoutedEventArgs eventArgs)
    {
        if (closing || connectionOperation) return;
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
                channel.SignalsChanged += SignalsChanged;
            }
            else
            {
                channel.PortSettings = cfg!.PortSettings;
                ApplyTimingConfiguration();
                channel.StageProtocolSettings(cfg.ProtocolSettings);
            }
        }
        var current = channel!;
        connectionOperation = true;
        UpdateConnectionState();
        try
        {
            if (current.ConnectionRequested) await Task.Run(current.Disconnect);
            else await Task.Run(current.Connect);
        }
        catch (Exception e) { journal?.EnqueueDiagnostic($"Connection operation failed: {e}", true); }
        finally { connectionOperation = false; UpdateConnectionState(); }
    }

    // These callbacks are deliberately independent of the UI and file I/O.
    private void CaptureTrace(TraceRecord record) => journal?.Enqueue(record);
    private void NewJournal()
    {
        try { OpenJournal(SessionWorkspace.CreateAutomaticPath(settings.ResolvedLogFolder, DateTime.Now)); }
        catch (Exception e) { ShowJournalStatus($"Cannot create session: {e.Message}"); }
    }
    private void OpenJournal(string path)
    {
        if (journal is null) journal = new SessionJournalCapture(path);
        else journal.Open(path);
        journal.Workspace.Recorder.EventAppended -= JournalEventAppended;
        journal.Workspace.Recorder.EventAppended += JournalEventAppended;
        CheckFailure.IsVisible = false;
        LogFileBox.Text = journal.Workspace.Path;
        ApplyTraceFilter();
        ShowLatest(true);
        ShowLatest(false);
        ShowJournalStatus(null);
        UpdateConnectionState();
    }
    private void JournalEventAppended(int ordinal, SessionRecord record)
    {
        if (record is RxSessionRecord { CheckValidity: SessionCheckValidity.Invalid } rx && rx.TimestampUtc >= lastSendUtc)
            CheckFailure.IsVisible = true;
    }
    private void NewJournal_Click(object? sender, RoutedEventArgs e) { if (!closing) NewJournal(); }
    private async void OpenJournal_Click(object? sender, RoutedEventArgs e)
    {
        if (closing) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open SerialBench session",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("SerialBench sessions") { Patterns = ["*.sbss"] }]
            });
            if (!closing && files.Count != 0 && files[0].TryGetLocalPath() is { } path)
                OpenJournal(path);
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot open session: {ex.Message}"); }
    }
    private void ShowJournalStatus(string? message) =>
        JournalStatus.Text = message ?? string.Empty;

    private void DrainJournal()
    {
        UpdateConnectionState();
        if (journal is not { } capture) return;
        var workspace = capture.Workspace;
        var followReceived = AtTail(ReceivedBox, workspace.Received.EndOrdinal, workspace.Received.Count);
        var followTrace = AtTail(DiagnosticsBox, workspace.Trace.EndOrdinal, workspace.Trace.Count);
        var rxCount = workspace.Received.Count;
        var traceCount = workspace.Trace.Count;
        capture.Drain(512);
        var now = Environment.TickCount64;
        if (now - lastFlush >= 1000)
        {
            capture.Flush();
            lastFlush = now;
        }
        if (capture.Failure is { } failure)
            ShowJournalStatus($"Session recording FAILED: {failure.Message}. Create or open another session before continuing.");
        try
        {
            if (followReceived && rxCount != workspace.Received.Count) ShowLatest(true);
            if (followTrace && traceCount != workspace.Trace.Count) ShowLatest(false);
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot read session: {ex.Message}"); }
    }

    private static bool AtTail(TextBox box, int end, int count)
    {
        if (end != count) return false;
        if (string.IsNullOrEmpty(box.Text)) return true;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        return scroll is null || scroll.Viewport.Height <= 0
            ? box.CaretIndex == box.Text.Length
            : scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1;
    }
    private void ShowLatest(bool received)
    {
        if (journal is not { } current) return;
        if (received) current.Workspace.Received.ShowTail(20);
        else current.Workspace.Trace.ShowTail(20);
        RenderWindow(received, true);
    }
    private void RenderWindow(bool received, bool end)
    {
        if (journal is not { } current) return;
        var box = received ? ReceivedBox : DiagnosticsBox;
        box.Text = received ? current.Workspace.Received.Render(configuration.ReceivedDataFormat) : current.Workspace.Trace.Render();
        box.CaretIndex = end ? box.Text?.Length ?? 0 : 0;
    }
    // Explicit staging controls are provisional; local TextBox scrolling remains pixel-oriented.
    private void Browse(bool received, int direction)
    {
        if (journal is not { } current) return;
        try
        {
            if (direction == 0) { ShowLatest(received); return; }
            var workspace = current.Workspace;
            var start = received ? workspace.Received.StartOrdinal : workspace.Trace.StartOrdinal;
            var end = received ? workspace.Received.EndOrdinal : workspace.Trace.EndOrdinal;
            var count = received ? workspace.Received.Count : workspace.Trace.Count;
            if (count == 0 || (direction < 0 ? start == 0 : end == count)) return;
            var target = direction < 0 ? start - 1 : end;
            if (received) workspace.Received.EnsureVisibleRange(target, target);
            else workspace.Trace.EnsureVisibleRange(target, target);
            RenderWindow(received, direction > 0);
        }
        catch (Exception e) { ShowJournalStatus($"Cannot read session: {e.Message}"); }
    }
    private void OlderReceived_Click(object? sender, RoutedEventArgs e) => Browse(true, -1);
    private void NewerReceived_Click(object? sender, RoutedEventArgs e) => Browse(true, 1);
    private void LatestReceived_Click(object? sender, RoutedEventArgs e) => Browse(true, 0);
    private void OlderTrace_Click(object? sender, RoutedEventArgs e) => Browse(false, -1);
    private void NewerTrace_Click(object? sender, RoutedEventArgs e) => Browse(false, 1);
    private void LatestTrace_Click(object? sender, RoutedEventArgs e) => Browse(false, 0);
    private void ApplyTraceFilter()
    {
        if (journal is not { } current) return;
        current.Workspace.Trace.SetFilter(configuration.IncludeDetailedTransportEvents, configuration.LogSignals);
        ShowLatest(false);
    }
    private void Send_Click(object? sender, RoutedEventArgs e) => SendCommand();
    private void CommandBox_KeyDown(object? sender, KeyEventArgs e) { switch (e.Key) { case Key.Enter: e.Handled = true; SendCommand(); break; case Key.Up: e.Handled = RecallCommand(-1); break; case Key.Down: e.Handled = RecallCommand(1); break; } }
    private bool RecallCommand(int direction) { if (commandHistory.Count == 0) return false; commandHistoryIndex = Math.Clamp(commandHistoryIndex + direction, 0, commandHistory.Count); CommandBox.Text = commandHistoryIndex == commandHistory.Count ? string.Empty : commandHistory[commandHistoryIndex]; CommandBox.CaretIndex = CommandBox.Text?.Length ?? 0; return true; }
    private void SendCommand()
    {
        if (closing || journal is null || journal.Failure is not null) return;
        var expression = CommandBox.Text ?? string.Empty;
        if (expression.Length == 0) return;
        if (!ByteExpression.TryParse(expression, out var bytes, out var parseError))
        { journal.EnqueueDiagnostic($"Send rejected: {parseError}", true); return; }
        if (channel is null) { journal.EnqueueDiagnostic("Send rejected: no connection requested.", true); return; }
        lastSendUtc = DateTime.UtcNow;
        CheckFailure.IsVisible = false;
        if (channel.Command(bytes))
        {
            commandHistory.Add(expression);
            if (commandHistory.Count > 100) commandHistory.RemoveAt(0);
            commandHistoryIndex = commandHistory.Count; CommandBox.SelectAll();
        }
    }
    private void SignalsChanged(SerialSignalState state) => Dispatcher.UIThread.Post(() => { if (!closing && channel?.Ready == true) UpdateSignalDisplay(state); });
    private void UpdateSignalDisplay(SerialSignalState? state)
    {
        var unknown = new SolidColorBrush(Color.Parse("#707070"));
        var inactive = new SolidColorBrush(Color.Parse("#303030"));
        var active = new SolidColorBrush(Color.Parse("#36B24A"));
        static void SetLed(Ellipse led, bool value, IBrush activeBrush, IBrush inactiveBrush) => led.Fill = value ? activeBrush : inactiveBrush;
        if (state is not { } s)
        {
            RtsSignal.Fill = CtsSignal.Fill = DtrSignal.Fill = DsrSignal.Fill = DcdSignal.Fill = RiSignal.Fill = unknown;
            return;
        }
        if (s.Rts is { } rts) SetLed(RtsSignal, rts, active, inactive);
        else RtsSignal.Fill = unknown;
        SetLed(CtsSignal, s.Cts, active, inactive); SetLed(DtrSignal, s.Dtr, active, inactive);
        SetLed(DsrSignal, s.Dsr, active, inactive); SetLed(DcdSignal, s.Dcd, active, inactive); SetLed(RiSignal, s.Ring, active, inactive);
    }
    private void Configuration_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TerminalConfiguration.DiagnosticWordWrap)) Dispatcher.UIThread.Post(ApplyDiagnosticWordWrap);
        else if (e.PropertyName is nameof(TerminalConfiguration.IncludeDetailedTransportEvents) or nameof(TerminalConfiguration.LogSignals)) ApplyTraceFilter();
        else if (IsTimingProperty(e.PropertyName)) ApplyTimingConfiguration();
        else if (IsProtocolProperty(e.PropertyName)) ApplyProtocolConfiguration();
        else if (e.PropertyName == nameof(TerminalConfiguration.ReceivedDataFormat))
        {
            if (journal is { } current)
                RenderWindow(true, AtTail(ReceivedBox, current.Workspace.Received.EndOrdinal, current.Workspace.Received.Count));
        }
    }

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
    private void ApplyDiagnosticWordWrap() { DiagnosticsBox.TextWrapping = configuration.DiagnosticWordWrap ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap; DiagnosticsBox.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, configuration.DiagnosticWordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto); }
    private void UpdateConnectionState()
    {
        var ready = channel?.Ready == true;
        var requested = channel?.ConnectionRequested == true;
        var portName = channel?.PortSettings.PortName;
        var locked = requested || connectionOperation || closing;
        var recording = journal is not null && journal.Failure is null;
        ConnectionStatus.Text = closing ? "Closing" : ready ? $"Connected: {portName}" :
            requested ? $"{channel!.ConnectionState}: {portName}" : "Disconnected";
        Title = ready && !string.IsNullOrWhiteSpace(portName) ? $"{portName} - {ApplicationTitle}" : ApplicationTitle;
        ConnectButton.Content = requested ? "Disconnect" : "Connect";
        ConnectButton.IsEnabled = !closing && !connectionOperation && (requested || recording);
        SendButton.IsEnabled = !closing && ready && recording;
        PortBox.IsEnabled = BaudBox.IsEnabled = ParityBox.IsEnabled = DataBitsBox.IsEnabled = StopBitsBox.IsEnabled =
            HandshakeBox.IsEnabled = RtsBox.IsEnabled = DtrBox.IsEnabled = RefreshPortsButton.IsEnabled = !locked;
        if (!ready) UpdateSignalDisplay(null);
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closing || connectionOperation) return;
        closing = true; journalTimer.Stop(); UpdateConnectionState();
        configuration.PropertyChanged -= Configuration_PropertyChanged;
        configuration.Changed -= Configuration_Changed;
        var incomplete = false;
        if (channel is { } current)
        {
            try
            {
                await Task.Run(current.Dispose).WaitAsync(TimeSpan.FromSeconds(8));
                await current.NotificationDeliveryCompleted.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                incomplete = true;
                journal?.EnqueueDiagnostic($"Channel shutdown/notification drain incomplete: {ex.Message}", true);
            }
            finally
            {
                current.Trace -= CaptureTrace;
                current.Error -= CaptureTrace;
                current.SignalsChanged -= SignalsChanged;
            }
        }
        journal?.Dispose();
        try { configuration.SaveLast(); } catch { }
        allowClose = true;
        if (incomplete || journal?.Failure is not null)
        {
            ShowJournalStatus($"Shutdown may have left an incomplete journal: {journal?.Failure?.Message ?? "notification drain timed out"}. Close again to exit.");
            return;
        }
        Close();
    }
}
