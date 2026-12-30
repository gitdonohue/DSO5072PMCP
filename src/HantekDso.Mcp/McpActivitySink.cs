namespace HantekDso.Mcp;

public sealed record McpToolActivity(DateTimeOffset At, string Tool, long DurationMs, bool Ok, string? Error);

/// <summary>Lets the hosting app or CLI observe MCP tool invocations without threading concerns.</summary>
public sealed class McpActivitySink
{
    public event EventHandler<McpToolActivity>? Reported;

    public void Report(string tool, long durationMs, bool ok, string? error = null) =>
        Reported?.Invoke(this, new McpToolActivity(DateTimeOffset.Now, tool, durationMs, ok, error));
}
