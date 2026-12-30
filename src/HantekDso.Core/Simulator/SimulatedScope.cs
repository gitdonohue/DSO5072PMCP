using HantekDso.Core.Client;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Settings;

namespace HantekDso.Core.Simulator;

/// <summary>
/// Behavioural simulator for a DSO5072P. It speaks the real framed protocol at the byte
/// boundary, so the production DsoClient, ScopeService, app and MCP tools all exercise the
/// same code paths as with hardware. CH1 is a 1 kHz / 6 Vpp sine and CH2 a 1 kHz / 3.3 Vpp
/// square centred on +1 V.
/// </summary>
public sealed partial class SimulatedScope
{
    private const int SettingsSize = 208;
    private readonly SettingsLayout _layout = SettingsLayout.Default;
    private readonly byte[] _settings = new byte[SettingsSize];
    private readonly object _sync = new();
    private long _acquisitionSeed;
    private long _frozenSeed;
    private bool _frozen;

    public SimulatedScope()
    {
        ResetDefaults();
    }

    /// <summary>Test hook: when true, waveform reads report no data (as a stopped scope does).</summary>
    public bool RefuseWaveformReads { get; set; }

    /// <summary>
    /// Test hook: when true, "all channels" waveform reads return only one channel at a time,
    /// alternating CH1 and CH2, as observed on a free-running physical DSO5072P.
    /// </summary>
    public bool SingleChannelPerAllReads { get; set; }

    /// <summary>
    /// Test hook: when true, "all channels" waveform reads report no data while explicit
    /// single-channel reads still work (observed on hardware at 40K depth).
    /// </summary>
    public bool FailCombinedReads { get; set; }

    private long _partialAllReadCounter;

    public byte[] GetSettingsBytes()
    {
        lock (_sync)
        {
            return (byte[])_settings.Clone();
        }
    }

    public IReadOnlyList<byte[]> HandleRequest(DsoPacket request)
    {
        lock (_sync)
        {
            return HandleRequestCore(request);
        }
    }

    private List<byte[]> HandleRequestCore(DsoPacket request)
    {
        List<byte[]> replies = [];
        byte marker = request.Marker;
        if (request.Marker != DsoFrame.MarkNormal)
        {
            // The factory/debug protocol is deliberately not implemented.
            replies.Add(DsoFrame.Build((byte)(request.Command | 0x80), "ERR unsupported simulator command"u8.ToArray(), marker));
            return replies;
        }

        switch (request.Command)
        {
            case DsoCommands.Echo:
                replies.Add(DsoFrame.Build(0x80, request.Payload, marker));
                break;

            case DsoCommands.ReadSettings:
                replies.Add(DsoFrame.Build(0x81, (byte[])_settings.Clone(), marker));
                break;

            case DsoCommands.WriteSettings:
                replies.Add(HandleWriteSettings(request.Payload, marker));
                break;

            case DsoCommands.ReadWaveform when request.Payload.Length >= 2 && request.Payload[0] == 0x00:
                replies.Add(DsoFrame.Build(0x92, [0x01, 0x01], marker));
                break;

            case DsoCommands.ReadWaveform when request.Payload.Length >= 2 && request.Payload[0] == 0x01:
                replies.AddRange(BuildWaveformReply(request.Payload[1], marker));
                break;

            case DsoCommands.ReadFile:
                replies.AddRange(HandleReadFile(request.Payload, marker));
                break;

            case DsoCommands.Lock:
                replies.Add(DsoFrame.Build(0x92, request.Payload.Length >= 2 ? [request.Payload[0], request.Payload[1]] : [0x00], marker));
                break;

            case DsoCommands.Key:
                replies.Add(HandleKey(request.Payload, marker));
                break;

            case DsoCommands.Screenshot:
                replies.AddRange(BuildChunked(0xA0, BuildScreenshotBytes(), marker));
                break;

            case DsoCommands.GetX:
                replies.Add(DsoFrame.Build(0xA1, new byte[7], marker));
                break;

            case DsoCommands.SetX:
                replies.Add(DsoFrame.Build(0x94, [], marker));
                break;

            case DsoCommands.Measure:
                replies.Add(DsoFrame.Build(0xA2, "N/A"u8.ToArray(), marker));
                break;

            default:
                replies.Add(DsoFrame.Build((byte)(request.Command | 0x80), [], marker));
                break;
        }

        return replies;
    }

    // ---- settings block --------------------------------------------------

    private long Get(string name) => _layout.ReadField(_settings, name);

    private int GetInt(string name) => (int)_layout.ReadField(_settings, name);

    private void Set(string name, long value) => _layout.WriteField(_settings, name, value);

    private void ResetDefaults()
    {
        lock (_sync)
        {
            Array.Clear(_settings);
            Set("VERT-CH1-DISP", 1);
            Set("VERT-CH1-VB", 6);      // 0.1 V/div base * 10x probe = 1.00 V/div effective
            Set("VERT-CH1-COUP", 0);
            Set("VERT-CH1-PROBE", 1);
            Set("VERT-CH1-POS", 0);
            Set("VERT-CH2-DISP", 1);
            Set("VERT-CH2-VB", 6);
            Set("VERT-CH2-COUP", 0);
            Set("VERT-CH2-PROBE", 1);
            Set("VERT-CH2-POS", 0);
            Set("TRIG-STATE", 3);
            Set("TRIG-TYPE", 0);
            Set("TRIG-SRC", 0);
            Set("TRIG-MODE", 0);
            Set("TRIG-COUP", 0);
            Set("TRIG-VPOS", 0);
            Set("TRIG-FREQUENCY", 1_000_000); // mHz = 1 kHz
            Set("TRIG-HOLDTIME-MIN", 100_000); // ps
            Set("TRIG-HOLDTIME-MAX", 10_000_000_000_000);
            Set("TRIG-HOLDTIME", 0);
            Set("TRIG-EDGE-SLOPE", 0);
            Set("HORIZ-TB", 15);         // 200 us/div
            Set("HORIZ-TRIGTIME", 0);
            Set("HORIZ-WIN-TB", 15);
            Set("HORIZ-WIN-STATE", 0);
            Set("MATH-DISP", 0);
            Set("ACQURIE-MODE", 0);
            Set("ACQURIE-AVG-CNT", 0);
            Set("ACQURIE-TYPE", 0);
            Set("ACQURIE-STORE-DEPTH", 0);
            Set("CONTROL-MENUID", 0);
            Set("CONTROL-DISP-MENU", 1);
            _frozen = false;
            _acquisitionSeed++;
            _frozenSeed = _acquisitionSeed;
        }
    }

    private byte[] HandleWriteSettings(byte[] payload, byte marker)
    {
        if (payload.Length != SettingsSize)
        {
            return DsoFrame.Build(0x91, [0xFF], marker);
        }

        int depth = payload[_layout.GetField("ACQURIE-STORE-DEPTH").Offset];
        if (depth is not (0 or 2 or 4 or 6 or 7))
        {
            return DsoFrame.Build(0x91, [0xFF], marker);
        }

        // The firmware only applies fields flagged writable; mimic that by copying safe fields.
        foreach (string name in DsoClient.SafeWriteFields)
        {
            SettingsField field = _layout.GetField(name);
            payload.AsSpan(field.Offset, field.Size).CopyTo(_settings.AsSpan(field.Offset, field.Size));
        }

        return DsoFrame.Build(0x91, [0x00], marker);
    }

    // ---- waveform stream -------------------------------------------------

    private bool ChannelHasData(int sourceChannel) => sourceChannel switch
    {
        0 => Get("VERT-CH1-DISP") != 0,
        1 => Get("VERT-CH2-DISP") != 0,
        2 => Get("MATH-DISP") != 0,
        _ => false,
    };

    private List<byte[]> BuildWaveformReply(byte source, byte marker)
    {
        List<byte[]> frames = [];
        if (RefuseWaveformReads)
        {
            if (source == DsoCommands.SourceAll)
            {
                for (int channel = 0; channel <= 2; channel++)
                {
                    frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, (byte)channel], marker));
                }

                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubEnd, source], marker));
            }
            else
            {
                // Real hardware sends only the error frame (no SUB_END) for an empty single-source reply.
                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, source], marker));
            }

            return frames;
        }

        if (source == DsoCommands.SourceAll && FailCombinedReads)
        {
            for (int channel = 0; channel <= 2; channel++)
            {
                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, (byte)channel], marker));
            }

            frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubEnd, source], marker));
            return frames;
        }

        long seed = CurrentOrNextSeed(source);
        if (source == DsoCommands.SourceAll)
        {
            if (SingleChannelPerAllReads)
            {
                int picked = (int)(_partialAllReadCounter++ % 2);
                for (int channel = 0; channel <= 2; channel++)
                {
                    if (channel == picked && ChannelHasData(channel))
                    {
                        AppendChannelStream(frames, channel, source, seed, marker);
                    }
                    else
                    {
                        frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, (byte)channel], marker));
                    }
                }

                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubEnd, source], marker));
                return frames;
            }

            for (int channel = 0; channel <= 2; channel++)
            {
                if (ChannelHasData(channel))
                {
                    AppendChannelStream(frames, channel, source, seed, marker);
                }
                else
                {
                    frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, (byte)channel], marker));
                }
            }
        }
        else
        {
            int channel = source switch
            {
                DsoCommands.SourceCh1 => 0,
                DsoCommands.SourceCh2 => 1,
                DsoCommands.SourceMath => 2,
                DsoCommands.SourceCh1OrCh2 => Get("VERT-CH1-DISP") != 0 ? 0 : 1,
                _ => -1,
            };
            if (channel >= 0 && ChannelHasData(channel))
            {
                AppendChannelStream(frames, channel, source, seed, marker);
                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubEnd, source], marker));
            }
            else
            {
                // Empty single-source reply: error frame only, no SUB_END (matches DSO5072P hardware).
                frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubError, (byte)Math.Max(channel, 0)], marker));
            }

            return frames;
        }

        frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubEnd, source], marker));
        return frames;
    }

    private void AppendChannelStream(List<byte[]> frames, int channel, byte requestSource, long seed, byte marker)
    {
        sbyte[] samples = GenerateChannelSamples(channel, seed);
        int count = samples.Length;
        frames.Add(DsoFrame.Build(0x82, [DsoCommands.SubStart, (byte)(count & 0xFF), (byte)((count >> 8) & 0xFF), (byte)((count >> 16) & 0xFF)], marker));
        const int maxChunk = 10000;
        for (int offset = 0; offset < samples.Length; offset += maxChunk)
        {
            int chunk = Math.Min(maxChunk, samples.Length - offset);
            byte[] payload = new byte[2 + chunk];
            payload[0] = DsoCommands.SubData;
            payload[1] = requestSource;
            for (int i = 0; i < chunk; i++)
            {
                payload[2 + i] = unchecked((byte)samples[offset + i]);
            }

            frames.Add(DsoFrame.Build(0x82, payload, marker));
        }
    }

    private long CurrentOrNextSeed(byte source)
    {
        if (_frozen)
        {
            return _frozenSeed;
        }

        // Vary the acquisition seed per waveform read so live UI polling shows subtle jitter.
        _acquisitionSeed++;
        return _acquisitionSeed;
    }

    private List<byte[]> BuildChunked(byte responseCommand, byte[] data, byte marker)
    {
        List<byte[]> frames = [];
        int sum = 0;
        foreach (byte value in data)
        {
            sum += value;
        }

        const int chunkSize = 10208;
        for (int offset = 0; offset < data.Length; offset += chunkSize)
        {
            int chunk = Math.Min(chunkSize, data.Length - offset);
            byte[] payload = new byte[1 + chunk];
            payload[0] = DsoCommands.SubData;
            Buffer.BlockCopy(data, offset, payload, 1, chunk);
            frames.Add(DsoFrame.Build(responseCommand, payload, marker));
        }

        frames.Add(DsoFrame.Build(responseCommand, [DsoCommands.SubEnd, (byte)(sum & 0xFF)], marker));
        return frames;
    }

    private List<byte[]> HandleReadFile(byte[] payload, byte marker)
    {
        string path = payload.Length > 1 ? System.Text.Encoding.UTF8.GetString(payload, 1, payload.Length - 1).TrimEnd('\0') : string.Empty;
        byte[]? data = null;
        if (path.Replace('\\', '/').EndsWith("/protocol.inf", StringComparison.OrdinalIgnoreCase))
        {
            data = ReadEmbeddedResource("HantekDso.Core.protocol.inf");
        }
        else if (path.Replace('\\', '/').EndsWith("/keyprotocol.inf", StringComparison.OrdinalIgnoreCase))
        {
            data = ReadEmbeddedResource("HantekDso.Core.keyprotocol.inf");
        }
        else if (path.Replace('\\', '/').EndsWith("/sim.txt", StringComparison.OrdinalIgnoreCase))
        {
            data = "Simulated Hantek DSO5072P. CH1: 1 kHz sine, 6 Vpp. CH2: 1 kHz square, 3.3 Vpp, +1 V offset.\n"u8.ToArray();
        }

        if (data is null)
        {
            // Signal a failed checksum so the client sees an error instead of an empty file.
            return [DsoFrame.Build(0x90, [DsoCommands.SubEnd, 0xFF], marker)];
        }

        return BuildChunked(0x90, data, marker);
    }

    private static byte[] ReadEmbeddedResource(string name)
    {
        using Stream stream = typeof(SimulatedScope).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing embedded resource {name}.");
        using MemoryStream memory = new();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // ---- front panel keys ------------------------------------------------

    private byte[] HandleKey(byte[] payload, byte marker)
    {
        if (payload.Length == 0)
        {
            return DsoFrame.Build(0x93, [0], marker);
        }

        int key = payload[0];
        int count = payload.Length > 1 ? Math.Clamp((int)payload[1], 1, 10) : 1;
        for (int i = 0; i < count; i++)
        {
            HandleKeyOnce(key);
        }

        return DsoFrame.Build(0x93, [(byte)Math.Clamp(Get("CONTROL-MENUID"), 0, 255)], marker);
    }

    private void HandleKeyOnce(int key)
    {
        switch (key)
        {
            case 0:
                Set("CONTROL-DISP-MENU", Get("CONTROL-DISP-MENU") == 1 ? 0 : 1);
                break;
            case >= 1 and <= 6:
                HandleSoftKey(key);
                break;
            case 11:
                Set("CONTROL-MENUID", ScopeTables.SaveRecallMenuId);
                break;
            case 12:
                Set("CONTROL-MENUID", 35);
                break;
            case 13:
                Set("CONTROL-MENUID", ScopeTables.AcquireMenuId);
                break;
            case 14:
                Set("CONTROL-MENUID", 21);
                break;
            case 15:
                Set("CONTROL-MENUID", 22);
                break;
            case 16:
                Set("CONTROL-MENUID", 23);
                break;
            case 17:
                ApplyAutoset();
                break;
            case 18:
                SetStopped();
                break;
            case 19:
                if (Get("TRIG-STATE") == 0)
                {
                    SetRunning();
                }
                else
                {
                    SetStopped();
                }

                break;
            case 20:
                break;
            case 21:
                ResetDefaults();
                Set("CONTROL-MENUID", 0);
                break;
            case 22:
                break;
            case 23:
                Set("CONTROL-MENUID", 18);
                break;
            case 24:
                Set("CONTROL-MENUID", 1);
                break;
            case 25:
                Set("VERT-CH1-POS", Math.Clamp(Get("VERT-CH1-POS") - 5, -200, 200));
                break;
            case 26:
                Set("VERT-CH1-POS", Math.Clamp(Get("VERT-CH1-POS") + 5, -200, 200));
                break;
            case 27:
                Set("VERT-CH1-POS", 0);
                break;
            case 28:
                Set("VERT-CH1-VB", Math.Clamp(Get("VERT-CH1-VB") - 1, ScopeTables.MinVoltsPerDivIndex, ScopeTables.VoltsPerDiv.Length - 1));
                break;
            case 29:
                Set("VERT-CH1-VB", Math.Clamp(Get("VERT-CH1-VB") + 1, ScopeTables.MinVoltsPerDivIndex, ScopeTables.VoltsPerDiv.Length - 1));
                break;
            case 30:
                Set("CONTROL-MENUID", 2);
                break;
            case 31:
                Set("VERT-CH2-POS", Math.Clamp(Get("VERT-CH2-POS") - 5, -200, 200));
                break;
            case 32:
                Set("VERT-CH2-POS", Math.Clamp(Get("VERT-CH2-POS") + 5, -200, 200));
                break;
            case 33:
                Set("VERT-CH2-POS", 0);
                break;
            case 34:
                Set("VERT-CH2-VB", Math.Clamp(Get("VERT-CH2-VB") - 1, ScopeTables.MinVoltsPerDivIndex, ScopeTables.VoltsPerDiv.Length - 1));
                break;
            case 35:
                Set("VERT-CH2-VB", Math.Clamp(Get("VERT-CH2-VB") + 1, ScopeTables.MinVoltsPerDivIndex, ScopeTables.VoltsPerDiv.Length - 1));
                break;
            case 36:
                Set("CONTROL-MENUID", 3);
                break;
            case 37:
                Set("HORIZ-TRIGTIME", Get("HORIZ-TRIGTIME") - HorizontalPositionStepPs());
                break;
            case 38:
                Set("HORIZ-TRIGTIME", Get("HORIZ-TRIGTIME") + HorizontalPositionStepPs());
                break;
            case 39:
                Set("HORIZ-TRIGTIME", 0);
                break;
            case 40:
                Set("HORIZ-TB", Math.Clamp(Get("HORIZ-TB") - 1, 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1));
                break;
            case 41:
                Set("HORIZ-TB", Math.Clamp(Get("HORIZ-TB") + 1, 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1));
                break;
            case 42:
                Set("CONTROL-MENUID", ScopeTables.TriggerMenuId);
                break;
            case 43:
                Set("TRIG-VPOS", Math.Clamp(Get("TRIG-VPOS") - 1, -250, 250));
                break;
            case 44:
                Set("TRIG-VPOS", Math.Clamp(Get("TRIG-VPOS") + 1, -250, 250));
                break;
            case 45:
                Set("TRIG-VPOS", 0);
                break;
            case 46:
                ApplyTriggerHalf();
                break;
            case 47:
                SetRunning();
                break;
            case 48:
                break;
            default:
                break;
        }
    }

    private void HandleSoftKey(int key)
    {
        // Real hardware ignores the six side-menu soft keys while the menu is hidden.
        if (GetInt("CONTROL-DISP-MENU") != 1)
        {
            return;
        }

        int menu = GetInt("CONTROL-MENUID");
        switch (menu)
        {
            case ScopeTables.AcquireMenuId:
                if (key == 2)
                {
                    int mode = (GetInt("ACQURIE-MODE") + 1) % 3;
                    Set("ACQURIE-MODE", mode);
                    if (mode != 2)
                    {
                        Set("ACQURIE-AVG-CNT", 0);
                    }
                }
                else if (key == 3)
                {
                    if (GetInt("ACQURIE-MODE") == 2)
                    {
                        Set("ACQURIE-AVG-CNT", (GetInt("ACQURIE-AVG-CNT") + 1) % ScopeTables.Averages.Length);
                    }
                }
                else if (key == 5)
                {
                    int depth = GetInt("ACQURIE-STORE-DEPTH");
                    int next = depth == 0 ? 2 : depth == 2 ? 4 : 0;
                    Set("ACQURIE-STORE-DEPTH", next);
                }
                else if (key == 6)
                {
                    Set("CONTROL-MENUID", 0);
                }

                break;

            case ScopeTables.TriggerMenuId:
                if (key == 1)
                {
                    Set("TRIG-TYPE", (GetInt("TRIG-TYPE") + 1) % ScopeTables.TriggerTypes.Length);
                }
                else if (key == 2)
                {
                    Set("TRIG-SRC", (GetInt("TRIG-SRC") + 1) % ScopeTables.TriggerSources.Length);
                }
                else if (key == 3)
                {
                    Set("TRIG-EDGE-SLOPE", GetInt("TRIG-EDGE-SLOPE") == 0 ? 1 : 0);
                }
                else if (key == 4)
                {
                    Set("TRIG-MODE", GetInt("TRIG-MODE") == 0 ? 1 : 0);
                }
                else if (key == 5)
                {
                    Set("TRIG-COUP", (GetInt("TRIG-COUP") + 1) % ScopeTables.TriggerCouplings.Length);
                }
                else if (key == 6)
                {
                    Set("CONTROL-MENUID", 0);
                }

                break;

            case ScopeTables.SaveRecallMenuId:
                if (key == 3)
                {
                    Set("CONTROL-MENUID", ScopeTables.CsvMenuId);
                }
                else if (key == 6)
                {
                    Set("CONTROL-MENUID", 0);
                }

                break;

            case ScopeTables.CsvMenuId:
                if (key == 6)
                {
                    Set("CONTROL-MENUID", ScopeTables.SaveRecallMenuId);
                }

                break;

            default:
                if (key == 6)
                {
                    Set("CONTROL-MENUID", 0);
                }

                break;
        }
    }

    private void ApplyAutoset()
    {
        for (int channel = 1; channel <= 2; channel++)
        {
            Set($"VERT-CH{channel}-DISP", 1);
            Set($"VERT-CH{channel}-VB", 6);
            Set($"VERT-CH{channel}-PROBE", 1);
            Set($"VERT-CH{channel}-COUP", 0);
            Set($"VERT-CH{channel}-20MHZ", 0);
            Set($"VERT-CH{channel}-POS", 0);
        }

        Set("TRIG-TYPE", 0);
        Set("TRIG-SRC", 0);
        Set("TRIG-EDGE-SLOPE", 0);
        Set("TRIG-MODE", 0);
        Set("TRIG-COUP", 0);
        Set("TRIG-VPOS", 0);
        Set("HORIZ-TB", 15);
        Set("HORIZ-TRIGTIME", 0);
        Set("CONTROL-MENUID", 0);
        SetRunning();
    }

    private void ApplyTriggerHalf()
    {
        int source = GetInt("TRIG-SRC");
        if (source is not (0 or 1))
        {
            return;
        }

        int channel = source + 1;
        double midpointVolts = channel == 1 ? 0.0 : 1.0; // signal midpoints of the simulated inputs
        double vdiv = ScopeTables.VoltsPerDiv[Math.Clamp(GetInt($"VERT-CH{channel}-VB"), 0, ScopeTables.VoltsPerDiv.Length - 1)] * ScopeTables.ProbeFactors[Math.Clamp(GetInt($"VERT-CH{channel}-PROBE"), 0, ScopeTables.ProbeFactors.Length - 1)];
        int pos = (int)Get($"VERT-CH{channel}-POS");
        int counts = (int)Math.Round(midpointVolts / vdiv * ScopeTables.CountsPerDivision + pos, MidpointRounding.AwayFromZero);
        Set("TRIG-VPOS", Math.Clamp(counts, -250, 250));
    }

    private long HorizontalPositionStepPs()
    {
        double secPerDiv = ScopeTables.TimebaseSecondsPerDiv[Math.Clamp(GetInt("HORIZ-TB"), 0, ScopeTables.TimebaseSecondsPerDiv.Length - 1)];
        return (long)Math.Round(secPerDiv * 0.1 * 1e12);
    }

    private void SetRunning()
    {
        Set("TRIG-STATE", 3);
        _frozen = false;
        _acquisitionSeed++;
    }

    private void SetStopped()
    {
        Set("TRIG-STATE", 0);
        _frozenSeed = _acquisitionSeed;
        _frozen = true;
    }
}
