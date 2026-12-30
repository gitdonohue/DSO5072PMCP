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
    public async Task PartialAllChannelWaveformReads_AreMergedAcrossConsecutiveAcquisitions()
    {
        // A free-running physical DSO5072P can return one channel per "all channels" request.
        // ScopeService must combine consecutive reads so the plot does not flicker between CH1/CH2.
        SimulatedScope scope = new() { SingleChannelPerAllReads = true };
        await using ScopeService service = new(_ => new SimulatorTransport(scope));
        await service.ConnectAsync("simulator");

        WaveformSnapshot snapshot = await service.CaptureWaveformAsync(4, allowScreenFallback: true, timeoutSeconds: 15, origin: "test");

        Assert.False(snapshot.Approximate);
        Assert.True(snapshot.Composite);
        Assert.Equal(2, snapshot.Traces.Count);
        WaveformTrace ch1 = snapshot.Traces.Single(t => t.Label == "CH1");
        WaveformTrace ch2 = snapshot.Traces.Single(t => t.Label == "CH2");
        Assert.InRange(ch1.Measurements!.Vpp, 5.99, 6.01);
        Assert.InRange(ch2.Measurements!.Vpp, 3.1, 3.4);
        Assert.Equal(3200, ch1.TimeSeconds.Length);
        Assert.Equal(3200, ch2.TimeSeconds.Length);

        // When both channels arrive together, the snapshot is not flagged composite.
        scope.SingleChannelPerAllReads = false;
        WaveformSnapshot complete = await service.CaptureWaveformAsync(4, allowScreenFallback: true, timeoutSeconds: 15, origin: "test");
        Assert.False(complete.Composite);
        Assert.Equal(2, complete.Traces.Count);
    }

    [Fact]
    public async Task EmptyCombinedReply_FallsBackToExplicitSingleChannelReads()
    {
        // Observed on hardware at 40K depth: the all-channels command reports no data even
        // though the enabled channel(s) have data; explicit source 0/1 reads still succeed.
        SimulatedScope scope = new() { FailCombinedReads = true };
        await using ScopeService service = new(_ => new SimulatorTransport(scope));
        await service.ConnectAsync("simulator");

        WaveformSnapshot both = await service.CaptureWaveformAsync(4, allowScreenFallback: false, timeoutSeconds: 15, origin: "test");
        Assert.False(both.Approximate);
        Assert.True(both.Composite);
        Assert.Equal(2, both.Traces.Count);
        Assert.Equal(3200, both.Traces[0].TimeSeconds.Length);

        await service.SetChannelAsync(2, new ChannelUpdate(Enabled: false));
        WaveformSnapshot single = await service.CaptureWaveformAsync(4, allowScreenFallback: false, timeoutSeconds: 15, origin: "test");
        Assert.False(single.Approximate);
        WaveformTrace only = Assert.Single(single.Traces);
        Assert.Equal("CH1", only.Label);
        Assert.InRange(only.Measurements!.Vpp, 5.99, 6.01);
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
            Assert.True(disabled.SideMenuVisible); // side menu is hidden only for the guarded 0x11 write, then restored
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
    public async Task MemoryDepthAbove4K_IncreasesDisplayedRecordPointCount()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            ScopeSettings depth20 = await service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "20K"));
            Assert.Equal(2, depth20.StoreDepthValue);
            WaveformSnapshot snapshot20 = await service.CaptureWaveformAsync(4, allowScreenFallback: false, timeoutSeconds: 15, origin: "test");
            Assert.Equal("20K", ScopeFormat.DepthName(snapshot20.Settings.StoreDepthValue));
            Assert.All(snapshot20.Traces, t => Assert.Equal(6400, t.TimeSeconds.Length)); // 400 points/div * 16 divisions

            ScopeSettings depth40 = await service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "40K"));
            Assert.Equal(4, depth40.StoreDepthValue);
            WaveformSnapshot snapshot40 = await service.CaptureWaveformAsync(4, allowScreenFallback: false, timeoutSeconds: 15, origin: "test");
            Assert.Equal("40K", ScopeFormat.DepthName(snapshot40.Settings.StoreDepthValue));
            Assert.All(snapshot40.Traces, t => Assert.Equal(12800, t.TimeSeconds.Length)); // 800 points/div * 16 divisions

            ScopeSettings backTo4K = await service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "4K"));
            Assert.Equal(0, backTo4K.StoreDepthValue);
            WaveformSnapshot snapshot4 = await service.CaptureWaveformAsync(4, allowScreenFallback: false, timeoutSeconds: 15, origin: "test");
            Assert.All(snapshot4.Traces, t => Assert.Equal(3200, t.TimeSeconds.Length));
        }
    }

    [Fact]
    public async Task FullBufferCapture_ReturnsWholeRecordWithWindowSlice_AndResumesRun()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            await service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "20K"));
            FullBufferSnapshot full = await service.CaptureFullBufferAsync("test");

            Assert.Equal("full-0001", full.CaptureId);
            Assert.Equal(20000, full.RecordPoints);
            Assert.Equal(6400, full.WindowPointCount);       // 400 pts/div * 16 divisions
            Assert.Equal(6800, full.WindowStartIndex);      // (20,000 - 6,400) / 2, offset 0
            Assert.Equal(2, full.Traces.Count);
            Assert.All(full.Traces, t => Assert.Equal(20000, t.Samples.Length));
            Assert.Equal(0.0, full.TimeAt(full.RecordPoints / 2), 12);

            // The on-screen window slice carries calibrated data from the full record.
            WaveformSnapshot slice = full.SliceToSnapshot(full.WindowStartIndex, full.WindowPointCount);
            Assert.Equal(2, slice.Traces.Count);
            Assert.All(slice.Traces, t => Assert.Equal(6400, t.TimeSeconds.Length));
            WaveformTrace ch1 = slice.Traces.Single(t => t.Channel == 1);
            Assert.InRange(ch1.Measurements!.Vpp, 5.99, 6.01);
            Assert.InRange(ch1.Measurements.FrequencyHz!.Value, 998, 1002);
            Assert.Equal(-8 * full.Settings.SecondsPerDiv(), ch1.TimeSeconds[0], 9);

            // The scope is put back into Run after a temporary stop.
            ScopeSettings after = await service.ReadSettingsAsync();
            Assert.False(after.IsStopped);
            Assert.Equal(2, after.StoreDepthValue);

            // HORIZ-TRIGTIME shifts the on-screen window through the full record.
            ScopeSettings shifted = await service.PressKeyAsync("HZ-PADD-KEY");
            FullBufferSnapshot full2 = await service.CaptureFullBufferAsync("test");
            Assert.True(full2.WindowStartIndex > full.WindowStartIndex);
            Assert.Equal(shifted.WindowStartIndex(full2.RecordPoints), full2.WindowStartIndex);
        }
    }

    [Fact]
    public async Task FullBufferCapture_40KSingleChannel_AndAlreadyStoppedScopeStaysStopped()
    {
        var (service, _) = await ConnectedAsync();
        await using (service)
        {
            await service.SetChannelAsync(1, new ChannelUpdate(Enabled: false));
            await service.SetAcquisitionAsync(new AcquisitionUpdate(MemoryDepth: "40K"));
            await service.ControlAsync("stop");
            Assert.True(service.CurrentSettings!.IsStopped);

            FullBufferSnapshot full = await service.CaptureFullBufferAsync("test");
            Assert.Equal(40000, full.RecordPoints);
            Assert.Equal(12800, full.WindowPointCount);      // 800 pts/div * 16 divisions
            Assert.Equal(13600, full.WindowStartIndex);     // (40,000 - 12,800) / 2
            FullBufferTrace trace = Assert.Single(full.Traces);
            Assert.Equal("CH2", trace.Label);
            Assert.Equal(40000, trace.Samples.Length);
            Assert.Equal(full.Settings.SecondsPerDiv() / 800.0, full.SampleIntervalSeconds, 12);

            // A scope the user had already stopped is not resumed.
            Assert.True((await service.ReadSettingsAsync()).IsStopped);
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
