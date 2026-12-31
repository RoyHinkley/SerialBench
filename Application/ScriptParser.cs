using System.Globalization;

namespace SerialBench.Application;

public abstract record ScriptCommand(int Line)
{
    public string SourceText { get; init; } = string.Empty;
    public sealed record Set(int Line, ConfigurationSetter.Setting Setting) : ScriptCommand(Line);
    public sealed record Connect(int Line) : ScriptCommand(Line);
    public sealed record Disconnect(int Line) : ScriptCommand(Line);
    public sealed record Send(int Line, ReadOnlyMemory<byte> Payload) : ScriptCommand(Line);
    public sealed record Wait(int Line, int Milliseconds) : ScriptCommand(Line);
    public sealed record Expect(int Line, int Milliseconds, ReadOnlyMemory<byte> Payload) : ScriptCommand(Line);
    public sealed record Await(int Line) : ScriptCommand(Line);
    public sealed record Mark(int Line, string Message) : ScriptCommand(Line);
}

public sealed class ScriptParseException(int line, string message) : FormatException($"Line {line}: {message}")
{
    public int Line { get; } = line;
}

/// <summary>Parses the entire script without executing commands or modifying configuration.</summary>
public static class ScriptParser
{
    public static IReadOnlyList<ScriptCommand> Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var reader = new StringReader(source);
        var commands = new List<ScriptCommand>();
        int line = 0;
        int? outstanding = null;
        while (reader.ReadLine() is { } raw)
        {
            line++;
            var input = raw.TrimStart();
            if (input.Length == 0 || input[0] == '#') continue;
            var (verb, argument) = Split(input);
            ScriptCommand command;
            switch (verb.ToUpperInvariant())
            {
                case "SET":
                    var (name, value) = Split(argument.TrimStart());
                    if (!ConfigurationSetter.TryParse(name, value, out var setting, out var error))
                        throw new ScriptParseException(line, error!);
                    command = new ScriptCommand.Set(line, setting!);
                    break;
                case "CONNECT":
                    RequireNoArgument(argument, line);
                    command = new ScriptCommand.Connect(line);
                    break;
                case "DISCONNECT":
                    RequireNoArgument(argument, line);
                    command = new ScriptCommand.Disconnect(line);
                    break;
                case "SEND":
                    command = new ScriptCommand.Send(line, ParseBytes(argument, line));
                    break;
                case "WAIT":
                    command = new ScriptCommand.Wait(line, ParseMilliseconds(argument.Trim(), line, false));
                    break;
                case "EXPECT":
                    if (outstanding is not null)
                        throw new ScriptParseException(line, $"EXPECT on line {outstanding} has not been awaited.");
                    var (duration, payload) = Split(argument.TrimStart());
                    command = new ScriptCommand.Expect(line, ParseMilliseconds(duration, line, true), ParseBytes(payload, line));
                    outstanding = line;
                    break;
                case "AWAIT":
                    RequireNoArgument(argument, line);
                    if (outstanding is null)
                        throw new ScriptParseException(line, "AWAIT requires an outstanding EXPECT.");
                    outstanding = null;
                    command = new ScriptCommand.Await(line);
                    break;
                case "MARK":
                    command = new ScriptCommand.Mark(line, argument);
                    break;
                default:
                    throw new ScriptParseException(line, $"Unknown command: {verb}.");
            }
            commands.Add(command with { SourceText = input });
        }
        if (outstanding is int pending)
            throw new ScriptParseException(pending, "EXPECT requires a subsequent AWAIT.");
        return commands.AsReadOnly();
    }

    // Consume exactly one delimiter: subsequent spaces belong to the argument.
    private static (string Token, string Argument) Split(string text)
    {
        int i = 0;
        while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
        return (text[..i], i == text.Length ? string.Empty : text[(i + 1)..]);
    }

    private static void RequireNoArgument(string argument, int line)
    {
        if (!string.IsNullOrWhiteSpace(argument))
            throw new ScriptParseException(line, "Unexpected argument.");
    }

    private static int ParseMilliseconds(string text, int line, bool positive)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value < (positive ? 1 : 0))
            throw new ScriptParseException(line, positive ? "Expected a positive timeout in milliseconds." :
                "Expected a nonnegative delay in milliseconds.");
        return value;
    }

    private static byte[] ParseBytes(string expression, int line)
    {
        if (!ByteExpression.TryParse(expression, out var bytes, out var error))
            throw new ScriptParseException(line, error!);
        return bytes;
    }
}
