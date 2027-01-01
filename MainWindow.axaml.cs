using System.ComponentModel;
using System.IO.Ports;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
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
    private readonly TerminalController controller;
    private readonly ScriptExecutor scriptExecutor;
    private CancellationTokenSource? scriptCancellation;
    private Task<ScriptResult>? scriptRun;
    private bool scriptSelecting;
    private bool ScriptActive => scriptCancellation is not null;
    private SerialChannel? channel => controller.Channel;
    private bool connectionOperation, closing, allowClose, journalSwitching;
    private JournalReader? journalReader;
    private ReceivedSessionProjection? receivedProjection;
    private TraceSessionProjection? traceProjection;
    private int observedRxCount, observedTraceCount;
    private bool receivedWasHidden, traceWasHidden;
    private SessionViewport? receivedLastViewport, traceLastViewport;
    private ViewAnchor? receivedLastAnchor, traceLastAnchor;
    private int? traceAnchor;
    private ViewAnchor? filterOriginalAnchor, filterDisplayedAnchor;
    private SessionTextMap? receivedMap, traceMap;
    private readonly record struct ViewAnchor(SessionTextPosition Position, double VerticalDisplacement);
    private int commandHistoryIndex;

    public MainWindow()
    {
        controller = new TerminalController(configuration);
        scriptExecutor = new ScriptExecutor(controller);
        controller.SignalsChanged += SignalsChanged;
        DataContext = configuration; InitializeComponent();
        BaudBox.ItemsSource = new[] { 1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200 };
        ParityBox.ItemsSource = Enum.GetValues<SerialParity>(); DataBitsBox.ItemsSource = new[] { 5, 6, 7, 8 }; StopBitsBox.ItemsSource = new[] { SerialStopBits.One, SerialStopBits.OnePointFive, SerialStopBits.Two };
        HandshakeBox.ItemsSource = Enum.GetValues<SerialHandshake>(); ReceivedFormatBox.ItemsSource = new[] { ReceivedDataFormat.Text, ReceivedDataFormat.Bytes };
        FrameLayoutBox.ItemsSource = Enum.GetValues<FrameLayout>(); CheckKindBox.ItemsSource = Enum.GetValues<MessageCheckKind>();
        configuration.PropertyChanged += Configuration_PropertyChanged;
        RefreshPorts(); ApplyDiagnosticWordWrap(); UpdateSignalDisplay(null);
        _ = NewJournalAsync();
        UpdateConnectionState();
        journalTimer.Tick += (_, _) => RefreshPublishedJournal();
        journalTimer.Start();
        Closing += MainWindow_Closing;
    }
    private void RefreshPorts_Click(object? sender, RoutedEventArgs eventArgs) => RefreshPorts();
    private void RefreshPorts() { var ports = SerialPort.GetPortNames().OrderBy(PortSortKey).ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(); PortBox.ItemsSource = ports; if (string.IsNullOrWhiteSpace(configuration.PortName)) configuration.PortName = ports.FirstOrDefault(); }
    private static int PortSortKey(string p) => p.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(p.AsSpan(3), out var n) ? n : int.MaxValue;
    private async void Connect_Click(object? sender, RoutedEventArgs eventArgs)
    {
        if (closing || ScriptActive || connectionOperation || (journalSwitching && journalReader is null)) return;
        connectionOperation = true;
        UpdateConnectionState();
        try { await controller.ToggleConnectionAsync(); }
        finally { connectionOperation = false; UpdateConnectionState(); }
    }

    private async Task NewJournalAsync()
    {
        if (closing || ScriptActive || journalSwitching) return;
        journalSwitching = true;
        try { await controller.NewJournalAsync(settings.ResolvedLogFolder); if (!closing) RefreshJournalPresentation(); }
        catch (Exception e) { ShowJournalStatus($"Cannot create session: {e.Message}"); }
        finally { journalSwitching = false; UpdateConnectionState(); }
    }

    private async Task OpenJournalAsync(string path)
    {
        if (closing || ScriptActive || journalSwitching) return;
        journalSwitching = true;
        try { await controller.OpenJournalAsync(path); if (!closing) RefreshJournalPresentation(); }
        finally { journalSwitching = false; UpdateConnectionState(); }
    }

    private void RefreshJournalPresentation()
    {
        journalReader = controller.Journal!;
        receivedProjection = new ReceivedSessionProjection(journalReader);
        traceProjection = new TraceSessionProjection(journalReader);
        traceAnchor = null;
        receivedLastViewport = traceLastViewport = null;
        receivedLastAnchor = traceLastAnchor = null;
        receivedWasHidden = traceWasHidden = true;
        filterOriginalAnchor = filterDisplayedAnchor = null;
        LogFileBox.Text = journalReader.Path;
        traceProjection.SetFilter(configuration.IncludeDetailedTransportEvents, configuration.LogSignals);
        ShowLatest(true);
        ShowLatest(false);
        observedRxCount = receivedProjection.EndOrdinal;
        observedTraceCount = traceProjection.EndOrdinal;
        ShowJournalStatus(null);
        UpdateConnectionState();
    }
    private async void NewJournal_Click(object? sender, RoutedEventArgs e) => await NewJournalAsync();
    private async void OpenJournal_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open SerialBench session",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("SerialBench sessions") { Patterns = ["*.sbss"] }]
            });
            if (!closing && !ScriptActive && files.Count != 0 && files[0].TryGetLocalPath() is { } path)
                await OpenJournalAsync(path);
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot open session: {ex.Message}"); }
    }
    private void ShowJournalStatus(string? message) =>
        JournalStatus.Text = message ?? string.Empty;

    private void RefreshPublishedJournal()
    {
        UpdateConnectionState();
        CheckFailure.IsVisible = controller.LatestReceiveCheckFailed;
        if (journalSwitching) return;
        try
        {
            if (controller.Journal is { } active && !ReferenceEquals(active, journalReader))
                RefreshJournalPresentation();
            var state = controller.JournalState;
            if (state.Failure is { } failure)
                ShowJournalStatus($"Session recording FAILED: {failure.Message}. Select another session to resume recording.");
            else if (!state.Complete)
                ShowJournalStatus($"Session recording incomplete. Discarded observations since startup: {state.DroppedCount}.");
            if (journalReader is null || receivedProjection is null || traceProjection is null) return;
            var rxCount = receivedProjection.Count;
            var traceCount = traceProjection.Count;
            if (RefreshViewport(true, observedRxCount, rxCount)) observedRxCount = rxCount;
            if (RefreshViewport(false, observedTraceCount, traceCount)) observedTraceCount = traceCount;
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot read session: {ex.Message}"); }
    }

    private bool RefreshViewport(bool received, int previousCount, int count)
    {
        var box = received ? ReceivedBox : DiagnosticsBox;
        var end = received ? receivedProjection!.EndOrdinal : traceProjection!.EndOrdinal;
        ref bool wasHidden = ref (received ? ref receivedWasHidden : ref traceWasHidden);
        ref SessionViewport? lastViewport = ref (received ? ref receivedLastViewport : ref traceLastViewport);
        ref ViewAnchor? lastAnchor = ref (received ? ref receivedLastAnchor : ref traceLastAnchor);
        var current = box.IsEffectivelyVisible && TopLevel.GetTopLevel(box) is not null
            ? GetViewport(box, end, previousCount) : null;
        if (current is null)
        {
            wasHidden = true;
            return false;
        }
        var geometry = wasHidden ? lastViewport ?? current : current;
        var arrivalAnchor = wasHidden ? lastAnchor : CaptureAnchor(received);
        if (count != previousCount || wasHidden || geometry.Value.State != lastViewport?.State)
            DebugViewport(received, $"before: count={previousCount}->{count}, stagedEnd={end}, hidden={wasHidden}, decision={geometry.Value.State}", geometry);
        if (wasHidden)
        {
            wasHidden = false;
            if (lastViewport is null || geometry.Value.State == SessionViewportState.TailAligned)
            {
                ShowLatest(received);
                previousCount = count;
            }
            else if (arrivalAnchor is { } saved)
            {
                RestoreAnchor(received, saved);
                box.UpdateLayout();
            }
        }
        if (count != previousCount && geometry.Value.State != SessionViewportState.Historical)
        {
            if (geometry.Value.State == SessionViewportState.TailVisible &&
                previousCount > 0 && count - previousCount < SessionPresentationLimits.FetchRecords && arrivalAnchor is { } anchor)
            {
                // Retain the old visible range when adding records, then consume spare space.
                if (received) receivedProjection!.EnsureVisibleRange(
                    Math.Max(receivedProjection.StartOrdinal, anchor.Position.RecordOrdinal), count - 1);
                else traceProjection!.EnsureVisibleRange(
                    Math.Max(traceProjection.StartOrdinal, traceProjection.FindOrdinal(anchor.Position.RecordOrdinal)), count - 1);
                RenderWindow(received, false, anchor, followVisibleTail: true);
            }
            else ShowLatest(received);
        }
        else if (geometry.Value.State == SessionViewportState.Historical)
            MaintainVisibleWindow(received);
        UpdateTrailingSpace(received);
        var result = GetViewport(box, received ? receivedProjection!.EndOrdinal : traceProjection!.EndOrdinal, count);
        if (count != previousCount || result?.State != geometry.Value.State)
            DebugViewport(received, "after refresh", result);
        lastViewport = result;
        lastAnchor = CaptureAnchor(received);
        return true;
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void DebugViewport(bool received, string phase, SessionViewport? geometry)
    {
        var box = received ? ReceivedBox : DiagnosticsBox;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        var end = received ? receivedProjection!.EndOrdinal : traceProjection!.EndOrdinal;
        var count = received ? receivedProjection!.Count : traceProjection!.Count;
        var actual = GetViewport(box, end, count);
        System.Diagnostics.Debug.WriteLine(
            $"[Viewport {(received ? "RX" : "Trace")}] {phase}: " +
            $"offset={scroll?.Offset.Y:F3}, height={scroll?.Viewport.Height:F3}, extent={scroll?.Extent.Height:F3}, " +
            $"origin={(scroll is null ? null : presenter?.TranslatePoint(new Point(0, 0), scroll)?.Y):F3}, " +
            $"tail={actual?.TailEnd:F3}, actual={actual?.State}, decisionTail={geometry?.TailEnd:F3}, decisionHeight={geometry?.Height:F3}");
    }

    private static SessionViewport? GetViewport(TextBox box, int end, int count)
    {
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (scroll is null || presenter is null || scroll.Viewport.Height <= 0) return null;
        var origin = presenter.TranslatePoint(new Point(0, 0), scroll);
        if (origin is null) return null;
        double? tail = count == 0 ? null : end < count ? double.PositiveInfinity :
            origin.Value.Y + presenter.TextLayout.Height;
        return new SessionViewport(0, scroll.Viewport.Height, tail);
    }

    private void UpdateTrailingSpace(bool received)
    {
        var box = received ? ReceivedBox : DiagnosticsBox;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (scroll is null || presenter is null || scroll.Viewport.Height <= 0) return;
        var count = received ? receivedProjection!.Count : traceProjection!.Count;
        var end = received ? receivedProjection!.EndOrdinal : traceProjection!.EndOrdinal;
        var margin = new Thickness(0, 0, 0, count > 0 && end == count ? scroll.Viewport.Height : 0);
        if (presenter.Margin != margin)
        {
            presenter.Margin = margin;
            box.UpdateLayout();
        }
    }

    private void MaintainVisibleWindow(bool received)
    {
        if (receivedProjection is null || traceProjection is null) return;
        var box = received ? ReceivedBox : DiagnosticsBox;
        var map = received ? receivedMap : traceMap;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (map is null || scroll is null || presenter is null ||
            !box.IsVisible || scroll.Viewport.Height <= 0) return;
        var origin = presenter.TranslatePoint(new Point(0, 0), scroll);
        if (origin is null) return;
        var layout = presenter.TextLayout;
        var top = Math.Max(0, -origin.Value.Y);
        var bottom = Math.Max(top, scroll.Viewport.Height - origin.Value.Y - 0.01);
        var firstIndex = Math.Clamp(layout.HitTestPoint(new Point(0, top)).TextPosition, 0, map.Text.Length);
        var lastIndex = Math.Clamp(layout.HitTestPoint(new Point(0, bottom)).TextPosition, 0, map.Text.Length);
        if (map.Capture(firstIndex) is not { } first || map.Capture(lastIndex) is not { } last) return;
        var start = received ? receivedProjection.StartOrdinal : traceProjection.StartOrdinal;
        var end = received ? receivedProjection.EndOrdinal : traceProjection.EndOrdinal;
        var firstOrdinal = received ? first.RecordOrdinal : traceProjection.FindOrdinal(first.RecordOrdinal);
        var lastOrdinal = received ? last.RecordOrdinal : traceProjection.FindOrdinal(last.RecordOrdinal);
        if (firstOrdinal < start || lastOrdinal >= end || lastOrdinal < firstOrdinal) return;
        var anchor = new ViewAnchor(first, origin.Value.Y + layout.HitTestTextPosition(firstIndex).Y);
        if (received) receivedProjection.EnsureVisibleRange(firstOrdinal, lastOrdinal);
        else traceProjection.EnsureVisibleRange(firstOrdinal, lastOrdinal);
        var newStart = received ? receivedProjection.StartOrdinal : traceProjection.StartOrdinal;
        var newEnd = received ? receivedProjection.EndOrdinal : traceProjection.EndOrdinal;
        if (start == newStart && end == newEnd) return;
        RenderWindow(received, false, anchor);
    }

    private static bool AtTail(TextBox box, int end, int count)
    {
        if (GetViewport(box, end, count) is { } geometry)
            return geometry.State != SessionViewportState.Historical;
        if (end < count) return false;
        if (string.IsNullOrEmpty(box.Text)) return true;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        return scroll is null || scroll.Viewport.Height <= 0
            ? box.CaretIndex == box.Text.Length
            : scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1;
    }
    private void ShowLatest(bool received)
    {
        if (receivedProjection is null || traceProjection is null) return;
        if (received) receivedProjection.ShowTail(20);
        else { traceProjection.ShowTail(20); traceAnchor = null; filterOriginalAnchor = filterDisplayedAnchor = null; }
        RenderWindow(received, true);
    }
    private ViewAnchor? CaptureAnchor(bool received)
    {
        var box = received ? ReceivedBox : DiagnosticsBox;
        var map = received ? receivedMap : traceMap;
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (map is null || scroll is null || presenter is null || scroll.Viewport.Height <= 0) return null;
        var origin = presenter.TranslatePoint(new Point(0, 0), scroll);
        if (origin is null) return null;
        var layout = presenter.TextLayout;
        var hit = layout.HitTestPoint(new Point(0, Math.Max(0, -origin.Value.Y)));
        var index = Math.Clamp(hit.TextPosition, 0, map.Text.Length);
        // Prefer the first complete rendered line over a clipped preceding line.
        var line = layout.HitTestTextPosition(index);
        if (origin.Value.Y + line.Y < -SessionViewport.LayoutTolerance &&
            origin.Value.Y + line.Bottom + line.Height <= scroll.Viewport.Height)
        {
            var next = layout.HitTestPoint(new Point(0, line.Bottom + line.Height / 2));
            index = Math.Clamp(next.TextPosition, 0, map.Text.Length);
        }
        var position = map.Capture(index);
        return position is null ? null : new ViewAnchor(position.Value,
            origin.Value.Y + layout.HitTestTextPosition(index).Y);
    }

    private void RestoreAnchor(bool received, ViewAnchor anchor)
    {
        var box = received ? ReceivedBox : DiagnosticsBox;
        var map = received ? receivedMap : traceMap;
        if (map?.Resolve(anchor.Position) is not int index) return;
        box.UpdateLayout();
        var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (scroll is null || presenter is null || scroll.Viewport.Height <= 0) return;
        var origin = presenter.TranslatePoint(new Point(0, 0), scroll);
        if (origin is null) return;
        var delta = origin.Value.Y + presenter.TextLayout.HitTestTextPosition(index).Y - anchor.VerticalDisplacement;
        var requested = scroll.Offset.Y + delta;
        var maximum = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        var clamped = Math.Clamp(requested, 0, maximum);
        scroll.Offset = new Vector(scroll.Offset.X, clamped);
    }

    private void RenderWindow(bool received, bool end, ViewAnchor? anchor = null, bool followVisibleTail = false)
    {
        if (receivedProjection is null || traceProjection is null) return;
        var box = received ? ReceivedBox : DiagnosticsBox;
        var map = received
            ? SessionTextMap.Received(receivedProjection.StartOrdinal, receivedProjection.Records, configuration.ReceivedDataFormat)
            : SessionTextMap.Trace(traceProjection.StartOrdinal, traceProjection.Records, traceProjection.EventOrdinal);
        if (received) receivedMap = map; else traceMap = map;
        // Explicit navigation still uses the normal caret-driven scrolling behavior.
        var presenter = (anchor.HasValue || end)
            ? box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()
            : null;
        void SuppressBringIntoView(object? sender, RequestBringIntoViewEventArgs args) =>
            args.Handled = true;

        presenter?.AddHandler(Control.RequestBringIntoViewEvent, SuppressBringIntoView);
        try
        {
            box.Text = map.Text;
            box.CaretIndex = end ? map.Text.Length : 0;
            box.UpdateLayout();
            UpdateTrailingSpace(received);
            if (anchor is { } saved)
            {
                RestoreAnchor(received, saved);
                box.UpdateLayout();
            }
            if (end || followVisibleTail)
            {
                var scroll = box.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                var textPresenter = box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
                if (scroll is not null && textPresenter is not null &&
                    textPresenter.TranslatePoint(new Point(0, 0), scroll) is { } origin)
                {
                    // The Fluent TextBox places the presenter at the content origin.
                    // Round upward to a physical pixel so layout rounding cannot clip the tail.
                    var scale = TopLevel.GetTopLevel(box)?.RenderScaling ?? 1.0;
                    var target = Math.Ceiling((textPresenter.TextLayout.Height - scroll.Viewport.Height) * scale) / scale;
                    var requested = Math.Max(end ? 0 : scroll.Offset.Y, target);
                    DebugViewport(received, $"align: end={end}, followVisibleTail={followVisibleTail}, origin={origin.Y:F3}, textHeight={textPresenter.TextLayout.Height:F3}, requested={requested:F3}", null);
                    scroll.Offset = new Vector(scroll.Offset.X, requested);
                    box.UpdateLayout();
                    DebugViewport(received, "after offset assignment and layout", null);
                }
            }
        }
        finally
        {
            // Consume pending automatic caret requests posted at AfterRender priority.
            // Restoration itself is synchronous, so no intermediate viewport is rendered.
            if (presenter is not null)
                Dispatcher.UIThread.Post(() =>
                    presenter.RemoveHandler(Control.RequestBringIntoViewEvent, SuppressBringIntoView),
                    DispatcherPriority.Background);
        }
    }
    // Explicit staging controls are provisional; local TextBox scrolling remains pixel-oriented.
    private void Browse(bool received, int direction)
    {
        if (closing || journalSwitching || receivedProjection is null || traceProjection is null) return;
        try
        {
            if (direction == 0) { ShowLatest(received); return; }
            var start = received ? receivedProjection.StartOrdinal : traceProjection.StartOrdinal;
            var end = received ? receivedProjection.EndOrdinal : traceProjection.EndOrdinal;
            var count = received ? receivedProjection.Count : traceProjection.Count;
            if (count == 0 || (direction < 0 ? start == 0 : end == count)) return;
            var target = direction < 0 ? start - 1 : end;
            if (received) receivedProjection.EnsureVisibleRange(target, target);
            else
            {
                traceProjection.EnsureVisibleRange(target, target);
                traceAnchor = traceProjection.EventOrdinal(target);
                filterOriginalAnchor = filterDisplayedAnchor = null;
            }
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
        if (closing || traceProjection is null || receivedProjection is null) return;
        var current = CaptureAnchor(false);
        var follow = AtTail(DiagnosticsBox, traceProjection.EndOrdinal, observedTraceCount);
        // Preserve the original event across filter changes only while the displayed anchor
        // remains stationary. A different viewport position establishes a new anchor.
        if (current is { } visible && (filterDisplayedAnchor is not { } previous ||
            visible.Position != previous.Position ||
            Math.Abs(visible.VerticalDisplacement - previous.VerticalDisplacement) > SessionViewport.LayoutTolerance))
            filterOriginalAnchor = follow ? null : visible;
        if (follow && filterOriginalAnchor is null)
        {
            traceProjection.SetFilter(configuration.IncludeDetailedTransportEvents, configuration.LogSignals);
            ShowLatest(false);
        }
        else
        {
            var original = filterOriginalAnchor ?? current;
            traceProjection.SetFilter(configuration.IncludeDetailedTransportEvents, configuration.LogSignals);
            if (original is { } saved && traceProjection.Count > 0)
            {
                var target = Math.Min(traceProjection.FindOrdinal(saved.Position.RecordOrdinal), traceProjection.Count - 1);
                var eventOrdinal = traceProjection.EventOrdinal(target);
                traceAnchor = saved.Position.RecordOrdinal;
                traceProjection.EnsureVisibleRange(target, target);
                var position = eventOrdinal == saved.Position.RecordOrdinal
                    ? saved.Position : new SessionTextPosition(eventOrdinal, 0);
                RenderWindow(false, false, new ViewAnchor(position, saved.VerticalDisplacement));
                filterDisplayedAnchor = CaptureAnchor(false);
            }
            else if (original is null) ShowLatest(false);
            else
            {
                traceAnchor = original.Value.Position.RecordOrdinal;
                RenderWindow(false, false);
                filterDisplayedAnchor = null;
            }
        }
        observedTraceCount = traceProjection.Count;
    }
    private void Send_Click(object? sender, RoutedEventArgs e) => SendCommand();
    private void CommandBox_KeyDown(object? sender, KeyEventArgs e) { switch (e.Key) { case Key.Enter: e.Handled = true; SendCommand(); break; case Key.Up: e.Handled = RecallCommand(-1); break; case Key.Down: e.Handled = RecallCommand(1); break; } }
    private bool RecallCommand(int direction) { if (commandHistory.Count == 0) return false; commandHistoryIndex = Math.Clamp(commandHistoryIndex + direction, 0, commandHistory.Count); CommandBox.Text = commandHistoryIndex == commandHistory.Count ? string.Empty : commandHistory[commandHistoryIndex]; CommandBox.CaretIndex = CommandBox.Text?.Length ?? 0; return true; }
    private void SendCommand()
    {
        if (closing || scriptSelecting && !ScriptActive) return;
        var expression = CommandBox.Text ?? string.Empty;
        if (expression.Length == 0) return;
        if (!ByteExpression.TryParse(expression, out var bytes, out var parseError))
        { controller.RecordDiagnostic($"Send rejected: {parseError}", true); return; }
        if (channel?.Ready != true) { controller.RecordDiagnostic("Send rejected: connection unavailable.", true); return; }
        if (controller.Send(bytes))
        {
            commandHistory.Add(expression);
            if (commandHistory.Count > 100) commandHistory.RemoveAt(0);
            commandHistoryIndex = commandHistory.Count; CommandBox.SelectAll();
        }
        else controller.RecordDiagnostic("Manual send rejected by channel.", true);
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
        else if (e.PropertyName is nameof(TerminalConfiguration.IncludeDetailedTransportEvents) or nameof(TerminalConfiguration.LogSignals)) { if (!journalSwitching) ApplyTraceFilter(); }
        else if (e.PropertyName == nameof(TerminalConfiguration.ReceivedDataFormat))
        {
            if (!journalSwitching && receivedProjection is { } current)
            {
                var follow = AtTail(ReceivedBox, current.EndOrdinal, observedRxCount);
                RenderWindow(true, follow, follow ? null : CaptureAnchor(true));
            }
        }
    }

    private void ApplyDiagnosticWordWrap()
    {
        var anchor = CaptureAnchor(false);
        DiagnosticsBox.TextWrapping = configuration.DiagnosticWordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        DiagnosticsBox.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, configuration.DiagnosticWordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        if (anchor is { } saved) RestoreAnchor(false, saved);
    }
    private async void RunScript_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting || connectionOperation || journalSwitching) return;
        scriptSelecting = true;
        UpdateConnectionState();
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Run SerialBench script",
                AllowMultiple = false
            });
            if (closing || files.Count == 0) return;
            using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var commands = ScriptParser.Parse(await reader.ReadToEndAsync());
            if (closing) return;
            scriptCancellation = new CancellationTokenSource();
            ScriptStatus.Text = $"Running {files[0].Name}...";
            UpdateConnectionState();
            scriptRun = scriptExecutor.RunAsync(commands, scriptCancellation.Token, files[0].Name,
                progress => ScriptStatus.Text = progress);
            var result = await scriptRun;
            ScriptStatus.Text = result.Message;
        }
        catch (Exception ex) { ScriptStatus.Text = ex.Message; }
        finally
        {
            scriptRun = null;
            scriptCancellation?.Dispose();
            scriptCancellation = null;
            scriptSelecting = false;
            UpdateConnectionState();
        }
    }

    private void StopScript_Click(object? sender, RoutedEventArgs e)
    {
        if (scriptCancellation is null) return;
        scriptCancellation.Cancel();
        ScriptStatus.Text = "Stopping script...";
        UpdateConnectionState();
    }

    private void UpdateConnectionState()
    {
        var interactive = !closing && !ScriptActive && !scriptSelecting;
        ConfigurationPanel.IsEnabled = SessionPanel.IsEnabled = interactive;
        CommunicationsPanel.IsEnabled = TracePanel.IsEnabled = !closing;
        RunScriptButton.IsEnabled = interactive && !connectionOperation && !journalSwitching && controller.Recording && controller.JournalState.Complete;
        StopScriptButton.IsEnabled = !closing && scriptCancellation is { IsCancellationRequested: false };
        var ready = channel?.Ready == true;
        var requested = channel?.ConnectionRequested == true;
        var portName = channel?.PortSettings.PortName;
        var locked = requested || connectionOperation || closing;
        ConnectionStatus.Text = closing ? "Closing" : ready ? $"Connected: {portName}" :
            requested ? $"{channel!.ConnectionState}: {portName}" : "Disconnected";
        Title = ready && !string.IsNullOrWhiteSpace(portName) ? $"{portName} - {ApplicationTitle}" : ApplicationTitle;
        ConnectButton.Content = requested ? "Disconnect" : "Connect";
        ConnectButton.IsEnabled = !closing && !connectionOperation && (requested || !journalSwitching || journalReader is not null);
        SendButton.IsEnabled = !closing && ready && (!scriptSelecting || ScriptActive);
        CommandBox.IsEnabled = !closing && (!scriptSelecting || ScriptActive);
        PortBox.IsEnabled = BaudBox.IsEnabled = ParityBox.IsEnabled = DataBitsBox.IsEnabled = StopBitsBox.IsEnabled =
            HandshakeBox.IsEnabled = RtsBox.IsEnabled = DtrBox.IsEnabled = RefreshPortsButton.IsEnabled = !locked;
        if (!ready) UpdateSignalDisplay(null);
    }

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closing || connectionOperation) return;
        closing = true; UpdateConnectionState();
        scriptCancellation?.Cancel();
        if (scriptRun is { } running) await running;
        journalTimer.Stop();
        configuration.PropertyChanged -= Configuration_PropertyChanged;
        var incomplete = !await controller.ShutdownAsync(ShowJournalStatus);
        controller.SignalsChanged -= SignalsChanged;
        try { configuration.SaveLast(); } catch { }
        allowClose = true;
        if (incomplete || controller.RecordingFailure is not null)
        {
            ShowJournalStatus($"Shutdown may have left an incomplete journal: {controller.RecordingFailure?.Message ?? "channel notification drain or journal close timed out"}. Close again to exit.");
            return;
        }
        Close();
    }
}
