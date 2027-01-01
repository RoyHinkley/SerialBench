using System.Globalization;
using System.Reflection;
using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Canonical user-editable setting names and textual values, independent of UI labels.</summary>
public static class ConfigurationSetter
{
    private static readonly Dictionary<string, PropertyInfo> Settings =
        typeof(TerminalConfiguration).GetProperties()
            .Where(p => TerminalConfiguration.IsPhysicalSetting(p.Name) || p.Name is
                nameof(TerminalConfiguration.MillisecondsBetweenMessages) or
                nameof(TerminalConfiguration.MillisecondsBetweenBytes) or
                nameof(TerminalConfiguration.MaximumMillisecondsSilenceInMessage) or
                nameof(TerminalConfiguration.FrameLayout) or nameof(TerminalConfiguration.StartExpression) or
                nameof(TerminalConfiguration.EndExpression) or nameof(TerminalConfiguration.CheckKind) or
                nameof(TerminalConfiguration.CrcPolynomial) or nameof(TerminalConfiguration.CrcInitialValue) or
                nameof(TerminalConfiguration.CrcExpectedResidue) or nameof(TerminalConfiguration.CrcPostInvert) or
                nameof(TerminalConfiguration.CrcMsBitFirst) or nameof(TerminalConfiguration.CrcMsByteFirst) or
                nameof(TerminalConfiguration.SuppressCrcErrors) || IsPresentationSetting(p.Name))
            .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    private static bool IsPresentationSetting(string name) => name is
        nameof(TerminalConfiguration.IncludeDetailedTransportEvents) or nameof(TerminalConfiguration.LogSignals) or
        nameof(TerminalConfiguration.ReceivedDataFormat) or nameof(TerminalConfiguration.ShowCrcBytes) or
        nameof(TerminalConfiguration.DiagnosticWordWrap);

    public static bool TryParse(string name, string text, out Setting? setting, out string? error)
    {
        setting = null;
        error = null;
        if (!Settings.TryGetValue(name, out var property))
        {
            error = $"Unknown setting: {name}.";
            return false;
        }
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        object? value = null;
        if (type == typeof(string))
        {
            value = text;
            if (property.Name == nameof(TerminalConfiguration.PortName) && string.IsNullOrWhiteSpace(text))
                error = "Port name must not be empty.";
            else if (property.Name is nameof(TerminalConfiguration.StartExpression) or nameof(TerminalConfiguration.EndExpression))
            {
                if (!ByteExpression.TryParse(text, out _, out error)) error ??= "Invalid byte expression.";
            }
            else if (property.Name is nameof(TerminalConfiguration.CrcPolynomial) or
                nameof(TerminalConfiguration.CrcInitialValue) or nameof(TerminalConfiguration.CrcExpectedResidue))
            {
                var hex = text.Trim();
                if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                if (!ushort.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
                    error = "Expected a 16-bit hexadecimal value.";
            }
        }
        else if (type == typeof(bool) && bool.TryParse(text, out var boolean)) value = boolean;
        else if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            value = number;
            if (property.Name == nameof(TerminalConfiguration.BaudRate) && number <= 0 ||
                property.Name == nameof(TerminalConfiguration.DataBits) && (number < 5 || number > 8) ||
                property.Name == nameof(TerminalConfiguration.MaximumMillisecondsSilenceInMessage) && number < 0 ||
                (property.Name is nameof(TerminalConfiguration.MillisecondsBetweenMessages) or
                    nameof(TerminalConfiguration.MillisecondsBetweenBytes)) && number < -1)
                error = "Value outside the supported range.";
        }
        else if (type.IsEnum && Enum.GetNames(type).Any(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase)))
            value = type == typeof(ReceivedDataFormat) && string.Equals(text, "EscapedText", StringComparison.OrdinalIgnoreCase)
                ? ReceivedDataFormat.Text : Enum.Parse(type, text, true);
        else error = $"Invalid value for {property.Name}: {text}.";
        if (error is not null) return false;
        setting = new Setting(property, value);
        return true;
    }

    public sealed class Setting
    {
        private readonly PropertyInfo property;
        private readonly object? value;
        internal Setting(PropertyInfo property, object? value) { this.property = property; this.value = value; }
        public string Name => property.Name;

        /// <summary>Apply on the controller owner context. Validate combined protocol settings before changing a live channel.</summary>
        public void Apply(TerminalConfiguration configuration, bool connectionRequested)
        {
            if (connectionRequested && !TerminalConfiguration.IsPhysicalSetting(Name) && !IsPresentationSetting(Name))
            {
                var candidate = new TerminalConfiguration();
                foreach (var p in Settings.Values) p.SetValue(candidate, p.GetValue(configuration));
                property.SetValue(candidate, value);
                if (!candidate.TryCreateProtocolSettings(out _, out var error))
                    throw new InvalidOperationException(error);
            }
            try { property.SetValue(configuration, value); }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }
    }
}
