using HantekDso.Core.Client;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Settings;
using HantekDso.Core.Simulator;
using HantekDso.Core.Transport;

namespace HantekDso.Core.Tests;

public class ClientTests
{
    private static (DsoClient Client, SimulatedScope Scope) Create()
    {
        SimulatedScope scope = new();
        DsoClient client = new(new SimulatorTransport(scope));
        return (client, scope);
    }

    [Fact]
    public void Connect_EchoesAndReadsSettings()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.Equal(new byte[] { 0x12, 0x34 }, client.Echo([0x12, 0x34]));
            ScopeSettings settings = client.ReadSettings();
            Assert.Equal(208, settings.Raw.Length);
            Assert.True(settings.ChannelEnabled(1));
            Assert.Equal("Trig'd", settings.TriggerStateText);
        }
    }

    [Fact]
    public void ReadWaveform_AllChannels_ReturnsCalibratedSignals()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            IReadOnlyList<RawWaveform> waves = client.ReadWaveform(DsoCommands.SourceAll);
            Assert.Equal(2, waves.Count);
            Assert.Equal(0, waves[0].Source);
            Assert.Equal(1, waves[1].Source);
            Assert.All(waves, w => Assert.Equal(3200, w.Samples.Length));
            Assert.All(waves, w => Assert.Equal(3200, w.DeclaredLength));
            Assert.Equal(75, waves[0].Samples.Max()); // 3 V at 1 V/div = 3 divisions * 25 counts
            Assert.Equal(-75, waves[0].Samples.Min());
            Assert.True(waves[1].Samples.Max() > waves[1].Samples.Min());
        }
    }

    [Fact]
    public void ReadWaveform_OffChannel_ThrowsNoData()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.True(client.SetFields(new Dictionary<string, long> { ["VERT-CH1-DISP"] = 0 }));
            Assert.Throws<DsoNoDataException>(() => client.ReadWaveform(DsoCommands.SourceCh1));

            IReadOnlyList<RawWaveform> all = client.ReadWaveform(DsoCommands.SourceAll);
            RawWaveform only = Assert.Single(all);
            Assert.Equal(1, only.Source);
        }
    }

    [Fact]
    public void SetFields_AppliesSafeFields_AndRejectsUnsafeFields()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.True(client.SetFields(new Dictionary<string, long>
            {
                ["VERT-CH1-VB"] = 9,
                ["VERT-CH1-COUP"] = 1,
                ["VERT-CH1-POS"] = -25,
                ["TRIG-VPOS"] = 10,
            }));

            ScopeSettings after = client.ReadSettings();
            Assert.Equal(9, after.VoltsPerDivIndex(1));
            Assert.Equal(10.0, after.VoltsPerDiv(1), 6);
            Assert.Equal(1, after.CouplingIndex(1));
            Assert.Equal(-25, after.PositionCounts(1));
            Assert.Equal(10, after.TriggerLevelCounts);

            DsoSafetyException ex = Assert.Throws<DsoSafetyException>(() =>
                client.SetFields(new Dictionary<string, long> { ["HORIZ-TB"] = 20 }));
            Assert.Contains("HORIZ-TB", ex.Message);

            Assert.Throws<DsoSafetyException>(() =>
                client.SetFields(new Dictionary<string, long> { ["ACQURIE-STORE-DEPTH"] = 2 }));

            // force bypasses the client whitelist, but the simulated firmware (like the real one)
            // ignores non-writable fields such as HORIZ-TB when sent via command 0x11.
            Assert.True(client.SetFields(new Dictionary<string, long> { ["HORIZ-TB"] = 17 }, force: true));
            Assert.Equal(15, client.ReadSettings().TimebaseIndex);
        }
    }

    [Fact]
    public void WriteSettings_RejectsUnmappedMemoryDepth()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            byte[] raw = client.ReadSettingsRaw();
            int offset = SettingsLayout.Default.GetField("ACQURIE-STORE-DEPTH").Offset;
            raw[offset] = 3;
            Assert.Throws<DsoSafetyException>(() => client.WriteSettings(raw));
            Assert.Throws<ArgumentException>(() => client.WriteSettings(new byte[10]));
        }
    }

    [Fact]
    public void KeyDrivenSetters_ChangeTimebaseTriggerModeAndAcquisition()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.Equal(16, client.SetTimebase(16));
            Assert.Equal(0.0004, client.ReadSettings().SecondsPerDiv(), 9);

            Assert.Equal(1, client.SetTriggerMode(1));
            Assert.Equal(1, client.ReadSettings().TriggerModeIndex);
            Assert.True(client.ReadSettings().SideMenuVisible, "menu visibility should be restored after trigger mode change");

            Assert.Equal(1, client.SetAcquireMode(1));
            Assert.Equal(1, client.ReadSettings().AcquireModeIndex);
            Assert.Equal(2, client.SetAcquireMode(2));
            Assert.Equal(2, client.ReadSettings().AcquireModeIndex);

            Assert.Equal(3, client.SetAverages(3));
            Assert.Equal(32, client.ReadSettings().AveragesCount);

            Assert.Equal(2, client.SetMemoryDepth(2));
            Assert.Equal(2, client.ReadSettings().StoreDepthValue);
            Assert.Equal(4, client.SetMemoryDepth(4));
            Assert.Equal(4, client.ReadSettings().StoreDepthValue);
            Assert.Equal(0, client.SetMemoryDepth(0));
            Assert.Equal(0, client.ReadSettings().StoreDepthValue);
            Assert.Equal(2, client.ReadSettings().AcquireModeIndex); // the depth helper must not touch acquire mode
            Assert.Equal(32, client.ReadSettings().AveragesCount);
        }
    }

    [Fact]
    public void KeyDrivenSetters_WorkRepeatedlyWhenSideMenuWasHidden()
    {
        // Regression for real DSO5072P behaviour: after a key-driven change restores the side
        // menu to hidden, CONTROL-MENUID keeps pointing at the menu that was used. A second
        // change must re-show that menu (soft keys are ignored while hidden) rather than blindly
        // pressing the menu key again.
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.True(client.SetMenuVisible(false));

            Assert.Equal(1, client.SetTriggerMode(1));
            Assert.Equal(0, client.SetTriggerMode(0));
            ScopeSettings afterTrigger = client.ReadSettings();
            Assert.Equal(0, afterTrigger.TriggerModeIndex);
            Assert.False(afterTrigger.SideMenuVisible);

            Assert.Equal(1, client.SetAcquireMode(1));
            Assert.Equal(2, client.SetAcquireMode(2));
            Assert.Equal(0, client.SetAcquireMode(0));
            ScopeSettings afterAcquire = client.ReadSettings();
            Assert.Equal(0, afterAcquire.AcquireModeIndex);
            Assert.False(afterAcquire.SideMenuVisible);
        }
    }

    [Fact]
    public void SetAverages_RequiresAverageMode()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.Throws<DsoException>(() => client.SetAverages(2));
        }
    }

    [Fact]
    public void MenuHelpers_RestoreVisibilityAndOpenMenus()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            Assert.True(client.MenuVisible());
            Assert.True(client.SetMenuVisible(false));
            Assert.False(client.MenuVisible());
            Assert.True(client.SetMenuVisible(true));

            Assert.Equal(1, client.SetTriggerMode(1));
            Assert.True(client.MenuVisible());

            // Hide menu, change trigger mode, ensure it stays hidden.
            Assert.True(client.SetMenuVisible(false));
            Assert.Equal(0, client.SetTriggerMode(0));
            Assert.False(client.MenuVisible());
        }
    }

    [Fact]
    public void Screenshot_FileAndTextCommands_Work()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            byte[] raw = client.ReadScreenshotRaw();
            Assert.Equal(Screenshot.Rgb565ByteLength, raw.Length);
            Screenshot screenshot = Screenshot.FromRgb565(raw);
            Assert.Equal(800 * 480 * 3, screenshot.Rgb.Length);
            Assert.Contains(screenshot.Rgb, b => b > 200); // bright traces/text exist

            byte[] png = screenshot.ToPng();
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

            string protocol = System.Text.Encoding.UTF8.GetString(client.ReadFile("/protocol.inf"));
            Assert.Contains("[TOTAL]  208", protocol);
            string sim = System.Text.Encoding.UTF8.GetString(client.ReadFile("/sim.txt"));
            Assert.Contains("CH1", sim);
            Assert.Throws<DsoChecksumException>(() => client.ReadFile("/does-not-exist.bin"));

            Assert.Equal("N/A", client.MeasureText(1, 1));
            client.LockPanel(true);
            client.RemoteMode(true);
        }
    }

    [Fact]
    public void PressKey_SimulatesFrontPanel()
    {
        (DsoClient client, _) = Create();
        using (client)
        {
            int menu = client.PressKey("FN-0-KEY");
            Assert.False(client.MenuVisible());
            client.PressKey("HZ-TBADD-KEY");
            Assert.Equal(16, client.ReadSettings().TimebaseIndex);
            client.PressKey("HZ-TBSUB-KEY");
            Assert.Equal(15, client.ReadSettings().TimebaseIndex);
            client.PressKey("VT-CH1-VBADD-KEY");
            Assert.Equal(7, client.ReadSettings().VoltsPerDivIndex(1));
            client.PressKey("VT-CH1-PADD-KEY");
            Assert.Equal(5, client.ReadSettings().PositionCounts(1));
            client.PressKey("CT-SINGLESEQ-KEY");
            Assert.True(client.ReadSettings().IsStopped);
            client.PressKey("CT-RS-KEY");
            Assert.False(client.ReadSettings().IsStopped);
        }
    }

    [Fact]
    public void PacingAndRetry_AreHonoredWithEncodingTransport()
    {
        // A transport that drops the first request simulates the scope's lost first frame.
        DropFirstTransport drop = new(new SimulatorTransport(new SimulatedScope()));
        using (drop)
        {
            DsoClient client = new(drop, new DsoClientOptions(InterRequestGapMs: 0, SettingsWriteSettleMs: 0));
            using (client)
            {
                Assert.True(drop.DroppedFirst);
                Assert.Equal(208, client.ReadSettingsRaw().Length);
            }
        }
    }

    [Fact]
    public void Discovery_ListsSimulator()
    {
        IReadOnlyList<ScopeDeviceInfo> devices = ScopeDeviceCatalog.Discover();
        ScopeDeviceInfo simulator = Assert.Single(devices, d => d.IsSimulated);
        Assert.Equal("simulator", simulator.Id);
        using IScopeTransport transport = ScopeDeviceCatalog.Create("simulator");
        Assert.True(transport.IsSimulated);
        Assert.Throws<DsoConnectionException>(() => ScopeDeviceCatalog.Create("bogus"));
    }

    private sealed class DropFirstTransport : IScopeTransport
    {
        private readonly IScopeTransport _inner;
        private bool _dropped;

        public DropFirstTransport(IScopeTransport inner) => _inner = inner;

        public bool DroppedFirst => _dropped;
        public string Name => _inner.Name;
        public string Description => _inner.Description;
        public bool IsSimulated => _inner.IsSimulated;
        public int InterRequestGapMs => 0;
        public int SettingsWriteSettleMs => 0;
        public int KeyReadbackDelayMs => 0;
        public void Open() => _inner.Open();

        public void Write(ReadOnlySpan<byte> data, int timeoutMs = 2000)
        {
            // DsoClient.Sync probes with echo (cmd 0x00); drop the very first frame to exercise retry.
            if (!_dropped && data.Length >= 4 && data[3] == DsoCommands.Echo)
            {
                _dropped = true;
                return;
            }

            _inner.Write(data, timeoutMs);
        }

        public int Read(Span<byte> buffer, int timeoutMs = 500) => _inner.Read(buffer, Math.Min(timeoutMs, 50));
        public int Drain(int quietMs = 50) => _inner.Drain(quietMs);
        public void Dispose() => _inner.Dispose();
    }
}
