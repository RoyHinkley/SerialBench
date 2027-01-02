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
    private const string ApplicationTitle = "SerialBench";
    private readonly AppSettings settings = AppSettings.Load();
    private readonly TerminalConfiguration configuration = TerminalConfiguration.LoadLast();
    private readonly DispatcherTimer journalTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly CommandHistory commandHistory = new();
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
        CommandBox.TextChanged += (_, _) => UpdateMessageCheckPreview();
        UpdateMessageCheckPreview();
        RefreshPorts(); ApplyDiagnosticWordWrap(); UpdateSignalDisplay(null);
        _ = NewJournalAsync();
        UpdateConnectionState();
        journalTimer.Tick += (_, _) => RefreshPublishedJournal();
        journalTimer.Start();
        Closing += MainWindow_Closing;
    }
    private bool profileDialogActive;
    private bool CanReplaceConfiguration => !closing && !ScriptActive && !scriptSelecting && !connectionOperation && channel?.ConnectionRequested != true;
    private void Exit_Click(object? sender, RoutedEventArgs e) => Close();

    private async Task<bool> ConfirmConfigurationAction(string message)
    {
        var dialog = new Window { Title = "Configuration", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var yes = new Button { Content = "Continue" };
        var no = new Button { Content = "Cancel", IsCancel = true };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { yes, no } } } };
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task<string?> ChooseConfigurationName(ConfigurationProfiles profiles, bool save)
    {
        var dialog = new Window { Title = save ? "Save Configuration" : "Open Configuration", Width = 400, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var list = new ComboBox { ItemsSource = profiles.List(), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, SelectedItem = profiles.SuggestedLoadName };
        var name = new TextBox { Text = profiles.SuggestedSaveName ?? "", Watermark = "Configuration name" };
        if (save) list.SelectionChanged += (_, _) => { if (list.SelectedItem is string selected) name.Text = selected; };
        var ok = new Button { Content = save ? "Save" : "Open" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) => { var selected = save ? name.Text : list.SelectedItem as string; if (!string.IsNullOrWhiteSpace(selected)) dialog.Close(selected); };
        cancel.Click += (_, _) => dialog.Close(null);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8, Children = { new TextBlock { Text = "Saved configurations" }, list } };
        if (save) panel.Children.Add(name);
        panel.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { ok, cancel } });
        dialog.Content = panel;
        return await dialog.ShowDialog<string?>(this);
    }

    private void ApplyConfiguration(TerminalConfiguration candidate)
    {
            // Preserve the shared configuration object and its subscriptions.
            var ports = SerialPort.GetPortNames().Append(candidate.PortName).OfType<string>().Distinct().OrderBy(PortSortKey).ToArray();
            PortBox.ItemsSource = ports;
            foreach (var property in typeof(TerminalConfiguration).GetProperties().Where(p => p.SetMethod?.IsPublic == true))
                property.SetValue(configuration, property.GetValue(candidate));

    }

    private async void NewConfiguration_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanReplaceConfiguration || profileDialogActive) return;
        profileDialogActive = true;
        try
        {
            if (!await ConfirmConfigurationAction("Replace the working configuration with factory defaults?") || !CanReplaceConfiguration) return;
            ApplyConfiguration(new TerminalConfiguration());
            settings.LastProfileName = null;
            configuration.SaveLast();
            settings.Save();
        }
        catch (Exception ex) { await ShowMessage("Configuration", ex.Message); }
        finally { profileDialogActive = false; UpdateConnectionState(); }
    }

    private async Task ShowMessage(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var ok = new Button { Content = "OK", IsDefault = true, IsCancel = true };
        ok.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, ok } };
        await dialog.ShowDialog(this);
    }

    private async void About_Click(object? sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        await ShowMessage("About SerialBench", $"SerialBench\nVersion {version}\nSerial communications diagnostic and qualification tool.");
    }

    private async void Preferences_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting || profileDialogActive) return;
        profileDialogActive = true;
        try
        {
            var dialog = new Window { Title = "Preferences", Width = 560, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
            TextBox AddFolder(string label, string value)
            {
                var box = new TextBox { Text = value };
                var browse = new Button { Content = "Browse…" };
                browse.Click += async (_, _) =>
                {
                    var folders = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = label, AllowMultiple = false });
                    if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) box.Text = path;
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                Grid.SetColumn(browse, 1);
                row.Children.Add(box); row.Children.Add(browse);
                panel.Children.Add(new TextBlock { Text = label }); panel.Children.Add(row);
                return box;
            }
            var log = AddFolder("Journal folder", settings.LogFolder);
            var script = AddFolder("Script folder", settings.ScriptFolder);
            var profile = AddFolder("Configuration folder", settings.ProfileFolder);
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var ok = new Button { Content = "OK", IsDefault = true };
            var cancel = new Button { Content = "Cancel", IsCancel = true };
            ok.Click += (_, _) =>
            {
                try
                {
                    var paths = new[] { log.Text, script.Text, profile.Text };
                    foreach (var path in paths)
                    {
                        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Folder paths cannot be empty.");
                        _ = Path.GetFullPath(path, AppContext.BaseDirectory);
                    }
                    dialog.Close(true);
                }
                catch (Exception ex) { error.Text = ex.Message; }
            };
            cancel.Click += (_, _) => dialog.Close(false);
            panel.Children.Add(error);
            panel.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { ok, cancel } });
            dialog.Content = panel;
            if (!await dialog.ShowDialog<bool>(this)) return;
            var old = (settings.LogFolder, settings.ScriptFolder, settings.ProfileFolder);
            try
            {
                settings.LogFolder = log.Text!;
                settings.ScriptFolder = script.Text!;
                settings.ProfileFolder = profile.Text!;
                settings.Save();
            }
            catch
            {
                (settings.LogFolder, settings.ScriptFolder, settings.ProfileFolder) = old;
                throw;
            }
        }
        catch (Exception ex) { await ShowMessage("Preferences", ex.Message); }
        finally { profileDialogActive = false; UpdateConnectionState(); }
    }

    private async void OpenConfiguration_Click(object? sender, RoutedEventArgs e)
    {
        if (!CanReplaceConfiguration || profileDialogActive) return;
        profileDialogActive = true;
        try
        {
            var profiles = new ConfigurationProfiles(settings);
            var name = await ChooseConfigurationName(profiles, false);
            if (name is null || !CanReplaceConfiguration) return;
            bool? differs;
            try { differs = profiles.DiffersFromSaved(configuration); } catch { differs = null; }
            if (differs != false && !await ConfirmConfigurationAction("Replace the current working configuration? Unsaved changes will be discarded.")) return;
            if (!CanReplaceConfiguration) return;
            var candidate = profiles.Load(name);
            ApplyConfiguration(candidate);
            configuration.SaveLast();
            settings.Save();
        }
        catch (Exception ex) { await ConfirmConfigurationAction($"Cannot open configuration: {ex.Message}"); }
        finally { profileDialogActive = false; UpdateConnectionState(); }
    }

    private async void SaveConfiguration_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting || profileDialogActive) return;
        profileDialogActive = true;
        try
        {
            var profiles = new ConfigurationProfiles(settings);
            var name = await ChooseConfigurationName(profiles, true);
            if (name is null || closing || ScriptActive) return;
            var exists = profiles.List().Contains(name, StringComparer.OrdinalIgnoreCase);
            if (exists && !await ConfirmConfigurationAction($"Overwrite configuration {name}?")) return;
            profiles.Save(name, configuration, exists);
            settings.Save();
        }
        catch (Exception ex) { await ConfirmConfigurationAction($"Cannot save configuration: {ex.Message}"); }
        finally { profileDialogActive = false; UpdateConnectionState(); }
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

    private async Task OpenJournalAsync(string path, bool overwrite = false)
    {
        if (closing || ScriptActive || journalSwitching) return;
        journalSwitching = true;
        try { await controller.OpenJournalAsync(path, overwrite); if (!closing) RefreshJournalPresentation(); }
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
    private async void NewJournal_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || journalSwitching) return;
        try
        {
            Directory.CreateDirectory(settings.ResolvedLogFolder);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "New Journal", DefaultExtension = "sbss",
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(settings.ResolvedLogFolder),
                SuggestedFileName = Path.GetFileName(SessionWorkspace.CreateAutomaticPath(settings.ResolvedLogFolder, DateTime.Now)),
                FileTypeChoices = [new FilePickerFileType("SerialBench journal") { Patterns = ["*.sbss"] }]
            });
            if (file?.TryGetLocalPath() is not { } path || closing || ScriptActive) return;
            var overwrite = File.Exists(path) && new FileInfo(path).Length != 0;
            if (overwrite && !await ConfirmConfigurationAction($"Replace existing journal {Path.GetFileName(path)}? Its contents will be lost.")) return;
            await OpenJournalAsync(path, overwrite);
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot create journal: {ex.Message}"); }
    }

    private async void ExportJournal_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || journalSwitching || journalReader is null) return;
        journalSwitching = true;
        UpdateConnectionState();
        try
        {
            var reader = journalReader;
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export Journal", DefaultExtension = "txt",
                SuggestedFileName = Path.GetFileNameWithoutExtension(reader.Path) + ".txt",
                FileTypeChoices = [new FilePickerFileType("Text") { Patterns = ["*.txt"] }]
            });
            if (file?.TryGetLocalPath() is not { } path || closing) return;
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(reader.Path), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new IOException("Cannot export over the active journal.");
            var count = reader.Count(JournalSequence.All);
            await Task.Run(() =>
            {
                using var writer = new StreamWriter(path);
                for (var i = 0; i < count; i++)
                {
                    var record = reader.Read(JournalSequence.All, i);
                    writer.WriteLine($"{record.TimestampUtc:O}  {SessionTextRenderer.RenderTrace(record)}");
                }
            });
        }
        catch (Exception ex) { await ShowMessage("Export Journal", ex.Message); }
        finally { journalSwitching = false; UpdateConnectionState(); }
    }
    private async void OpenJournal_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Journal",
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(settings.ResolvedLogFolder),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("SerialBench sessions") { Patterns = ["*.sbss"] }]
            });
            if (!closing && !ScriptActive && files.Count != 0 && files[0].TryGetLocalPath() is { } path)
                await OpenJournalAsync(path);
        }
        catch (Exception ex) { ShowJournalStatus($"Cannot open session: {ex.Message}"); }
    }
    private string? lastAlarm;
    private void ShowJournalStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) || message == lastAlarm) return;
        lastAlarm = message;
        JournalStatus.Text = message;
        ToolTip.SetTip(AlarmButton, message);
        AlarmButton.IsVisible = AlarmPanel.IsVisible = true;
    }

    private void Alarm_Click(object? sender, RoutedEventArgs e) => AlarmPanel.IsVisible = true;
    private void DismissAlarm_Click(object? sender, RoutedEventArgs e) => AlarmPanel.IsVisible = false;

    private async void ByteHelp_Click(object? sender, RoutedEventArgs e) =>
        await ShowMessage("Byte expressions", """
            Printable ASCII characters represent themselves.
            \\ represents a backslash.
            \r, \n and \t represent carriage return, line feed and tab.
            \xHH represents one byte using two hexadecimal digits.
            Example: Hello\r\n
            """);

    private async void FrameHelp_Click(object? sender, RoutedEventArgs e) =>
        await ShowMessage("Frame layouts", """
            S = start sequence (prefix)
            P = payload
            C = message check bytes
            E = end sequence (suffix)

            The selected layout determines the order of these components on the wire. The message check is calculated over the payload. A layout without C does not transmit check bytes.
            """);

    private async void ScriptHelp_Click(object? sender, RoutedEventArgs e) =>
        await ShowMessage("Script language", """
            One command per line; blank lines and lines beginning with # are ignored. Command names are case-insensitive.

            SET property value
            CONNECT
            DISCONNECT
            SEND byte-expression
            WAIT milliseconds
            EXPECT timeout-ms byte-expression
            AWAIT
            MARK text

            EXPECT arms an exact payload match without blocking. AWAIT waits for its result. Only one EXPECT may be outstanding. Arm EXPECT before SEND when expecting a reply. Errors and timeouts stop execution.
            """);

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
        lastViewport = result;
        lastAnchor = CaptureAnchor(received);
        return true;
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
                    scroll.Offset = new Vector(scroll.Offset.X, requested);
                    box.UpdateLayout();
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
    private bool RecallCommand(int direction)
    {
        commandHistory.Capacity = configuration.CommandHistoryDepth;
        if (commandHistory.Recall(direction, CommandBox.Text ?? string.Empty) is not { } expression) return false;
        CommandBox.Text = expression;
        CommandBox.CaretIndex = expression.Length;
        CommandBox.SelectionStart = CommandBox.SelectionEnd = expression.Length;
        return true;
    }
    private void ClearCommandHistory_Click(object? sender, RoutedEventArgs e) => commandHistory.Clear();
    private void ClearCommand_Click(object? sender, RoutedEventArgs e)
    {
        commandHistory.ResetCursor();
        CommandBox.Text = string.Empty;
        CommandBox.Focus();
    }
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
            commandHistory.Capacity = configuration.CommandHistoryDepth;
            CommandBox.Text = commandHistory.Record(expression) ?? string.Empty;
            CommandBox.CaretIndex = CommandBox.Text.Length;
            CommandBox.SelectionStart = CommandBox.SelectionEnd = CommandBox.CaretIndex;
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
    private void UpdateMessageCheckPreview()
    {
        var preview = MessageCheckPreview.Format(configuration, CommandBox.Text);
        ToolTip.SetTip(CommandBox, preview is null ? null : $"Check bytes: {preview}");
    }
    private void Configuration_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateMessageCheckPreview();
        UpdateInstrumentSummary();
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
    private string? scriptPath;
    private string savedScript = string.Empty;
    private bool ScriptDirty => (ScriptEditor.Text ?? string.Empty) != savedScript;

    private void SetScript(string? path, string text)
    {
        scriptPath = path;
        savedScript = text;
        ScriptEditor.Text = text;
        ScriptName.Text = path is null ? "Untitled" : Path.GetFileName(path);
        WorkspaceTabs.SelectedItem = ScriptTab;
    }

    private async void NewScript_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting) return;
        if (ScriptDirty && !await ConfirmConfigurationAction("Discard unsaved script changes?")) return;
        SetScript(null, string.Empty);
    }

    private async void OpenScript_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting) return;
        try
        {
            if (ScriptDirty && !await ConfirmConfigurationAction("Discard unsaved script changes?")) return;
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open Script", AllowMultiple = false,
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(settings.ResolvedScriptFolder)
            });
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path || closing) return;
            SetScript(path, await File.ReadAllTextAsync(path));
        }
        catch (Exception ex) { await ShowMessage("Open Script", ex.Message); }
    }

    private async void SaveScript_Click(object? sender, RoutedEventArgs e) => await SaveScriptAsync(false);
    private async void SaveScriptAs_Click(object? sender, RoutedEventArgs e) => await SaveScriptAsync(true);

    private async Task SaveScriptAsync(bool saveAs)
    {
        if (closing || ScriptActive || scriptSelecting) return;
        try
        {
            var path = scriptPath;
            if (saveAs || path is null)
            {
                Directory.CreateDirectory(settings.ResolvedScriptFolder);
                var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save Script", DefaultExtension = "txt",
                    SuggestedFileName = path is null ? "Untitled.txt" : Path.GetFileName(path),
                    SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(settings.ResolvedScriptFolder),
                    FileTypeChoices = [new FilePickerFileType("Script text") { Patterns = ["*.txt"] }]
                });
                path = file?.TryGetLocalPath();
            }
            if (path is null || closing) return;
            var text = ScriptEditor.Text ?? string.Empty;
            await File.WriteAllTextAsync(path, text);
            scriptPath = path;
            savedScript = text;
            ScriptName.Text = Path.GetFileName(path);
        }
        catch (Exception ex) { await ShowMessage("Save Script", ex.Message); }
    }

    private async void RunScript_Click(object? sender, RoutedEventArgs e)
    {
        if (closing || ScriptActive || scriptSelecting || connectionOperation || journalSwitching) return;
        scriptSelecting = true;
        UpdateConnectionState();
        try
        {
            var commands = ScriptParser.Parse(ScriptEditor.Text ?? string.Empty);
            var name = scriptPath is null ? "Untitled" : Path.GetFileName(scriptPath);
            if (closing) return;
            scriptCancellation = new CancellationTokenSource();
            ScriptStatus.Text = $"Running {name}...";
            UpdateConnectionState();
            scriptRun = scriptExecutor.RunAsync(commands, scriptCancellation.Token, name,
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

    private void ConfigurationPanel_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        WrappedProtocolRule.IsVisible = e.NewSize.Width < 560;
    }

    private bool updatingCrcOrder;
    private void CrcOrderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingCrcOrder || sender is not ComboBox box || box.SelectedIndex < 0) return;
        if (box.Name == "CrcBitOrderBox") configuration.CrcMsBitFirst = box.SelectedIndex == 1;
        else if (box.Name == "CrcByteOrderBox") configuration.CrcMsByteFirst = box.SelectedIndex == 1;
    }

    private void UpdateInstrumentSummary()
    {
        updatingCrcOrder = true;
        try
        {
            CrcBitOrderBox.SelectedIndex = configuration.CrcMsBitFirst ? 1 : 0;
            CrcByteOrderBox.SelectedIndex = configuration.CrcMsByteFirst ? 1 : 0;
        }
        finally { updatingCrcOrder = false; }
        CrcSettingsPanel.IsVisible = configuration.CheckKind == MessageCheckKind.Crc16;
        InstrumentPort.Text = configuration.PortName ?? "(no port)";
        var parity = configuration.Parity.ToString()[0];
        var stop = configuration.StopBits == SerialStopBits.OnePointFive ? "1.5" : configuration.StopBits == SerialStopBits.Two ? "2" : "1";
        InstrumentSummary.Text = $"{configuration.BaudRate} · {configuration.DataBits}{parity}{stop} · {configuration.FrameLayout}" +
            (configuration.CheckKind == MessageCheckKind.None ? "" : $" · {configuration.CheckKind}");
        var timing = new List<string>();
        if (configuration.MillisecondsBetweenMessages >= 0) timing.Add($"TX message: {configuration.MillisecondsBetweenMessages} ms");
        if (configuration.MillisecondsBetweenBytes >= 0) timing.Add($"TX byte: {configuration.MillisecondsBetweenBytes} ms");
        timing.Add($"RX silence: {configuration.MaximumMillisecondsSilenceInMessage} ms");
        InstrumentTiming.Text = string.Join(Environment.NewLine, timing);
        InstrumentTiming.IsVisible = timing.Count > 0;
    }

    private void UpdateConnectionState()
    {
        var interactive = !closing && !ScriptActive && !scriptSelecting;
        ConfigurationPanel.IsEnabled = SessionPanel.IsEnabled = interactive;
        NewJournalMenu.IsEnabled = OpenJournalMenu.IsEnabled = interactive && !journalSwitching;
        ExportJournalMenu.IsEnabled = interactive && !journalSwitching && journalReader is not null;
        NewConfigurationMenu.IsEnabled = OpenConfigurationMenu.IsEnabled = CanReplaceConfiguration && !profileDialogActive;
        PreferencesMenu.IsEnabled = SaveConfigurationMenu.IsEnabled = interactive && !profileDialogActive;
        NewScriptMenu.IsEnabled = OpenScriptMenu.IsEnabled = SaveScriptMenu.IsEnabled = SaveScriptAsMenu.IsEnabled = interactive;
        ScriptEditor.IsReadOnly = !interactive;
        CommunicationsPanel.IsEnabled = TracePanel.IsEnabled = !closing;
        RunScriptButton.IsEnabled = interactive && !connectionOperation && !journalSwitching && controller.Recording && controller.JournalState.Complete;
        StopScriptButton.IsEnabled = !closing && scriptCancellation is { IsCancellationRequested: false };
        var ready = channel?.Ready == true;
        var requested = channel?.ConnectionRequested == true;
        var portName = channel?.PortSettings.PortName;
        var locked = requested || connectionOperation || closing;
        ConnectionStatus.Text = closing ? "Closing" : ready ? "Connected" :
            requested ? channel!.ConnectionState.ToString() : "Disconnected";
        UpdateInstrumentSummary();
        DetailedTraceBox.IsEnabled = SignalTraceBox.IsEnabled = ReceivedFormatBox.IsEnabled = SuppressInvalidBox.IsEnabled = interactive;
        Title = ready && !string.IsNullOrWhiteSpace(portName) ? $"{portName} - {ApplicationTitle}" : ApplicationTitle;
        ConnectButton.Content = requested ? "Disconnect" : "Connect";
        ConnectButton.IsEnabled = interactive && !connectionOperation && (requested || !journalSwitching || journalReader is not null);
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
        if (ScriptDirty && !await ConfirmConfigurationAction("Exit and discard unsaved script changes?")) return;
        closing = true; UpdateConnectionState();
        scriptCancellation?.Cancel();
        if (scriptRun is { } running) await running;
        journalTimer.Stop();
        configuration.PropertyChanged -= Configuration_PropertyChanged;
        var incomplete = !await controller.ShutdownAsync(ShowJournalStatus);
        controller.SignalsChanged -= SignalsChanged;
        try { configuration.SaveLast(); settings.Save(); } catch { }
        allowClose = true;
        if (incomplete || controller.RecordingFailure is not null)
        {
            ShowJournalStatus($"Shutdown may have left an incomplete journal: {controller.RecordingFailure?.Message ?? "channel notification drain or journal close timed out"}. Close again to exit.");
            return;
        }
        Close();
    }
}
