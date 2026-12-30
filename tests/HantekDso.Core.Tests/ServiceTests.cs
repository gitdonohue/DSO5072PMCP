using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Services;
using HantekDso.Core.Settings;
using HantekDso.Core.Simulator;
using HantekDso.Core.Transport;

namespace HantekDso.Core.Tests;

public class ServiceTests
{
    private static async Task<(ScopeService Service, SimulatedScope Scope)> ConnectedAsync()
    {
        SimulatedScope scope = new();
        ScopeService service = new(deviceId => new SimulatorTransport(scope));
        await service.ConnectAsync("simulator");
        return (service, scope);
    }

    [Fact]
    public async Task Connect_Capture_Disconnect()
    {
        await using ScopeService service = new();
        Assert.Equal(ConnectionState.Disconnected, service.State);
        await Assert.ThrowsAsync<DsoNotConnectedException>(() => service.CaptureWaveformAsync());

        ScopeSettings settings = await service.ConnectAsync("simulator");
        Assert.True(service.IsConnected);
        Assert.Equal(ConnectionState.Connected, service.State);
        Assert.True(service.Connection!.IsSimulated);
        Assert.Equal("Trig'd", settings.TriggerStateText);

        var snapshot = await service.CaptureWaveformAsync(4, allowScreenFallback: true, origin: "test");
        Assert.False(snapshot.Approximate);
        Assert.Equal("cap-0001", snapshot.CaptureId);
        Assert.Equal(2, snapshot.Traces.Count);

        var ch1 = snapshot.Traces.Single(t => t.Label == "CH1");
        Assert.Equal(1, ch1.Channel);
        Assert.Equal(3200, ch1.TimeSeconds.Length);
        Assert.InRange(ch1.Measurements!.Vpp, 5.99, 6.01);
        Assert.InRange(ch1.Measurements.FrequencyHz!.Value, 998, 1002);

        var ch2 = snapshot.Traces.Single(t => t.Label == "CH2");
        Assert.InRange(ch2.Measurements!.Vpp, 3.1, 3.4);
        Assert.InRange(ch2.Measurements.Mean, 1.0, 1.16);
        Assert.InRange(ch2.Measurements.FrequencyHz!.Value, 998, 1002);

        var status = service.GetStatusSnapshot();
        Assert.True(status.Connected);
        Assert.Equal(snapshot.CaptureId, status.LastCaptureId);
        Assert.Equal("cap-0001", service.LastCapture!.CaptureId);

        await service.DisconnectAsync();
        Assert.False(service.IsConnected);
        Assert.Null(service.CurrentSettings);
        Assert.Null(service.LastCapture);
        await Assert.ThrowsAsync<DsoNotConnectedException>(() => service.ReadSettingsAsync());
    }

    [Fact]
    public async Task ChannelUpdates_PreserveEffectiveScaleAndApplyValues()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            ScopeSettings updated = await service.SetChannelAsync(1, new ChannelUpdate(VoltsPerDiv: 2.0, Coupling: "AC", BandwidthLimit20MHz: true, OffsetVolts: 2.0));
            Assert.Equal(2.0, updated.VoltsPerDiv(1), 6);
            Assert.Equal(10, updated.ProbeFactor(1));
            Assert.Equal(1, updated.CouplingIndex(1));
            Assert.True(updated.BandwidthLimit20MHz(1));
            Assert.Equal(25, updated.PositionCounts(1)); // +2 V at 2 V/div = 1 division = 25 counts

            // Changing the probe alone should keep the 2 V/div effective scale.
            ScopeSettings probed = await service.SetChannelAsync(1, new ChannelUpdate(ProbeFactor: 1));
            Assert.Equal(1, probed.ProbeFactor(1));
            Assert.Equal(2.0, probed.VoltsPerDiv(1), 6);
            Assert.Equal(10, probed.VoltsPerDivIndex(1));

            // Simultaneous probe + volts/div.
            ScopeSettings both = await service.SetChannelAsync(1, new ChannelUpdate(ProbeFactor: 100, VoltsPerDiv: 5.0));
            Assert.Equal(100, both.ProbeFactor(1));
            Assert.Equal(5.0, both.VoltsPerDiv(1), 6);
            Assert.Equal(5, both.VoltsPerDivIndex(1)); // 0.05 V/div * 100

            ScopeSettings disabled = await service.SetChannelAsync(2, new ChannelUpdate(Enabled: false));
            Assert.False(disabled.ChannelEnabled(2));
            var snapshot = await service.CaptureWaveformAsync(4, true, 15, "test");
            Assert.Single(snapshot.Traces);
            Assert.Equal("CH1", snapshot.Traces[0].Label);

            await Assert.ThrowsAnyAsync<ArgumentException>(() => service.SetChannelAsync(3, new ChannelUpdate(Enabled: true)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetChannelAsync(1, new ChannelUpdate(ProbeFactor: 7)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetChannelAsync(1, new ChannelUpdate(Coupling: "XYZ")));
        }
    }

    [Fact]
    public async Task TriggerAndAcquisitionUpdates_WorkThroughService()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            ScopeSettings t = await service.SetTriggerAsync(new TriggerUpdate(Source: "CH2", Slope: "Falling", Coupling: "AC", LevelVolts: 1.5, Mode: "Normal", HoldoffSeconds: 0.000001));
            Assert.Equal(1, t.TriggerSourceIndex);
            Assert.Equal(1, t.EdgeSlopeIndex);
            Assert.Equal(1, t.TriggerCouplingIndex);
            Assert.Equal(1, t.TriggerModeIndex);
            Assert.InRange(t.TriggerLevelVolts!.Value, 1.4, 1.6);
            Assert.Equal(1e-6, t.TriggerHoldoffSeconds, 12);
            Assert.True(t.SideMenuVisible);

            ScopeSettings level = await service.SetTriggerLevelVoltsAsync(0.5);
            Assert.InRange(level.TriggerLevelVolts!.Value, 0.4, 0.6);

            await Assert.ThrowsAsync<ArgumentException>(() => service.SetTriggerAsync(new TriggerUpdate(Source: "EXT", LevelVolts: 1.0)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetTriggerAsync(new TriggerUpdate(Mode: "Bogus")));

            ScopeSettings tb = await service.SetTimebaseSecondsAsync(0.0004);
            Assert.Equal(16, tb.TimebaseIndex);
            Assert.Equal(0.0004, tb.SecondsPerDiv(), 9);
            ScopeSettings tb2 = await service.SetTimebaseIndexAsync(15);
            Assert.Equal(15, tb2.TimebaseIndex);

            ScopeSettings acq = await service.SetAcquisitionAsync(new AcquisitionUpdate(Mode: "Average", Averages: 32, MemoryDepth: "20K"));
            Assert.Equal(2, acq.AcquireModeIndex);
            Assert.Equal(32, acq.AveragesCount);
            Assert.Equal(2, acq.StoreDepthValue);
        }
    }

    [Fact]
    public async Task AcquisitionValidation_RejectsAveragesWithoutAverageMode()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetAcquisitionAsync(new AcquisitionUpdate(Mode: "Normal", Averages: 16)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetAcquisitionAsync(new AcquisitionUpdate(Averages: 12)));
            await Assert.ThrowsAsync<ArgumentException>(() => service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "128K")));
        }
    }

    [Fact]
    public async Task MenuVisibility_AndKeyPress_AreSupported()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            ScopeSettings hidden = await service.SetMenuVisibleAsync(false);
            Assert.False(hidden.SideMenuVisible);
            Assert.Equal(19.2, hidden.ScreenDivisions, 6);
            var snapshot = await service.CaptureWaveformAsync(4, true, 15, "test");
            Assert.Equal(3840, snapshot.Traces[0].TimeSeconds.Length);

            ScopeSettings shown = await service.SetMenuVisibleAsync(true);
            Assert.True(shown.SideMenuVisible);

            ScopeSettings keyed = await service.PressKeyAsync("HZ-TBADD-KEY");
            Assert.Equal(16, keyed.TimebaseIndex);
        }
    }

    [Fact]
    public async Task Control_SinglePollAndRun_BehaveAsExpected()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            ControlResult single = await service.ControlAsync("single", waitForStopMs: 500);
            Assert.True(single.Completed);
            Assert.True(single.Stopped);
            Assert.True(service.CurrentSettings!.IsStopped);

            var before = service.LastCapture;
            var afterPoll = await service.PollAsync();
            Assert.True(service.CurrentSettings!.IsStopped);
            Assert.Null(afterPoll); // stopped: polling must not produce a new capture

            ControlResult run = await service.ControlAsync("run");
            Assert.True(run.Completed);
            Assert.False(run.Stopped);
            Assert.False(service.CurrentSettings!.IsStopped);

            var polled = await service.PollAsync();
            Assert.NotNull(polled);
            Assert.Equal("live-poll", polled!.Origin);

            ControlResult stop = await service.ControlAsync("stop");
            Assert.True(stop.Stopped);
            Assert.True(service.CurrentSettings!.IsStopped);

            ControlResult autoset = await service.ControlAsync("autoset");
            Assert.True(autoset.Completed);
            Assert.False(service.CurrentSettings!.IsStopped);
            ControlResult force = await service.ControlAsync("force_trigger");
            Assert.True(force.Completed);
            ControlResult half = await service.ControlAsync("trigger_50");
            Assert.True(half.Completed);

            await Assert.ThrowsAsync<ArgumentException>(() => service.ControlAsync("explode"));
        }
    }

    [Fact]
    public async Task ScreenshotFallback_ProducesApproximateTraces()
    {
        var (service, scope) = await ConnectedAsync();
        await using (service)
        {
            scope.RefuseWaveformReads = true;
            var snapshot = await service.CaptureWaveformAsync(4, allowScreenFallback: true, origin: "test");

            Assert.True(snapshot.Approximate);
            Assert.Equal("screen-fallback", snapshot.Origin);
            Assert.Equal(2, snapshot.Traces.Count);
            var ch1 = snapshot.Traces.Single(t => t.Label == "CH1");
            Assert.Equal(3200, ch1.TimeSeconds.Length);
            Assert.InRange(ch1.Measurements!.Vpp, 5.55, 6.45); // screen resolution is ~0.03 div (~0.03 V at 1 V/div)
            Assert.InRange(ch1.Measurements.FrequencyHz!.Value, 950, 1050);
            var ch2 = snapshot.Traces.Single(t => t.Label == "CH2");
            Assert.InRange(ch2.Measurements!.Vpp, 2.8, 3.8);
            Assert.NotNull(service.LastScreenshot);
            Assert.NotNull(service.LastScreenshotAt);
        }
    }

    [Fact]
    public async Task ScreenshotSaveAndCsvExport_WriteFiles()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "opencode", "hantek-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var screenshot = await service.ReadScreenshotAsync();
                Assert.Equal(800 * 480 * 3, screenshot.Rgb.Length);
                string pngPath = Path.Combine(tempDir, "screen.png");
                string savedPng = await service.SaveScreenshotPngAsync(pngPath);
                Assert.Equal(pngPath, savedPng);
                byte[] png = await File.ReadAllBytesAsync(pngPath);
                Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

                await service.CaptureWaveformAsync(4, true, 15, "test");
                string csvPath = Path.Combine(tempDir, "wave.csv");
                string? savedCsv = service.ExportLastWaveformCsv(csvPath);
                Assert.Equal(csvPath, savedCsv);
                string[] lines = await File.ReadAllLinesAsync(csvPath);
                Assert.Equal("time_s,CH1_V,CH2_V", lines[0]);
                Assert.Equal(3201, lines.Length);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConcurrentOperations_AreSerialized()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            Task<ScopeSettings>[] reads = Enumerable.Range(0, 6).Select(_ => service.ReadSettingsAsync()).ToArray();
            await Task.WhenAll(reads);
            Assert.All(reads, r => Assert.Equal(15, r.Result.TimebaseIndex));

            Task<WaveformSnapshot>[] captures = Enumerable.Range(0, 4).Select(_ => service.CaptureWaveformAsync(4, true, 15, "concurrent")).ToArray();
            await Task.WhenAll(captures);
            Assert.All(captures, c => Assert.False(c.Result.Approximate));
            // Polling must not deadlock or corrupt state while other operations queue.
            var poll = await service.PollAsync();
            Assert.NotNull(poll);
        }
    }

    [Fact]
    public async Task Activity_IsRecordedAndBounded()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            List<ActivityEntry> entries = [];
            service.ActivityLogged += (_, entry) => entries.Add(entry);
            await service.SetChannelAsync(1, new ChannelUpdate(Enabled: true));
            await service.SetMenuVisibleAsync(false);
            await service.SetMenuVisibleAsync(true);
            Assert.NotEmpty(entries);
            Assert.Contains(entries, e => e.Message.Contains("CH1:"));
            Assert.All(entries, e => Assert.True(e.Sequence > 0));
            Assert.True(service.ActivityCount >= entries.Count);
        }
    }
}
