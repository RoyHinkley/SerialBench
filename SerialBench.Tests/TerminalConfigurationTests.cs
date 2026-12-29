using SerialBench.Application;
using SerialCommunications.Serial;

namespace SerialBench.Tests;

public sealed class TerminalConfigurationTests
{
    [Fact]
    public void DefaultProtocolPreservesHistoricalWireBehavior()
    {
        var configuration = new TerminalConfiguration();

        Assert.True(configuration.TryCreateProtocolSettings(out var protocol, out var error), error);
        Assert.NotNull(protocol);
        Assert.Equal(FrameLayout.PCE, protocol.Layout);
        Assert.Equal(MessageCheckKind.Crc16, protocol.CheckKind);
        Assert.Empty(protocol.Start);
        Assert.Equal([0x03], protocol.End);
        Assert.Equal((ushort)0xDAAE, protocol.Polynomial);
        Assert.Equal((ushort)0xFFFF, protocol.InitialValue);
        Assert.Equal((ushort)0x82C0, protocol.ExpectedResidue);
        Assert.True(protocol.PostInvert);
    }

    [Theory]
    [InlineData(FrameLayout.P)]
    [InlineData(FrameLayout.PE)]
    [InlineData(FrameLayout.PC)]
    [InlineData(FrameLayout.PEC)]
    [InlineData(FrameLayout.SP)]
    [InlineData(FrameLayout.SPE)]
    [InlineData(FrameLayout.SPC)]
    [InlineData(FrameLayout.SPEC)]
    [InlineData(FrameLayout.PCE)]
    public void EveryLibraryFrameLayoutCanBeConfigured(FrameLayout layout)
    {
        var configuration = new TerminalConfiguration
        {
            FrameLayout = layout,
            StartExpression = @"\x02ST",
            EndExpression = @"\r\n",
            CheckKind = LayoutHasCheck(layout) ? MessageCheckKind.Crc16 : MessageCheckKind.None
        };

        Assert.True(configuration.TryCreateProtocolSettings(out var protocol, out var error), error);
        Assert.NotNull(protocol);
        Assert.Equal(layout, protocol.Layout);
        Assert.Equal(new byte[] { 0x02, (byte)'S', (byte)'T' }, protocol.Start);
        Assert.Equal(new byte[] { 0x0D, 0x0A }, protocol.End);
        Assert.Equal(configuration.CheckKind, protocol.CheckKind);
    }

    [Fact]
    public void CrcConfigurationCanRemainDormantInLayoutWithoutCheckElement()
    {
        var configuration = new TerminalConfiguration { FrameLayout = FrameLayout.SPE, CheckKind = MessageCheckKind.Crc16 };

        Assert.True(configuration.TryCreateProtocolSettings(out var protocol, out var error), error);
        Assert.NotNull(protocol);
        Assert.Equal(MessageCheckKind.Crc16, protocol.CheckKind);
        Assert.False(protocol.HasCheckCode);
    }

    [Fact]
    public void LayoutContainingCheckRequiresConfiguredCheckMethod()
    {
        var configuration = new TerminalConfiguration { FrameLayout = FrameLayout.SPEC, CheckKind = MessageCheckKind.None };

        Assert.False(configuration.TryCreateProtocolSettings(out var protocol, out var error));
        Assert.Null(protocol);
        Assert.Contains("requires a message check", error);
    }

    [Fact]
    public void InvalidStartOrEndExpressionRejectsProtocolSnapshot()
    {
        var configuration = new TerminalConfiguration { StartExpression = @"\377" };
        Assert.False(configuration.TryCreateProtocolSettings(out var protocol, out var error));
        Assert.Null(protocol);
        Assert.Contains("start sequence", error);

        configuration.StartExpression = string.Empty;
        configuration.EndExpression = @"\q";
        Assert.False(configuration.TryCreateProtocolSettings(out protocol, out error));
        Assert.Null(protocol);
        Assert.Contains("end sequence", error);
    }

    [Fact]
    public void PortSettingsUseLibraryEnumsAndEnabledControlSignalDefaults()
    {
        var configuration = new TerminalConfiguration { PortName = "test" };
        var defaults = configuration.CreatePortSettings();
        Assert.True(defaults.RtsEnable);
        Assert.True(defaults.DtrEnable);

        configuration.Parity = SerialParity.Odd;
        configuration.StopBits = SerialStopBits.Two;
        configuration.Handshake = SerialHandshake.RequestToSend;
        configuration.RtsEnable = false;
        configuration.DtrEnable = false;

        Assert.True(configuration.TryCreateChannelConfiguration(out var channel, out var error), error);
        Assert.NotNull(channel);
        Assert.Equal(SerialParity.Odd, channel.PortSettings.Parity);
        Assert.Equal(SerialStopBits.Two, channel.PortSettings.StopBits);
        Assert.Equal(SerialHandshake.RequestToSend, channel.PortSettings.Handshake);
        Assert.False(channel.PortSettings.RtsEnable);
        Assert.False(channel.PortSettings.DtrEnable);
    }

    [Theory]
    [InlineData("\"Enabled\"", true)]
    [InlineData("\"Disabled\"", false)]
    [InlineData("0", true)]
    [InlineData("1", false)]
    public void LegacyRtsSelectionMigratesAndRoundTrips(string legacy, bool expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"PortName\":\"test\",\"RtsMode\":" + legacy + "}");
            var loaded = TerminalConfiguration.Load(path);
            Assert.Equal((bool?)expected, loaded.RtsEnable);
            Assert.Equal(expected, loaded.CreatePortSettings().RtsEnable);
            Assert.True(loaded.DtrEnable);
            loaded.Save(path);
            Assert.DoesNotContain("RtsMode", File.ReadAllText(path));
            Assert.Equal((bool?)expected, TerminalConfiguration.Load(path).RtsEnable);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("\"Toggle\"")]
    [InlineData("2")]
    public void LegacyToggleRequiresExplicitRtsChoice(string legacy)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"PortName\":\"test\",\"BaudRate\":9600,\"RtsMode\":" + legacy + "}");
            var loaded = TerminalConfiguration.Load(path);
            Assert.Null(loaded.RtsEnable);
            Assert.Equal(9600, loaded.BaudRate);
            Assert.False(loaded.TryCreateChannelConfiguration(out _, out var error));
            Assert.Contains("Legacy RTS Toggle", error);
            loaded.Save(path);
            Assert.Null(TerminalConfiguration.Load(path).RtsEnable);
            loaded.RtsEnable = false;
            Assert.True(loaded.TryCreateChannelConfiguration(out _, out error), error);
        }
        finally { File.Delete(path); }
    }

    private static bool LayoutHasCheck(FrameLayout layout) => layout is FrameLayout.PC or FrameLayout.PEC or FrameLayout.SPC or FrameLayout.SPEC or FrameLayout.PCE;
}