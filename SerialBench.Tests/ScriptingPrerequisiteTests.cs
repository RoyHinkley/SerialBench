using SerialBench.Application;
using Xunit;

namespace SerialBench.Tests;

public class ScriptingPrerequisiteTests
{
    [Theory]
    [InlineData("BaudRate", "0")]
    [InlineData("DataBits", "9")]
    [InlineData("MillisecondsBetweenBytes", "-2")]
    [InlineData("CrcPolynomial", "10000")]
    [InlineData("Parity", "999")]
    [InlineData("DiagnosticWordWrap", "true")]
    public void RejectInvalidSetting(string name, string value)
    {
        Assert.False(ConfigurationSetter.TryParse(name, value, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void ParseAndApplySetting()
    {
        var configuration = new TerminalConfiguration();
        Assert.True(ConfigurationSetter.TryParse("baudrate", "9600", out var setting, out _));
        setting!.Apply(configuration, false);
        Assert.Equal(9600, configuration.BaudRate);
    }

    [Fact]
    public async Task ExpectationRetainsExactMatch()
    {
        using var expectation = new ReceiveExpectation(new byte[] { 0, 255 }, TimeSpan.FromSeconds(5));
        expectation.Observe(new byte[] { 0, 255, 0 });
        Assert.False(expectation.Completion.IsCompleted);
        expectation.Observe(new byte[] { 0, 255 });
        await expectation.Completion;
    }

    [Fact]
    public async Task ExpectationTimesOutWithoutAwaitCommand()
    {
        using var expectation = new ReceiveExpectation(new byte[] { 1 }, TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAsync<TimeoutException>(() => expectation.Completion);
    }

    [Fact]
    public async Task ExpectationCancels()
    {
        using var cancellation = new CancellationTokenSource();
        using var expectation = new ReceiveExpectation(new byte[] { 1 }, TimeSpan.FromSeconds(5), cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => expectation.Completion);
    }
}
