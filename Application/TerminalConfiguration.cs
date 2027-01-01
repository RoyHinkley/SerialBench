using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SerialCommunications.Serial;

namespace SerialBench.Application;

public enum ReceivedDataFormat
{
    Text,
    Bytes,
    [Obsolete("Text now always escapes non-printable bytes.")]
    EscapedText
}

public sealed class ConfigurationChangedEventArgs(string propertyName, object? oldValue, object? newValue) : EventArgs
{
    public string PropertyName { get; } = propertyName;
    public object? OldValue { get; } = oldValue;
    public object? NewValue { get; } = newValue;
}

public sealed class TerminalConfiguration : INotifyPropertyChanged
{
    private const string LastConfigurationFileName = "SerialBench.configuration.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private string? portName;
    private int baudRate = 115200;
    private SerialParity parity = SerialParity.None;
    private int dataBits = 8;
    private SerialStopBits stopBits = SerialStopBits.One;
    private SerialHandshake handshake = SerialHandshake.None;
    private bool? rtsEnable = true;
    private bool dtrEnable = true;
    private int millisecondsBetweenMessages = -1;
    private int millisecondsBetweenBytes = -1;
    private int maximumMillisecondsSilenceInMessage = 5;
    private FrameLayout frameLayout = FrameLayout.PCE;
    private string startExpression = string.Empty;
    private string endExpression = @"\x03";
    private MessageCheckKind checkKind = MessageCheckKind.Crc16;
    private string crcPolynomial = "DAAE";
    private string crcInitialValue = "FFFF";
    private string crcExpectedResidue = "82C0";
    private bool crcPostInvert = true;
    private bool crcMsBitFirst;
    private bool crcMsByteFirst;
    private bool suppressCrcErrors;
    private bool includeDetailedTransportEvents;
    private bool logSignals;
    private ReceivedDataFormat receivedDataFormat;
    private bool showCrcBytes;
    private bool diagnosticWordWrap;
    private int commandHistoryDepth = 100;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<ConfigurationChangedEventArgs>? Changed;

    public string? PortName { get => portName; set => Set(ref portName, value); }
    public int BaudRate { get => baudRate; set => Set(ref baudRate, value); }
    public SerialParity Parity { get => parity; set => Set(ref parity, value); }
    public int DataBits { get => dataBits; set => Set(ref dataBits, value); }
    public SerialStopBits StopBits { get => stopBits; set => Set(ref stopBits, value); }
    public SerialHandshake Handshake { get => handshake; set => Set(ref handshake, value); }
    /// <summary>Null indicates an unresolved legacy RTS selection; an explicit choice is required before connecting.</summary>
    public bool? RtsEnable { get => rtsEnable; set => Set(ref rtsEnable, value); }
    public bool DtrEnable { get => dtrEnable; set => Set(ref dtrEnable, value); }
    public int MillisecondsBetweenMessages { get => millisecondsBetweenMessages; set => Set(ref millisecondsBetweenMessages, Math.Max(-1, value)); }
    public int MillisecondsBetweenBytes { get => millisecondsBetweenBytes; set => Set(ref millisecondsBetweenBytes, Math.Max(-1, value)); }
    public int MaximumMillisecondsSilenceInMessage { get => maximumMillisecondsSilenceInMessage; set => Set(ref maximumMillisecondsSilenceInMessage, Math.Max(0, value)); }
    public FrameLayout FrameLayout { get => frameLayout; set => Set(ref frameLayout, value); }
    public string StartExpression { get => startExpression; set => Set(ref startExpression, value); }
    public string EndExpression { get => endExpression; set => Set(ref endExpression, value); }
    public MessageCheckKind CheckKind { get => checkKind; set => Set(ref checkKind, value); }
    public string CrcPolynomial { get => crcPolynomial; set => Set(ref crcPolynomial, value); }
    public string CrcInitialValue { get => crcInitialValue; set => Set(ref crcInitialValue, value); }
    public string CrcExpectedResidue { get => crcExpectedResidue; set => Set(ref crcExpectedResidue, value); }
    public bool CrcPostInvert { get => crcPostInvert; set => Set(ref crcPostInvert, value); }
    public bool CrcMsBitFirst { get => crcMsBitFirst; set => Set(ref crcMsBitFirst, value); }
    public bool CrcMsByteFirst { get => crcMsByteFirst; set => Set(ref crcMsByteFirst, value); }
    public bool SuppressCrcErrors { get => suppressCrcErrors; set => Set(ref suppressCrcErrors, value); }
    public bool IncludeDetailedTransportEvents { get => includeDetailedTransportEvents; set => Set(ref includeDetailedTransportEvents, value); }
    public bool LogSignals { get => logSignals; set => Set(ref logSignals, value); }
    public ReceivedDataFormat ReceivedDataFormat { get => receivedDataFormat; set => Set(ref receivedDataFormat, value); }
    public bool ShowCrcBytes { get => showCrcBytes; set => Set(ref showCrcBytes, value); }
    public bool DiagnosticWordWrap { get => diagnosticWordWrap; set => Set(ref diagnosticWordWrap, value); }

    public int CommandHistoryDepth { get => commandHistoryDepth; set => Set(ref commandHistoryDepth, Math.Max(0, value)); }

    [JsonIgnore] public static string LastConfigurationPath => Path.Combine(AppContext.BaseDirectory, LastConfigurationFileName);

    public static TerminalConfiguration LoadLast()
    {
        try
        {
            if (!File.Exists(LastConfigurationPath)) return new TerminalConfiguration();
            return Load(LastConfigurationPath);
        }
        catch { return new TerminalConfiguration(); }
    }

    public static TerminalConfiguration Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var loaded = root.Deserialize<TerminalConfiguration>(JsonOptions) ?? new TerminalConfiguration();
#pragma warning disable CS0618
        if (loaded.ReceivedDataFormat == ReceivedDataFormat.EscapedText) loaded.receivedDataFormat = ReceivedDataFormat.Text;
#pragma warning restore CS0618
        // A previously persisted Toggle (or unknown mode) must not silently select an RTS state.
        // The historical enum assigned Enabled=0, Disabled=1, Toggle=2.
        if (root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(nameof(RtsEnable), out _) && root.TryGetProperty("RtsMode", out var legacy))
        {
            loaded.rtsEnable = legacy.ValueKind switch
            {
                JsonValueKind.String when string.Equals(legacy.GetString(), "Enabled", StringComparison.OrdinalIgnoreCase) => true,
                JsonValueKind.String when string.Equals(legacy.GetString(), "Disabled", StringComparison.OrdinalIgnoreCase) => false,
                JsonValueKind.Number when legacy.TryGetInt32(out var enabled) && enabled == 0 => true,
                JsonValueKind.Number when legacy.TryGetInt32(out var disabled) && disabled == 1 => false,
                _ => null
            };
        }
        return loaded;
    }

    internal string SnapshotJson() => JsonSerializer.Serialize(this, JsonOptions);
    public void Save(string path) => File.WriteAllText(path, SnapshotJson());
    public void SaveLast() => Save(LastConfigurationPath);

    public string Describe()
    {
        var connection = $"{PortName ?? "(no port)"} {BaudRate} {DataBits}{ParityAbbreviation(Parity)}{StopBitsAbbreviation(StopBits)}, handshake={Handshake}, RTS={RtsEnable?.ToString() ?? "unresolved"}, DTR={DtrEnable}" +
            $", messagePacing={MillisecondsBetweenMessages}ms bytePacing={MillisecondsBetweenBytes}ms receiveSilence={MaximumMillisecondsSilenceInMessage}ms";
        var protocol = $", layout={FrameLayout} start=\"{StartExpression}\" end=\"{EndExpression}\" check={CheckKind}";
        if (CheckKind != MessageCheckKind.Crc16) return connection + protocol;
        return connection + protocol + $" poly={CrcPolynomial} initial={CrcInitialValue} residue={CrcExpectedResidue}" +
            $" postInvert={CrcPostInvert} msBitFirst={CrcMsBitFirst} msByteFirst={CrcMsByteFirst}" +
            $" suppressCrcErrors={SuppressCrcErrors}";
    }

    public SerialPortSettings CreatePortSettings()
    {
        if (string.IsNullOrWhiteSpace(PortName)) throw new InvalidOperationException("No serial port is selected.");
        if (RtsEnable is not bool rts) throw new InvalidOperationException("Select an explicit RTS enabled or disabled setting. Legacy RTS Toggle is not supported.");
        return new SerialPortSettings(PortName, BaudRate, Parity, DataBits, StopBits, Handshake, rts, DtrEnable);
    }

    public bool TryCreateCrcOptions(out CrcOptions? options, out string? error)
    {
        options = null;
        error = null;
        if (CheckKind != MessageCheckKind.Crc16) return true;
        if (!TryHex16(CrcPolynomial, "CRC polynomial", out var polynomial, out error) ||
            !TryHex16(CrcInitialValue, "CRC initial value", out var initial, out error) ||
            !TryHex16(CrcExpectedResidue, "CRC expected residue", out var residue, out error))
            return false;
        options = new CrcOptions(initial, polynomial, residue, CrcPostInvert, CrcMsBitFirst, CrcMsByteFirst);
        return true;
    }

    /// <summary>Builds one immutable framing/check snapshot so transport code never observes a partially edited configuration.</summary>
    public bool TryCreateProtocolSettings(out SerialProtocolSettings? settings, out string? error)
    {
        settings = null;
        if (!ByteExpression.TryParse(StartExpression, out var start, out error)) { error = $"Invalid start sequence: {error}"; return false; }
        if (!ByteExpression.TryParse(EndExpression, out var end, out error)) { error = $"Invalid end sequence: {error}"; return false; }
        if (!TryCreateCrcOptions(out var crc, out error)) return false;

        if (LayoutHasCheck(FrameLayout) && crc is null)
        {
            error = $"Frame layout {FrameLayout} contains C and requires a message check.";
            return false;
        }

        settings = crc is null
            ? SerialProtocolSettings.None(FrameLayout, start, end, SuppressCrcErrors)
            : SerialProtocolSettings.Crc16(crc, FrameLayout, start, end, SuppressCrcErrors);
        error = null;
        return true;
    }

    /// <summary>Builds the reusable communications configuration represented by the current application settings.</summary>
    public bool TryCreateChannelConfiguration(out SerialChannelConfiguration? channelConfiguration, out string? error)
    {
        channelConfiguration = null;
        SerialPortSettings portSettings;
        try { portSettings = CreatePortSettings(); }
        catch (InvalidOperationException e) { error = e.Message; return false; }
        if (!TryCreateProtocolSettings(out var protocolSettings, out error)) return false;
        channelConfiguration = new SerialChannelConfiguration(portSettings)
        {
            MillisecondsBetweenMessages = MillisecondsBetweenMessages,
            MillisecondsBetweenBytes = MillisecondsBetweenBytes,
            MaximumMillisecondsSilenceInMessage = MaximumMillisecondsSilenceInMessage,
            ProtocolSettings = protocolSettings!
        };
        return true;
    }

    private static bool LayoutHasCheck(FrameLayout layout) => layout is FrameLayout.PC or FrameLayout.PEC or FrameLayout.SPC or FrameLayout.SPEC or FrameLayout.PCE;
    private static string ParityAbbreviation(SerialParity value) => value switch { SerialParity.None => "N", SerialParity.Odd => "O", SerialParity.Even => "E", SerialParity.Mark => "M", SerialParity.Space => "S", _ => value.ToString() };
    private static string StopBitsAbbreviation(SerialStopBits value) => value switch { SerialStopBits.One => "1", SerialStopBits.OnePointFive => "1.5", SerialStopBits.Two => "2", _ => value.ToString() };
    private static bool TryHex16(string text, string name, out ushort value, out string? error) { if (ushort.TryParse(NormalizeHex(text), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value)) { error = null; return true; } error = $"Invalid {name}: '{text}'. Enter 1-4 hexadecimal digits."; return false; }
    private static string NormalizeHex(string? text) { var value = text?.Trim() ?? string.Empty; return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value[2..] : value; }
    internal Func<bool>? PhysicalSettingsLocked { get; set; }

    public static bool IsPhysicalSetting(string? name) => name is
        nameof(PortName) or nameof(BaudRate) or nameof(Parity) or nameof(DataBits) or
        nameof(StopBits) or nameof(Handshake) or nameof(RtsEnable) or nameof(DtrEnable);

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        if (IsPhysicalSetting(propertyName) && PhysicalSettingsLocked?.Invoke() == true)
            throw new InvalidOperationException("Physical settings cannot change while connection intent is active.");
        var oldValue = field;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        Changed?.Invoke(this, new ConfigurationChangedEventArgs(propertyName!, oldValue, value));
    }
}
