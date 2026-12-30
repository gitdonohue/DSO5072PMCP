using System.Diagnostics;
using System.Globalization;
using System.Text;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Settings;
using HantekDso.Core.Transport;

namespace HantekDso.Core.Client;

public sealed record DsoClientOptions(int? InterRequestGapMs = null, int? SettingsWriteSettleMs = null);

/// <summary>
/// Synchronous, thread-unsafe client for the DSO5000P USB protocol. Callers should serialize
/// access (ScopeService does this with a semaphore). The client enforces the scope's request
/// pacing, retries timed-out idempotent requests, and refuses unsafe settings writes.
/// </summary>
public sealed class DsoClient : IDisposable
{
    public const int SettingsSize = 208;
    public const int TriggerMenuId = ScopeTables.TriggerMenuId;
    public const int AcquireMenuId = ScopeTables.AcquireMenuId;

    private static readonly HashSet<string> SafeWriteFieldSet = BuildSafeWriteFields();

    private readonly IScopeTransport _transport;
    private readonly DsoDeframer _deframer = new();
    private readonly Queue<DsoPacket> _pending = new();
    private readonly byte[] _readBuffer = new byte[65536];
    private readonly int _minGapMs;
    private readonly int _settingsSettleMs;
    private long _lastIoTicks;
    private bool _disposed;

    public DsoClient(IScopeTransport transport, DsoClientOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _minGapMs = options?.InterRequestGapMs ?? transport.InterRequestGapMs;
        _settingsSettleMs = options?.SettingsWriteSettleMs ?? transport.SettingsWriteSettleMs;
        try
        {
            _transport.Open();
            _transport.Drain(50);
            Sync(10);
        }
        catch
        {
            _transport.Dispose();
            throw;
        }
    }

    public IScopeTransport Transport => _transport;
    public bool IsSimulated => _transport.IsSimulated;

    /// <summary>Fields verified as safe to change with command 0x11.</summary>
    public static IReadOnlySet<string> SafeWriteFields => SafeWriteFieldSet;

    public event Action<DsoTraceEntry>? Traced;

    private static HashSet<string> BuildSafeWriteFields()
    {
        HashSet<string> fields = new(StringComparer.OrdinalIgnoreCase)
        {
            "TRIG-TYPE", "TRIG-SRC", "TRIG-COUP", "TRIG-VPOS", "TRIG-EDGE-SLOPE", "TRIG-HOLDTIME",
            "TRIG-VIDEO-NEG", "TRIG-VIDEO-PAL", "TRIG-VIDEO-SYN", "TRIG-VIDEO-LINE",
            "TRIG-PULSE-NEG", "TRIG-PULSE-WHEN", "TRIG-PULSE-TIME",
            "TRIG-SLOPE-SET", "TRIG-SLOPE-WIN", "TRIG-SLOPE-WHEN", "TRIG-SLOPE-V1", "TRIG-SLOPE-V2", "TRIG-SLOPE-TIME",
            "TRIG-OVERTIME-NEG", "TRIG-OVERTIME-TIME",
        };
        foreach (int channel in new[] { 1, 2 })
        {
            foreach (string suffix in new[] { "DISP", "VB", "COUP", "20MHZ", "PROBE", "POS" })
            {
                fields.Add($"VERT-CH{channel}-{suffix}");
            }
        }

        return fields;
    }

    // ---- low level -------------------------------------------------------

    public void Sync(int attempts = 10)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            byte[] probe = [(byte)0xA5, (byte)attempt];
            try
            {
                DsoPacket reply = RequestOnce(DsoCommands.Echo, probe, 800, DsoFrame.MarkNormal);
                if (reply.Payload.AsSpan().SequenceEqual(probe))
                {
                    return;
                }
            }
            catch (DsoTimeoutException)
            {
                _transport.Drain(50);
            }
        }

        throw new DsoTimeoutException(
            "The scope does not answer. Check that it is powered on, connected to its rear USB-B device port, " +
            "not held by another program, and that the USB driver is working.");
    }

    public byte[] Echo(byte[]? data = null)
    {
        data ??= [0x55, 0xAA];
        return Request(DsoCommands.Echo, data).Payload;
    }

    public void Send(byte command, ReadOnlySpan<byte> payload = default, byte marker = DsoFrame.MarkNormal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[] frame = payload.Length == 0 ? DsoFrame.Build(command, [], marker) : DsoFrame.Build(command, payload, marker);
        EnforceGap();
        Traced?.Invoke(new DsoTraceEntry(DateTimeOffset.Now, TraceDirection.HostToScope, frame));
        _transport.Write(frame);
        _lastIoTicks = Stopwatch.GetTimestamp();
    }

    public DsoPacket ReceivePacket(double timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long deadline = Stopwatch.GetTimestamp() + MsToTicks(Math.Max(1, timeoutMs));
        while (_pending.Count == 0)
        {
            double remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMs <= 0)
            {
                throw new DsoTimeoutException($"Timed out after {timeoutMs:0} ms waiting for a reply from the scope.");
            }

            int waitMs = (int)Math.Clamp(remainingMs, 1, 500);
            int read = _transport.Read(_readBuffer, waitMs);
            if (read > 0)
            {
                byte[] received = _readBuffer.AsSpan(0, read).ToArray();
                Traced?.Invoke(new DsoTraceEntry(DateTimeOffset.Now, TraceDirection.ScopeToHost, received));
                foreach (DsoPacket packet in _deframer.Feed(received))
                {
                    _pending.Enqueue(packet);
                }

                _lastIoTicks = Stopwatch.GetTimestamp();
            }
        }

        return _pending.Dequeue();
    }

    public DsoPacket Request(byte command, ReadOnlySpan<byte> payload = default, double timeoutMs = 2000,
        byte marker = DsoFrame.MarkNormal, int retries = 2)
    {
        byte[] copy = payload.ToArray();
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return RequestOnce(command, copy, timeoutMs, marker);
            }
            catch (DsoTimeoutException)
            {
                if (attempt >= retries)
                {
                    throw;
                }

                _transport.Drain(100);
            }
        }
    }

    private DsoPacket RequestOnce(byte command, ReadOnlySpan<byte> payload, double timeoutMs, byte marker)
    {
        Send(command, payload, marker);
        long deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutMs);
        while (true)
        {
            double remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMs <= 0)
            {
                throw new DsoTimeoutException($"Timed out after {timeoutMs:0} ms waiting for a reply to command 0x{command:X2}.");
            }

            DsoPacket packet = ReceivePacket(Math.Max(50, remainingMs));
            if (packet.RequestCommand == command || (packet.Command == 0x92 && command is DsoCommands.ReadWaveform or DsoCommands.Lock))
            {
                return packet;
            }
        }
    }

    private int DrainTransport(int quietMs)
    {
        int total = _transport.Drain(quietMs);
        if (total > 0)
        {
            _lastIoTicks = Stopwatch.GetTimestamp();
        }

        return total;
    }

    // ---- settings --------------------------------------------------------

    public byte[] ReadSettingsRaw() => Request(DsoCommands.ReadSettings).Payload;

    public ScopeSettings ReadSettings()
    {
        byte[] raw = ReadSettingsRaw();
        if (raw.Length != SettingsSize)
        {
            throw new DsoProtocolException($"Scope returned a {raw.Length}-byte settings block; expected {SettingsSize} bytes. This firmware/layout is not supported.");
        }

        return new ScopeSettings(raw);
    }

    public bool WriteSettings(byte[] raw)
    {
        if (raw.Length != SettingsSize)
        {
            throw new ArgumentException($"Settings block must be {SettingsSize} bytes.", nameof(raw));
        }

        SettingsField depthField = SettingsLayout.Default.GetField("ACQURIE-STORE-DEPTH");
        int depth = raw[depthField.Offset];
        if (depth is not (0 or 2 or 4 or 6 or 7))
        {
            throw new DsoSafetyException(
                "Settings writes are disabled while an unmapped memory depth is selected (e.g. 512K/1M on modified firmware). " +
                "Return to 4K, 20K or 40K first.");
        }

        DsoPacket reply = Request(DsoCommands.WriteSettings, raw, timeoutMs: 5000, retries: 0);
        bool ok = reply.Payload.Length > 0 && reply.Payload[0] == 0;
        if (_settingsSettleMs > 0)
        {
            Thread.Sleep(_settingsSettleMs);
        }

        if (_minGapMs > 0)
        {
            // The scope restarts acquisition threads after applying a settings block.
            _transport.Drain(50);
        }

        _lastIoTicks = 0;
        Sync(10);
        return ok;
    }

    public bool SetFields(IReadOnlyDictionary<string, long> changes, bool force = false)
    {
        if (changes.Count == 0)
        {
            return true;
        }

        if (!force)
        {
            List<string> bad = [.. changes.Keys.Where(key => !SafeWriteFieldSet.Contains(key))];
            if (bad.Count > 0)
            {
                throw new DsoSafetyException(
                    $"Refusing to write {string.Join(", ", bad)} with command 0x11: not verified safe. " +
                    "Use key-driven settings (timebase, trigger mode, acquire mode, memory depth) instead.");
            }
        }

        foreach (string name in changes.Keys)
        {
            if (!SettingsLayout.Default.Contains(name))
            {
                throw new KeyNotFoundException($"Unknown settings field '{name}'.");
            }
        }

        ScopeSettings current = ReadSettings();
        byte[] updated = current.Encode(changes);
        return WriteSettings(updated);
    }

    // ---- front panel and key-driven settings ----------------------------

    public int PressKey(string nameOrCode) => PressKey(ScopeKeys.Resolve(nameOrCode).Code);

    public int PressKey(int code)
    {
        if (code is < 0 or > 48)
        {
            throw new ArgumentOutOfRangeException(nameof(code), code, "Key code must be 0..48.");
        }

        DsoPacket reply = Request(DsoCommands.Key, [(byte)code, 1]);
        return reply.Payload.Length > 0 ? reply.Payload[0] : -1;
    }

    public bool MenuVisible() => ReadSettings().SideMenuVisible;

    public bool SetMenuVisible(bool on, double timeoutSeconds = 1.5)
    {
        if (MenuVisible() == on)
        {
            return true;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            PressKey("FN-0-KEY");
            long deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);
            while (Stopwatch.GetTimestamp() < deadline)
            {
                SleepReadback(150);
                if (ReadSettings().SideMenuVisible == on)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public void OpenMenu(string menuKey, int menuId, double timeoutSeconds = 2.0)
    {
        // A previous key-driven change can leave the scope's internal CONTROL-MENUID pointing at
        // this menu even though its side panel was hidden again. Pressing the menu key in that
        // state can close/toggle it on hardware, so only press the key when another menu is active.
        if (ReadSettings().MenuId == menuId)
        {
            return;
        }

        PressKey(menuKey);
        long deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            SleepReadback(100);
            if (ReadSettings().MenuId == menuId)
            {
                return;
            }
        }

        throw new DsoException($"{menuKey} did not open menu {menuId} within {timeoutSeconds:0.#} s.");
    }

    public int SetTriggerMode(int mode)
    {
        if (mode is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Trigger mode must be 0 (Auto) or 1 (Normal).");
        }

        ScopeSettings settings = ReadSettings();
        if (settings.TriggerModeIndex == mode)
        {
            return mode;
        }

        bool wasVisible = settings.SideMenuVisible;
        OpenMenu("TG-MENU-KEY", TriggerMenuId);
        // Soft keys are ignored while the side menu is hidden. Make sure the active menu is
        // actually shown before pressing FN-4, then restore the caller's visibility.
        if (!MenuVisible())
        {
            SetMenuVisible(true);
        }

        int current = settings.TriggerModeIndex;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                PressKey("FN-4-KEY");
                SleepReadback(300);
                current = ReadSettings().TriggerModeIndex;
                if (current == mode)
                {
                    break;
                }
            }
        }
        finally
        {
            SetMenuVisible(wasVisible);
        }

        return current;
    }

    public int SetTimebase(int index)
    {
        if (index < 0 || index >= ScopeTables.TimebaseSecondsPerDiv.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Timebase index must be 0..{ScopeTables.TimebaseSecondsPerDiv.Length - 1}.");
        }

        return StepTo("HORIZ-TB", index, "HZ-TBADD-KEY", "HZ-TBSUB-KEY");
    }

    public int StepTo(string field, int target, string keyUp, string keyDown, int maxSteps = 40)
    {
        int current = (int)ReadSettings()[field];
        for (int step = 0; step < maxSteps && current != target; step++)
        {
            string key = target > current ? keyUp : keyDown;
            PressKey(key);
            int next = WaitForFieldChange(field, current, 1.0);
            if (next == current)
            {
                PressKey(key);
                next = WaitForFieldChange(field, current, 1.0);
                if (next == current)
                {
                    break;
                }
            }

            current = next;
        }

        return current;
    }

    public int SetMemoryDepth(int value)
    {
        if (value is not (0 or 2 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Memory depth must be 0 (4K), 2 (20K) or 4 (40K).");
        }

        return MenuCycle("MENU-ACQUIRE-KEY", AcquireMenuId, "FN-5-KEY", "ACQURIE-STORE-DEPTH", value, 4);
    }

    public int SetAcquireMode(int mode)
    {
        if (mode is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Acquire mode must be 0 (Normal), 1 (Peak detect) or 2 (Average).");
        }

        return MenuCycle("MENU-ACQUIRE-KEY", AcquireMenuId, "FN-2-KEY", "ACQURIE-MODE", mode, 4);
    }

    public int SetAverages(int index)
    {
        if (index < 0 || index >= ScopeTables.Averages.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Averages index must be 0..{ScopeTables.Averages.Length - 1}.");
        }

        if (ReadSettings().AcquireModeIndex != 2)
        {
            throw new DsoException("Averages can only be changed while the acquire mode is Average.");
        }

        return MenuCycle("MENU-ACQUIRE-KEY", AcquireMenuId, "FN-3-KEY", "ACQURIE-AVG-CNT", index, 8);
    }

    private int MenuCycle(string menuKey, int menuId, string softKey, string field, int target, int maxPresses)
    {
        ScopeSettings settings = ReadSettings();
        int current = (int)settings[field];
        if (current == target)
        {
            return current;
        }

        bool wasVisible = settings.SideMenuVisible;
        OpenMenu(menuKey, menuId);
        if (!MenuVisible())
        {
            SetMenuVisible(true);
        }

        try
        {
            for (int press = 0; press < maxPresses; press++)
            {
                PressKey(softKey);
                int next = WaitForFieldChange(field, current, 1.5);
                current = next;
                if (current == target)
                {
                    break;
                }
            }
        }
        finally
        {
            SetMenuVisible(wasVisible);
        }

        return current;
    }

    private int WaitForFieldChange(string field, int oldValue, double timeoutSeconds)
    {
        long deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);
        int current = oldValue;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            SleepReadback(100);
            current = (int)ReadSettings()[field];
            if (current != oldValue)
            {
                break;
            }
        }

        return current;
    }

    private void SleepReadback(int realDelayMs)
    {
        // Real hardware needs the requested key-processing/read-back delay (a 300 ms settle was
        // clamped to 100 ms previously, which caused a second FN-4 press to double-toggle before
        // the first change became visible). The simulator advertises 0 so tests stay fast.
        if (_transport.KeyReadbackDelayMs > 0)
        {
            Thread.Sleep(realDelayMs);
        }
    }

    // ---- lock / measurement ---------------------------------------------

    public int PressKeyCount(string nameOrCode, int count)
    {
        ScopeKey key = ScopeKeys.Resolve(nameOrCode);
        DsoPacket reply = Request(DsoCommands.Key, [key.Code, (byte)Math.Clamp(count, 1, 10)]);
        return reply.Payload.Length > 0 ? reply.Payload[0] : -1;
    }

    public void LockPanel(bool on) => Request(DsoCommands.Lock, [0x01, on ? (byte)1 : (byte)0]);

    public void RemoteMode(bool on) => Request(DsoCommands.Lock, [0x00, on ? (byte)1 : (byte)0]);

    public string MeasureText(int item, int source, int mode = 0)
    {
        DsoPacket reply = Request(DsoCommands.Measure, [(byte)item, (byte)source, (byte)mode]);
        return Encoding.Latin1.GetString(reply.Payload).TrimEnd('\0').Trim();
    }

    // ---- waveform, screenshots and files --------------------------------

    public IReadOnlyList<RawWaveform> ReadWaveform(int source = DsoCommands.SourceAll, double timeoutSeconds = 15.0)
    {
        if (source is < 0 or > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(source), source, "Waveform source must be 0..4.");
        }

        List<int> order = source switch
        {
            DsoCommands.SourceAll => [0, 1, 2],
            DsoCommands.SourceMath => [2],
            _ => [source],
        };

        Send(DsoCommands.ReadWaveform, [0x01, (byte)source]);
        List<WaveformBuilder> waves = [];
        List<int> pending = [.. order];
        WaveformBuilder? current = null;
        long deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);

        while (true)
        {
            double remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMs <= 0)
            {
                throw new DsoTimeoutException($"Timed out after {timeoutSeconds:0.#} s waiting for waveform data.");
            }

            DsoPacket packet = ReceivePacket(Math.Max(50, remainingMs));
            if (packet.RequestCommand != DsoCommands.ReadWaveform || packet.Payload.Length == 0)
            {
                continue;
            }

            byte[] payload = packet.Payload;
            byte sub = payload[0];
            if (sub is DsoCommands.SubData or DsoCommands.SubEnd or DsoCommands.SubError && payload.Length < 2)
            {
                continue;
            }

            deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);
            switch (sub)
            {
                case DsoCommands.SubStart:
                {
                    int channel = pending.Count > 0 ? pending[0] : -1;
                    if (pending.Count > 0)
                    {
                        pending.RemoveAt(0);
                    }

                    int declared = payload.Length >= 4
                        ? payload[1] | (payload[2] << 8) | (payload[3] << 16)
                        : 0;
                    current = new WaveformBuilder(channel, declared);
                    waves.Add(current);
                    break;
                }

                case DsoCommands.SubData:
                {
                    if (current is null)
                    {
                        current = new WaveformBuilder(order[0], 0);
                        waves.Add(current);
                    }

                    for (int i = 2; i < payload.Length; i++)
                    {
                        current.Samples.Add(unchecked((sbyte)payload[i]));
                    }

                    break;
                }

                case DsoCommands.SubError:
                {
                    // A physical DSO5072P answers a single-channel request that has no queued frame
                    // with just 0x82 03 <ch> and no SUB_END frame. Fail immediately in that case so
                    // the error frame is consumed and the caller does not wait for a timeout. For
                    // "all channels" (source 4) the scope still terminates the stream with SUB_END
                    // after its per-channel error/data frames, so keep reading until then.
                    int channel = payload[1];
                    pending.Remove(channel);
                    if (source != DsoCommands.SourceAll && waves.Count == 0)
                    {
                        throw new DsoNoDataException($"The scope reported no waveform data for {WaveformSourceName(source)}. The channel may be off, there may be no new acquisition queued, or the acquisition is stopped.");
                    }

                    break;
                }

                case DsoCommands.SubEnd:
                {
                    List<RawWaveform> result = [];
                    foreach (WaveformBuilder builder in waves)
                    {
                        if (builder.Samples.Count == 0)
                        {
                            continue;
                        }

                        result.Add(new RawWaveform(builder.Source, [.. builder.Samples], builder.DeclaredLength));
                    }

                    if (result.Count == 0)
                    {
                        throw new DsoNoDataException($"The scope returned no waveform data for {WaveformSourceName(source)}. The channel may be off, or the acquisition is stopped.");
                    }

                    return result;
                }
            }
        }
    }

    public byte[] ReadFile(string path, double timeoutSeconds = 30.0)
    {
        byte[] payload = new byte[1 + Encoding.UTF8.GetByteCount(path)];
        payload[0] = 0x00;
        Encoding.UTF8.GetBytes(path, payload.AsSpan(1));
        return ChunkedRequest(DsoCommands.ReadFile, payload, timeoutSeconds, strictChecksum: true);
    }

    public byte[] ReadScreenshotRaw(double timeoutSeconds = 30.0)
    {
        // The firmware checksums the live framebuffer after sending, so a redraw can legitimately invalidate it.
        byte[] raw = ChunkedRequest(DsoCommands.Screenshot, [], timeoutSeconds, strictChecksum: false);
        if (raw.Length != Models.Screenshot.Rgb565ByteLength)
        {
            throw new DsoProtocolException($"Scope returned {raw.Length} screenshot bytes; expected {Models.Screenshot.Rgb565ByteLength} (800x480 RGB565).");
        }

        return raw;
    }

    public Screenshot ReadScreenshot(double timeoutSeconds = 30.0) => Screenshot.FromRgb565(ReadScreenshotRaw(timeoutSeconds), DateTimeOffset.Now);

    private byte[] ChunkedRequest(byte command, byte[] payload, double timeoutSeconds, bool strictChecksum, int retries = 2, double firstTimeoutSeconds = 2.0)
    {
        for (int attempt = 0; ; attempt++)
        {
            Send(command, payload);
            using MemoryStream data = new();
            bool gotAny = false;
            long deadline = Stopwatch.GetTimestamp() + MsToTicks(firstTimeoutSeconds * 1000.0);
            try
            {
                while (true)
                {
                    double remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
                    if (remainingMs <= 0)
                    {
                        throw new DsoTimeoutException($"Timed out waiting for the data stream for command 0x{command:X2}.");
                    }

                    DsoPacket packet = ReceivePacket(Math.Max(50, remainingMs));
                    if (packet.RequestCommand != command || packet.Payload.Length == 0)
                    {
                        continue;
                    }

                    gotAny = true;
                    deadline = Stopwatch.GetTimestamp() + MsToTicks(timeoutSeconds * 1000.0);
                    byte[] response = packet.Payload;
                    byte sub = response[0];
                    if (sub == DsoCommands.SubData)
                    {
                        data.Write(response, 1, response.Length - 1);
                    }
                    else if (sub == DsoCommands.SubEnd)
                    {
                        if (strictChecksum && response.Length > 1)
                        {
                            byte expected = response[1];
                            int sum = 0;
                            foreach (byte value in data.GetBuffer().AsSpan(0, (int)data.Length))
                            {
                                sum += value;
                            }

                            if ((byte)sum != expected)
                            {
                                throw new DsoChecksumException($"Transfer checksum mismatch for command 0x{command:X2}: expected 0x{expected:X2}, computed 0x{(byte)sum:X2}.");
                            }
                        }

                        return data.ToArray();
                    }
                }
            }
            catch (DsoTimeoutException)
            {
                if (gotAny || attempt >= retries)
                {
                    throw;
                }

                _transport.Drain(100);
            }
        }
    }

    private static string WaveformSourceName(int source) => source switch
    {
        DsoCommands.SourceCh1 => "CH1",
        DsoCommands.SourceCh2 => "CH2",
        DsoCommands.SourceCh1OrCh2 => "CH1/CH2",
        DsoCommands.SourceMath => "MATH",
        DsoCommands.SourceAll => "all channels",
        _ => $"source {source}",
    };

    private void EnforceGap()
    {
        if (_minGapMs <= 0 || _lastIoTicks == 0)
        {
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _lastIoTicks) * 1000.0 / Stopwatch.Frequency;
        double remaining = _minGapMs - elapsedMs;
        if (remaining > 0)
        {
            Thread.Sleep((int)Math.Ceiling(remaining));
        }
    }

    private static long MsToTicks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _transport.Dispose();
    }

    private sealed class WaveformBuilder(int source, int declaredLength)
    {
        public int Source { get; } = source;
        public int DeclaredLength { get; } = declaredLength;
        public List<sbyte> Samples { get; } = [];
    }
}
