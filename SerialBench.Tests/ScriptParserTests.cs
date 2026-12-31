using SerialBench.Application;
using Xunit;

namespace SerialBench.Tests;

public class ScriptParserTests
{
    [Fact]
    public void ParsesAllCommandsAndPreservesPayload()
    {
        var commands = ScriptParser.Parse("""
            # qualification
            SET PortName COM6
            CONNECT
            EXPECT 1000  reply # literal
            SEND request\r\n
            WAIT 0
            AWAIT
            MARK completed
            DISCONNECT
            """);
        Assert.Equal(8, commands.Count);
        Assert.Equal(2, commands[0].Line);
        Assert.Equal("PortName", Assert.IsType<ScriptCommand.Set>(commands[0]).Setting.Name);
        var expect = Assert.IsType<ScriptCommand.Expect>(commands[2]);
        Assert.Equal(1000, expect.Milliseconds);
        Assert.Equal(" reply # literal", ByteExpression.Format(expect.Payload.Span));
        Assert.Equal(@"request\r\n", ByteExpression.Format(Assert.IsType<ScriptCommand.Send>(commands[3]).Payload.Span));
        Assert.IsType<ScriptCommand.Await>(commands[5]);
        Assert.IsType<ScriptCommand.Disconnect>(commands[7]);
    }

    [Theory]
    [InlineData("AWAIT", 1)]
    [InlineData("EXPECT 10 a", 1)]
    [InlineData("EXPECT 10 a\nEXPECT 20 b\nAWAIT", 2)]
    [InlineData("EXPECT 0 a\nAWAIT", 1)]
    [InlineData("WAIT -1", 1)]
    [InlineData("CONNECT extra", 1)]
    [InlineData("SET BaudRate nope", 1)]
    [InlineData("SEND \\q", 1)]
    [InlineData("# comment\n\nUNKNOWN", 3)]
    public void RejectsInvalidScript(string source, int line)
    {
        Assert.Equal(line, Assert.Throws<ScriptParseException>(() => ScriptParser.Parse(source)).Line);
    }

    [Fact]
    public void PreservesEmptyAndTrailingSpacePayloads()
    {
        var commands = ScriptParser.Parse("SEND\nSEND x  \nEXPECT 10\nAWAIT");
        Assert.True(Assert.IsType<ScriptCommand.Send>(commands[0]).Payload.IsEmpty);
        Assert.Equal("x  ", ByteExpression.Format(Assert.IsType<ScriptCommand.Send>(commands[1]).Payload.Span));
        Assert.True(Assert.IsType<ScriptCommand.Expect>(commands[2]).Payload.IsEmpty);
    }
}
