using HantekDso.Core.Settings;
using HantekDso.Core.Simulator;

namespace HantekDso.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void Layout_HasExpectedSizeAndFields()
    {
        SettingsLayout layout = SettingsLayout.Default;
        Assert.Equal(208, layout.Size);
        Assert.Equal(208, layout.DeclaredTotal);
        Assert.True(layout.Fields.Count > 100);
        Assert.True(layout.Contains("VERT-CH1-DISP"));
        Assert.True(layout.Contains("ACQURIE-STORE-DEPTH")); // firmware's spelling
        Assert.True(layout.Contains("CONTROL-DISP-MENU"));
        Assert.Equal(8, layout.GetField("TRIG-FREQUENCY").Size);
        Assert.Equal(2, layout.GetField("VERT-CH1-POS").Size);
    }

    [Fact]
    public void Keys_LoadAll49KeysFromKeyprotocol()
    {
        Assert.Equal(49, ScopeKeys.All.Count);
        Assert.Equal(0, ScopeKeys.Resolve("FN-0-KEY").Code);
        Assert.Equal(18, ScopeKeys.Resolve("CT-SINGLESEQ-KEY").Code);
        Assert.Equal(19, ScopeKeys.Resolve("ct-rs-key").Code);
        Assert.Equal(47, ScopeKeys.Resolve("TG-FORCE-KEY").Code);
        Assert.Equal(19, ScopeKeys.Resolve("19").Code);
        Assert.True(ScopeKeys.Resolve("CT-RS").Code == 19);
        Assert.Throws<HantekDso.Core.Protocol.DsoException>(() => ScopeKeys.Resolve("NOT-A-KEY"));
    }

    [Fact]
    public void Decode_SimulatorDefaults()
    {
        SimulatedScope scope = new();
        ScopeSettings settings = new(scope.GetSettingsBytes());

        Assert.True(settings.ChannelEnabled(1));
        Assert.True(settings.ChannelEnabled(2));
        Assert.Equal(1.0, settings.VoltsPerDiv(1), 6);
        Assert.Equal(10, settings.ProbeFactor(1));
        Assert.Equal(0.1, settings.RawVoltsPerDiv(1), 6);
        Assert.Equal("Trig'd", settings.TriggerStateText);
        Assert.Equal(15, settings.TimebaseIndex);
        Assert.Equal(0.0002, settings.SecondsPerDiv(), 9);
        Assert.Equal(16, settings.ScreenDivisions);
        Assert.Equal(1000.0, settings.TriggerFrequencyHz, 6);
        Assert.Equal(0.0, settings.TriggerLevelVolts!.Value, 6);
        Assert.Equal(1, settings.TriggerChannel);
        Assert.Equal("Edge", ScopeTables.TriggerTypes[settings.TriggerTypeIndex]);
        Assert.Equal("DC", ScopeTables.Coupling[settings.CouplingIndex(1)]);
        Assert.Equal("4K", ScopeFormat.DepthName(settings.StoreDepthValue));
        Assert.True(settings.SideMenuVisible);
    }

    [Theory]
    [InlineData(0, "Stop", true)]
    [InlineData(1, "Ready", false)]
    [InlineData(2, "Auto", false)]
    [InlineData(3, "Trig'd", false)]
    [InlineData(4, "Scan", false)]
    [InlineData(5, "Stop", true)]
    [InlineData(6, "Armed", false)]
    public void TriggerState_ZeroAndFiveBothMeanStopped(int value, string text, bool stopped)
    {
        SimulatedScope scope = new();
        ScopeSettings settings = new(new ScopeSettings(scope.GetSettingsBytes()).Encode(("TRIG-STATE", value)));

        Assert.Equal(value, settings.TriggerStateValue);
        Assert.Equal(text, settings.TriggerStateText);
        Assert.Equal(stopped, settings.IsStopped);
    }

    [Fact]
    public void Encode_HandlesSigned16And64BitFields()
    {
        SimulatedScope scope = new();
        ScopeSettings settings = new(scope.GetSettingsBytes());
        byte[] raw = settings.Encode(("VERT-CH1-POS", -25), ("TRIG-HOLDTIME", 1_000_000_000_000L));
        ScopeSettings updated = new(raw);

        Assert.Equal(-25, updated["VERT-CH1-POS"]);
        Assert.Equal(1_000_000_000_000L, updated["TRIG-HOLDTIME"]);
        Assert.Equal(1.0, updated.TriggerHoldoffSeconds, 9);
        Assert.Throws<KeyNotFoundException>(() => settings.Encode(("NO-SUCH-FIELD", 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Encode(("VERT-CH1-VB", 999)));
    }

    [Fact]
    public void TimebaseTable_MatchesScopeSequence()
    {
        Assert.Equal(32, ScopeTables.TimebaseSecondsPerDiv.Length);
        Assert.Equal(2e-9, ScopeTables.TimebaseSecondsPerDiv[0], 12);
        Assert.Equal(4e-9, ScopeTables.TimebaseSecondsPerDiv[1], 12);
        Assert.Equal(8e-9, ScopeTables.TimebaseSecondsPerDiv[2], 12);
        Assert.Equal(2e-6, ScopeTables.TimebaseSecondsPerDiv[9], 12);
        Assert.Equal(200e-6, ScopeTables.TimebaseSecondsPerDiv[15], 12);
        Assert.Equal(400e-6, ScopeTables.TimebaseSecondsPerDiv[16], 12);
        Assert.Equal(40.0, ScopeTables.TimebaseSecondsPerDiv[31], 9);
        Assert.Equal(15, ScopeTables.NearestTimebaseIndex(0.0002));
        Assert.Equal(16, ScopeTables.NearestTimebaseIndex(0.00039));
        Assert.Equal(31, ScopeTables.NearestTimebaseIndex(50.0));
        Assert.Equal(0, ScopeTables.NearestTimebaseIndex(1e-9));
    }

    [Fact]
    public void VoltsPerDiv_LookupIncludesProbeFactor()
    {
        Assert.Equal(6, ScopeTables.NearestVoltsPerDivIndex(1.0, 10));
        Assert.Equal(8, ScopeTables.NearestVoltsPerDivIndex(0.5, 1));
        Assert.Equal(9, ScopeTables.NearestVoltsPerDivIndex(10.0, 10));
        Assert.Equal(12, ScopeTables.NearestVoltsPerDivIndex(10.0, 1));
        Assert.Equal(1, ScopeTables.MinVoltsPerDivIndex);
        Assert.Equal(13, ScopeTables.VoltsPerDiv.Length);
    }

    [Fact]
    public void TimeAxis_UsesRecordDensityAndTriggerOffset()
    {
        SimulatedScope scope = new();
        ScopeSettings settings = new(scope.GetSettingsBytes());

        double[] time = settings.TimeAxis(3200);
        Assert.Equal(3200, time.Length);
        Assert.Equal(200.0, settings.PointsPerDiv(3200), 6);
        Assert.Equal(1e-6, settings.SampleInterval(3200), 12);
        Assert.Equal(0.0, time[1600], 12);
        Assert.Equal(-1.6e-3, time[0], 9);
        Assert.Equal(1.599e-3, time[3199], 9);

        ScopeSettings shifted = new(settings.Encode(("HORIZ-TRIGTIME", 1_000_000_000L))); // +1 ms
        Assert.Equal(1e-3, shifted.TimeAxis(3200)[1600], 12);
        Assert.Equal(1e-3, shifted.HorizontalOffsetSeconds, 12);
    }

    [Fact]
    public void TimeAxis_HiddenMenuUsesWiderScreenDensity()
    {
        SimulatedScope scope = new();
        ScopeSettings settings = new(scope.GetSettingsBytes());
        ScopeSettings hidden = new(settings.Encode(("CONTROL-DISP-MENU", 0)));

        Assert.Equal(19.2, hidden.ScreenDivisions, 6);
        // 19.2 * 200 = 3840 samples at 4K, i.e. still 200 points/division.
        Assert.Equal(200.0, hidden.PointsPerDiv(3840), 6);
        double[] time = hidden.TimeAxis(3840);
        Assert.Equal(0.0, time[1920], 12);
        Assert.Equal(-0.0002 * 9.6, time[0], 12);
    }

    [Fact]
    public void VoltageConversions_RoundTripAndAccountForPosition()
    {
        SimulatedScope scope = new();
        ScopeSettings baseSettings = new(scope.GetSettingsBytes());
        ScopeSettings settings = new(baseSettings.Encode(("VERT-CH1-POS", 25)));

        Assert.Equal(1.0, settings.VoltsPerDiv(1), 6);
        Assert.Equal(0.0, settings.CountsToVolts(1, 25), 9);
        Assert.Equal(1.0, settings.CountsToVolts(1, 50), 9);
        double[] volts = settings.ToVolts(1, [(sbyte)25, (sbyte)50, (sbyte)0]);
        Assert.Equal(0.0, volts[0], 9);
        Assert.Equal(1.0, volts[1], 9);
        Assert.Equal(-1.0, volts[2], 9);
        Assert.Equal(25, settings.VoltsToCounts(1, 0));
        Assert.Equal(50, settings.VoltsToCounts(1, 1.0));
        Assert.Equal(250, settings.VoltsToCounts(1, 100.0));
        Assert.Equal(-250, settings.VoltsToCounts(1, -100.0));
    }

    [Fact]
    public void Format_SiAndFixed_ProduceReadableValues()
    {
        Assert.Equal("200 µs", ScopeFormat.Si(0.0002, "s").Replace("µs", "µs"));
        Assert.Contains("200", ScopeFormat.Timebase(15));
        Assert.Contains("µs/div", ScopeFormat.Timebase(15));
        Assert.Contains("kHz", ScopeFormat.Si(1000.0, "Hz"));
        Assert.Equal("5.000 V", ScopeFormat.Fixed(5.0, "V"));
        Assert.Equal("1.000 V", ScopeFormat.Fixed(1.0, "V"));
        Assert.Equal("—", ScopeFormat.Fixed(null, "V"));
    }
}
