namespace HantekDso.Core.Protocol;

/// <summary>Normal ('S') command numbers used by the DSO5000P protocol.</summary>
public static class DsoCommands
{
    public const byte Echo = 0x00;
    public const byte ReadSettings = 0x01;
    public const byte ReadWaveform = 0x02;
    public const byte ReadFile = 0x10;
    public const byte WriteSettings = 0x11;
    public const byte Lock = 0x12;
    public const byte Key = 0x13;
    public const byte SetX = 0x14;
    public const byte Screenshot = 0x20;
    public const byte GetX = 0x21;
    public const byte Measure = 0x22;

    public const byte SubStart = 0x00;
    public const byte SubData = 0x01;
    public const byte SubEnd = 0x02;
    public const byte SubError = 0x03;

    public const byte SourceCh1 = 0;
    public const byte SourceCh2 = 1;
    public const byte SourceCh1OrCh2 = 2;
    public const byte SourceMath = 3;
    public const byte SourceAll = 4;
}

public enum TraceDirection
{
    HostToScope,
    ScopeToHost,
}

/// <summary>Optional wire-level trace entry (hex) for diagnostics.</summary>
public sealed record DsoTraceEntry(DateTimeOffset Timestamp, TraceDirection Direction, byte[] Data)
{
    public string Hex => Convert.ToHexString(Data);
}

/// <summary>One decoded protocol packet. Marker is 'S' or 'C'; payload excludes the checksum.</summary>
public sealed record DsoPacket(byte Marker, byte Command, byte[] Payload)
{
    public bool IsReply => (Command & 0x80) != 0;
    public byte RequestCommand => (byte)(Command & 0x7F);
}

/// <summary>
/// Framing for the DSO5000P protocol:
/// <code>
/// 'S'|'C'  len_lo  len_hi  cmd  payload...  sum
/// </code>
/// len counts cmd + payload + checksum; checksum is the 8-bit sum of all preceding bytes.
/// </summary>
public static class DsoFrame
{
    public const byte MarkNormal = (byte)'S';
    public const byte MarkDebug = (byte)'C';
    public const byte WildcardChecksum = 0x66;

    public static byte Checksum(ReadOnlySpan<byte> data)
    {
        int sum = 0;
        foreach (byte value in data)
        {
            sum += value;
        }

        return (byte)sum;
    }

    public static byte[] Build(byte command, ReadOnlySpan<byte> payload = default, byte marker = MarkNormal)
    {
        int length = payload.Length + 2; // cmd + payload + checksum
        if (length > 0xFFFF)
        {
            throw new ArgumentException("Payload is too large for one protocol frame.", nameof(payload));
        }

        byte[] frame = new byte[length + 3];
        frame[0] = marker;
        frame[1] = (byte)(length & 0xFF);
        frame[2] = (byte)((length >> 8) & 0xFF);
        frame[3] = command;
        payload.CopyTo(frame.AsSpan(4));
        frame[^1] = Checksum(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }
}

/// <summary>Incremental parser that resynchronises after line noise or garbage bytes.</summary>
public sealed class DsoDeframer
{
    private readonly List<byte> _buffer = new(8192);

    /// <summary>Largest valid frame in this protocol (file/screenshot chunks are ~10.2 KB of payload).</summary>
    private const int MaxFrameLength = 0x3000;

    public bool VerifyChecksums { get; set; } = true;
    public long DroppedBytes { get; private set; }
    public int BufferedBytes => _buffer.Count;

    public IReadOnlyList<DsoPacket> Feed(ReadOnlySpan<byte> data)
    {
        foreach (byte value in data)
        {
            _buffer.Add(value);
        }

        List<DsoPacket>? packets = null;
        while (TryReadPacket(out DsoPacket? packet))
        {
            packets ??= [];
            packets.Add(packet);
        }

        return packets ?? (IReadOnlyList<DsoPacket>)Array.Empty<DsoPacket>();
    }

    public void Reset()
    {
        _buffer.Clear();
    }

    private bool TryReadPacket(out DsoPacket packet)
    {
        packet = null!;

        while (true)
        {
            int skip = 0;
            while (skip < _buffer.Count && _buffer[skip] != DsoFrame.MarkNormal && _buffer[skip] != DsoFrame.MarkDebug)
            {
                skip++;
            }

            if (skip > 0)
            {
                _buffer.RemoveRange(0, skip);
                DroppedBytes += skip;
            }

            if (_buffer.Count < 4)
            {
                return false;
            }

            int length = _buffer[1] | (_buffer[2] << 8);
            if (length < 2 || length > MaxFrameLength)
            {
                DropOne();
                continue;
            }

            int total = length + 3;
            if (_buffer.Count < total)
            {
                return false;
            }

            byte expected = _buffer[total - 1];
            if (VerifyChecksums)
            {
                int sum = 0;
                for (int i = 0; i < total - 1; i++)
                {
                    sum += _buffer[i];
                }

                byte actual = (byte)sum;
                if (expected != actual && expected != DsoFrame.WildcardChecksum)
                {
                    DropOne();
                    continue;
                }
            }

            byte marker = _buffer[0];
            byte command = _buffer[3];
            byte[] payload = _buffer.GetRange(4, length - 2).ToArray();
            _buffer.RemoveRange(0, total);
            packet = new DsoPacket(marker, command, payload);
            return true;
        }
    }

    private void DropOne()
    {
        _buffer.RemoveAt(0);
        DroppedBytes++;
    }
}
