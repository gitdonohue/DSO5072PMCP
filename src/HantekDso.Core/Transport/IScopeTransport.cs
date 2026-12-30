namespace HantekDso.Core.Transport;

/// <summary>Synchronous byte-stream transport underneath the DSO5000P protocol.</summary>
public interface IScopeTransport : IDisposable
{
    string Name { get; }
    string Description { get; }
    bool IsSimulated { get; }

    /// <summary>Minimum pause between requests; the real scope requires at least 80 ms.</summary>
    int InterRequestGapMs => 80;

    /// <summary>How long the scope ignores requests after a 0x11 settings write.</summary>
    int SettingsWriteSettleMs => 300;

    /// <summary>Delay before reading back a setting after a front-panel key press.</summary>
    int KeyReadbackDelayMs => 100;

    void Open();

    /// <summary>Writes one complete protocol frame. The scope's serial gadget must see it as a single transfer.</summary>
    void Write(ReadOnlySpan<byte> data, int timeoutMs = 2000);

    /// <summary>Reads available bytes, waiting up to timeoutMs. Returns 0 on timeout.</summary>
    int Read(Span<byte> buffer, int timeoutMs = 500);

    /// <summary>Discards pending input until the line stays quiet for quietMs. Returns bytes discarded.</summary>
    int Drain(int quietMs = 50);
}
