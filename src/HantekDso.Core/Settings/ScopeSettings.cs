namespace HantekDso.Core.Settings;

/// <summary>Immutable decoded snapshot of the scope's 208-byte settings block.</summary>
public sealed class ScopeSettings
{
    private readonly Dictionary<string, long> _values;

    public ScopeSettings(byte[] raw, SettingsLayout? layout = null)
    {
        Layout = layout ?? SettingsLayout.Default;
        Raw = (byte[])raw.Clone();
        _values = new Dictionary<string, long>(Layout.Fields.Count, StringComparer.OrdinalIgnoreCase);
        foreach (SettingsField field in Layout.Fields)
        {
            if (field.Offset + field.Size > Raw.Length)
            {
                break;
            }

            _values[field.Name] = Layout.ReadField(Raw, field);
        }
    }

    public SettingsLayout Layout { get; }
    public byte[] Raw { get; }
    public IReadOnlyDictionary<string, long> Values => _values;

    public long this[string name] => _values.TryGetValue(name, out long value)
        ? value
        : throw new KeyNotFoundException($"Field '{name}' is not present in the settings block.");

    public long Get(string name, long defaultValue = 0) => _values.TryGetValue(name, out long value) ? value : defaultValue;
    public int GetInt(string name, int defaultValue = 0) => (int)Get(name, defaultValue);
    public bool Has(string name) => _values.ContainsKey(name);

    /// <summary>Packs the current block with the requested field values, validating ranges.</summary>
    public byte[] Encode(IReadOnlyDictionary<string, long> changes)
    {
        byte[] buffer = (byte[])Raw.Clone();
        foreach ((string name, long value) in changes)
        {
            SettingsField field = Layout.GetField(name);
            Layout.WriteField(buffer, field, value);
        }

        return buffer;
    }

    public byte[] Encode(params (string Name, long Value)[] changes)
    {
        byte[] buffer = (byte[])Raw.Clone();
        foreach ((string name, long value) in changes)
        {
            Layout.WriteField(buffer, Layout.GetField(name), value);
        }

        return buffer;
    }

    // ---- channel helpers -------------------------------------------------

    public bool ChannelEnabled(int channel) => Get($"VERT-CH{CheckChannel(channel)}-DISP") != 0;

    public int ProbeIndex(int channel) => (int)Math.Clamp(Get($"VERT-CH{CheckChannel(channel)}-PROBE"), 0, ScopeTables.ProbeFactors.Length - 1);

    public int ProbeFactor(int channel) => ScopeTables.ProbeFactors[ProbeIndex(channel)];

    public int VoltsPerDivIndex(int channel) => (int)Get($"VERT-CH{CheckChannel(channel)}-VB");

    public double RawVoltsPerDiv(int channel)
    {
        int index = VoltsPerDivIndex(channel);
        return index >= 0 && index < ScopeTables.VoltsPerDiv.Length ? ScopeTables.VoltsPerDiv[index] : 1.0;
    }

    /// <summary>Effective scale at the BNC, including the probe factor.</summary>
    public double VoltsPerDiv(int channel) => RawVoltsPerDiv(channel) * ProbeFactor(channel);

    public int PositionCounts(int channel) => (int)Get($"VERT-CH{CheckChannel(channel)}-POS");

    /// <summary>Vertical screen offset in volts (positive moves the trace up).</summary>
    public double OffsetVolts(int channel) => PositionCounts(channel) * VoltsPerDiv(channel) / ScopeTables.CountsPerDivision;

    public int CouplingIndex(int channel) => (int)Get($"VERT-CH{CheckChannel(channel)}-COUP");
    public bool BandwidthLimit20MHz(int channel) => Get($"VERT-CH{CheckChannel(channel)}-20MHZ") != 0;

    // ---- horizontal / acquisition ---------------------------------------

    public int TimebaseIndex => (int)Get("HORIZ-TB");
    public double ScreenDivisions => Get("CONTROL-DISP-MENU", 1) == 1 ? 16.0 : 19.2;

    public double SecondsPerDiv()
    {
        int index = TimebaseIndex;
        return index >= 0 && index < ScopeTables.TimebaseSecondsPerDiv.Length ? ScopeTables.TimebaseSecondsPerDiv[index] : 1.0;
    }

    public double HorizontalOffsetSeconds => Get("HORIZ-TRIGTIME") * 1e-12;

    public double PointsPerDiv(int? sampleCount = null)
    {
        if (sampleCount is > 0)
        {
            return sampleCount.Value / ScreenDivisions;
        }

        return Get("ACQURIE-STORE-DEPTH") switch
        {
            2 => 400.0,
            4 => 800.0,
            _ => 200.0,
        };
    }

    public double SampleInterval(int sampleCount) => SecondsPerDiv() / PointsPerDiv(sampleCount);

    /// <summary>Number of points in the complete acquisition record: 4,000 / 20,000 / 40,000 (or 0 if the depth is not a stock value).</summary>
    public int NominalRecordPoints => StoreDepthValue switch
    {
        0 => 4000,
        2 => 20000,
        4 => 40000,
        _ => 0,
    };

    /// <summary>Number of points in the on-screen window (16 or 19.2 divisions at the current depth).</summary>
    public int OnScreenWindowPoints =>
        (int)Math.Round(PointsPerDiv() * ScreenDivisions, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Index in the full acquisition record where the on-screen window starts. The record is centred
    /// on the trigger; HORIZ-TRIGTIME shifts the displayed window by offset / sample interval.
    /// </summary>
    public int WindowStartIndex(int recordPoints)
    {
        int window = OnScreenWindowPoints;
        if (recordPoints <= 0 || window <= 0)
        {
            return 0;
        }

        double dt = SecondsPerDiv() / PointsPerDiv();
        double offsetSamples = dt > 0 ? HorizontalOffsetSeconds / dt : 0;
        int start = (int)Math.Round((recordPoints - window) / 2.0 + offsetSamples, MidpointRounding.AwayFromZero);
        return Math.Clamp(start, 0, Math.Max(0, recordPoints - window));
    }

    /// <summary>Sample times in seconds relative to the trigger point.</summary>
    public double[] TimeAxis(int sampleCount)
    {
        double[] time = new double[sampleCount];
        if (sampleCount == 0)
        {
            return time;
        }

        double ppd = PointsPerDiv(sampleCount);
        double secPerDiv = SecondsPerDiv();
        double offset = HorizontalOffsetSeconds;
        for (int i = 0; i < sampleCount; i++)
        {
            time[i] = ((i - sampleCount / 2.0) / ppd) * secPerDiv + offset;
        }

        return time;
    }

    public int AcquireModeIndex => (int)Get("ACQURIE-MODE");
    public int AveragesIndex => (int)Get("ACQURIE-AVG-CNT");
    public int StoreDepthValue => (int)Get("ACQURIE-STORE-DEPTH");
    public int AcquireTypeIndex => (int)Get("ACQURIE-TYPE");
    public int MenuId => (int)Get("CONTROL-MENUID");
    public bool SideMenuVisible => Get("CONTROL-DISP-MENU", 1) == 1;

    public int? AveragesCount => AcquireModeIndex == 2 && AveragesIndex >= 0 && AveragesIndex < ScopeTables.Averages.Length
        ? ScopeTables.Averages[AveragesIndex]
        : null;

    // ---- trigger ---------------------------------------------------------

    public int TriggerStateValue => (int)Get("TRIG-STATE");
    public string TriggerStateText => ScopeTables.TriggerStateText(TriggerStateValue);

    /// <summary>
    /// Both 0 and 5 mean Stop. Real DSO5072P hardware was observed reporting 5 after a
    /// single-shot capture (the upstream table maps both values to "Stop").
    /// </summary>
    public bool IsStopped => TriggerStateValue is 0 or 5;
    public int TriggerTypeIndex => (int)Get("TRIG-TYPE");
    public int TriggerSourceIndex => (int)Get("TRIG-SRC");
    public int TriggerModeIndex => (int)Get("TRIG-MODE");
    public int TriggerCouplingIndex => (int)Get("TRIG-COUP");
    public int TriggerLevelCounts => (int)Get("TRIG-VPOS");
    public int EdgeSlopeIndex => (int)Get("TRIG-EDGE-SLOPE");
    public double TriggerHoldoffSeconds => Get("TRIG-HOLDTIME") * 1e-12;

    /// <summary>Hardware frequency counter in Hz (the wire field is millihertz).</summary>
    public double TriggerFrequencyHz => Get("TRIG-FREQUENCY") / 1000.0;

    public int? TriggerChannel => TriggerSourceIndex is 0 or 1 ? TriggerSourceIndex + 1 : null;

    public double? TriggerLevelVolts
    {
        get
        {
            int? channel = TriggerChannel;
            return channel is null ? null : CountsToVolts(channel.Value, TriggerLevelCounts);
        }
    }

    // ---- conversions -----------------------------------------------------

    public double CountsToVolts(int channel, double counts) =>
        (counts - PositionCounts(channel)) * VoltsPerDiv(channel) / ScopeTables.CountsPerDivision;

    public int VoltsToCounts(int channel, double volts)
    {
        double raw = volts * ScopeTables.CountsPerDivision / VoltsPerDiv(channel) + PositionCounts(channel);
        return Math.Clamp((int)Math.Round(raw, MidpointRounding.AwayFromZero), -250, 250);
    }

    public double[] ToVolts(int channel, ReadOnlySpan<sbyte> samples)
    {
        double[] volts = new double[samples.Length];
        double vdiv = VoltsPerDiv(channel);
        int pos = PositionCounts(channel);
        for (int i = 0; i < samples.Length; i++)
        {
            volts[i] = (samples[i] - pos) * vdiv / ScopeTables.CountsPerDivision;
        }

        return volts;
    }

    public double[] CountsToVolts(int channel, ReadOnlySpan<double> counts)
    {
        double[] volts = new double[counts.Length];
        double vdiv = VoltsPerDiv(channel);
        int pos = PositionCounts(channel);
        for (int i = 0; i < counts.Length; i++)
        {
            volts[i] = (counts[i] - pos) * vdiv / ScopeTables.CountsPerDivision;
        }

        return volts;
    }

    public static int CheckChannel(int channel) =>
        channel is 1 or 2 ? channel : throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel must be 1 or 2.");
}
