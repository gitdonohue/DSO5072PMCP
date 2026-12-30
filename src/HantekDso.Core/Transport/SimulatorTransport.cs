using HantekDso.Core.Protocol;
using HantekDso.Core.Simulator;

namespace HantekDso.Core.Transport;

/// <summary>In-process transport that feeds framed requests to <see cref="SimulatedScope"/>.</summary>
public sealed class SimulatorTransport : IScopeTransport
{
    private readonly SimulatedScope _scope;
    private readonly DsoDeframer _requestDeframer = new();
    private readonly Queue<byte> _rx = new();
    private readonly object _sync = new();
    private bool _open;
    private bool _disposed;

    public SimulatorTransport(SimulatedScope? scope = null)
    {
        _scope = scope ?? new SimulatedScope();
    }

    public string Name => "Simulator";
    public string Description => "In-process simulated DSO5072P (1 kHz sine on CH1, 1 kHz square on CH2)";
    public bool IsSimulated => true;
    public int InterRequestGapMs => 0;
    public int SettingsWriteSettleMs => 0;
    public int KeyReadbackDelayMs => 0;
    public SimulatedScope Scope => _scope;

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            _open = true;
        }
    }

    public void Write(ReadOnlySpan<byte> data, int timeoutMs = 2000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            EnsureOpen();
            IReadOnlyList<DsoPacket> requests = _requestDeframer.Feed(data);
            foreach (DsoPacket request in requests)
            {
                foreach (byte[] frame in _scope.HandleRequest(request))
                {
                    foreach (byte value in frame)
                    {
                        _rx.Enqueue(value);
                    }
                }
            }
        }
    }

    public int Read(Span<byte> buffer, int timeoutMs = 500)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            EnsureOpen();
            int count = 0;
            while (count < buffer.Length && _rx.Count > 0)
            {
                buffer[count++] = _rx.Dequeue();
            }

            return count;
        }
    }

    public int Drain(int quietMs = 50)
    {
        lock (_sync)
        {
            int count = _rx.Count;
            _rx.Clear();
            return count;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _open = false;
            _rx.Clear();
        }
    }

    private void EnsureOpen()
    {
        if (!_open)
        {
            throw new DsoConnectionException("Simulator transport is not open.");
        }
    }
}
