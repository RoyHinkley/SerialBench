using SerialBench.Application;
using Xunit;

namespace SerialBench.Tests;

public class ScriptExecutorTests
{
    [Fact]
    public async Task ExecutesSettingsAndMarks()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sbss");
        var configuration = new TerminalConfiguration();
        var controller = new TerminalController(configuration);
        try
        {
            await controller.OpenJournalAsync(path);
            var executor = new ScriptExecutor(controller);
            var result = await executor.RunAsync(ScriptParser.Parse("SET BaudRate 9600\nMARK test\nWAIT 0"));
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(9600, configuration.BaudRate);
            Assert.False(executor.Running);
        }
        finally { await controller.ShutdownAsync(); File.Delete(path); }
    }

    [Fact]
    public async Task TimeoutTerminatesBeforeAwait()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sbss");
        var configuration = new TerminalConfiguration();
        var controller = new TerminalController(configuration);
        try
        {
            await controller.OpenJournalAsync(path);
            var executor = new ScriptExecutor(controller);
            var result = await executor.RunAsync(ScriptParser.Parse("EXPECT 30 reply\nWAIT 5000\nAWAIT\nSET BaudRate 9600"));
            Assert.False(result.Succeeded);
            Assert.Equal(2, result.Line);
            Assert.Contains("Script stopped: Line 1 (EXPECT) timed out after 30 ms during line 2 (WAIT).", result.Message);
            Assert.Equal(115200, configuration.BaudRate);
        }
        finally { await controller.ShutdownAsync(); File.Delete(path); }
    }

    [Fact]
    public async Task RejectsMissingJournal()
    {
        var controller = new TerminalController(new TerminalConfiguration());
        try
        {
            var result = await new ScriptExecutor(controller).RunAsync(ScriptParser.Parse("MARK test"));
            Assert.False(result.Succeeded);
            Assert.Null(result.Line);
        }
        finally { await controller.ShutdownAsync(); }
    }

    [Fact]
    public async Task CancellationStopsSubsequentCommands()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sbss");
        var configuration = new TerminalConfiguration();
        var controller = new TerminalController(configuration);
        try
        {
            await controller.OpenJournalAsync(path);
            using var cancellation = new CancellationTokenSource();
            var executor = new ScriptExecutor(controller);
            var run = executor.RunAsync(ScriptParser.Parse("WAIT 5000\nSET BaudRate 9600"), cancellation.Token);
            cancellation.Cancel();
            var result = await run;
            Assert.False(result.Succeeded);
            Assert.Equal("Script stopped by user at line 1 (WAIT).", result.Message);
            Assert.Equal(115200, configuration.BaudRate);
        }
        finally { await controller.ShutdownAsync(); File.Delete(path); }
    }
}
