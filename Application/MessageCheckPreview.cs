namespace SerialBench.Application;

public static class MessageCheckPreview
{
    public static string? Format(TerminalConfiguration configuration, string? expression)
    {
        if (string.IsNullOrEmpty(expression) ||
            !ByteExpression.TryParse(expression, out var payload, out _) ||
            payload.Length == 0 ||
            !configuration.TryCreateProtocolSettings(out var protocol, out _) ||
            protocol is not { HasCheckCode: true }) return null;
        var checkedPayload = protocol.CreateMessageCheck().Append(payload);
        return string.Join(" ", checkedPayload.Skip(payload.Length).Select(b => b.ToString("X2")));
    }
}
