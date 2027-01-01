using SerialBench.Application;
using SerialCommunications.Serial;

namespace SerialBench.Tests;

public class MessageCheckPreviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MatchesEncodedFrame(bool msByteFirst)
    {
        var config = new TerminalConfiguration { CrcMsByteFirst = msByteFirst };
        Assert.True(config.TryCreateProtocolSettings(out var protocol, out _));
        var frame = protocol!.EncodeFrame(new byte[] { 65, 66, 67 });
        Assert.Equal(string.Join(" ", frame.Skip(3).Take(2).Select(b => b.ToString("X2"))),
            MessageCheckPreview.Format(config, "ABC"));
    }

    [Fact]
    public void DormantCheckHasNoPreview()
    {
        var config = new TerminalConfiguration { FrameLayout = FrameLayout.SPE };
        Assert.Null(MessageCheckPreview.Format(config, "ABC"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\x")]
    public void InvalidOrEmptyExpressionHasNoPreview(string expression)
    {
        Assert.Null(MessageCheckPreview.Format(new TerminalConfiguration(), expression));
    }

    [Fact]
    public void InvalidConfigurationHasNoPreview()
    {
        Assert.Null(MessageCheckPreview.Format(new TerminalConfiguration { CrcPolynomial = "invalid" }, "ABC"));
    }
}
