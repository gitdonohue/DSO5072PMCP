using System.Text;
using System.Text.Json;
using HantekDso.Core.Services;
using HantekDso.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace HantekDso.Core.Tests;

public class McpToolsTests
{
    private static JsonDocument Parse(string json) => JsonDocument.Parse(json);

    [Fact]
    public async Task Tools_DiscoverConnectCaptureAndScreenshot()
    {
        await using ScopeService service = new();
        McpActivitySink sink = new();
        List<McpToolActivity> reports = [];
        sink.Reported += (_, activity) => reports.Add(activity);
        ScopeMcpTools tools = new(service, sink);

        using (JsonDocument devices = Parse(await tools.ListDevices()))
        {
            Assert.Contains(devices.RootElement.GetProperty("devices").EnumerateArray(), d => d.GetProperty("id").GetString() == "simulator");
        }

        using (JsonDocument status = Parse(await tools.ScopeStatus()))
        {
            Assert.False(status.RootElement.GetProperty("connected").GetBoolean());
        }

        using (JsonDocument connected = Parse(await tools.ConnectScope("simulator")))
        {
            Assert.True(connected.RootElement.GetProperty("connected").GetBoolean());
            Assert.True(connected.RootElement.GetProperty("simulated").GetBoolean());
            Assert.Equal(2, connected.RootElement.GetProperty("settings").GetProperty("channels").GetArrayLength());
            Assert.Equal("Trig'd", connected.RootElement.GetProperty("settings").GetProperty("trigger").GetProperty("state").GetString());
        }

        using (JsonDocument capture = Parse(await tools.CaptureWaveform("ch1", maxPoints: 100, includeSamples: true, allowScreenFallback: true)))
        {
            JsonElement root = capture.RootElement;
            Assert.False(root.GetProperty("approximate").GetBoolean());
            Assert.Equal("ch1", root.GetProperty("source").GetString());
            JsonElement channel = Assert.Single(root.GetProperty("channels").EnumerateArray());
            Assert.Equal("CH1", channel.GetProperty("label").GetString());
            Assert.Equal(3200, channel.GetProperty("pointCount").GetInt32());
            JsonElement samples = channel.GetProperty("samples");
            Assert.Equal(100, samples.GetProperty("returnedPoints").GetInt32());
            Assert.Equal(100, samples.GetProperty("time").GetArrayLength());
            Assert.Equal(100, samples.GetProperty("volts").GetArrayLength());
            JsonElement measurements = channel.GetProperty("measurements");
            Assert.InRange(measurements.GetProperty("vpp").GetDouble(), 5.99, 6.01);
            Assert.InRange(measurements.GetProperty("frequencyHz").GetDouble(), 998, 1002);
        }

        using (JsonDocument capture = Parse(await tools.CaptureWaveform("both", maxPoints: 50, includeSamples: false)))
        {
            JsonElement root = capture.RootElement;
            Assert.Equal(2, root.GetProperty("channels").GetArrayLength());
            Assert.All(root.GetProperty("channels").EnumerateArray(), c => Assert.False(c.TryGetProperty("samples", out _)));
        }

        CallToolResult screenshot = await tools.GetScreenshot(savePng: false);
        Assert.Equal(2, screenshot.Content.Count);
        ImageContentBlock image = Assert.IsType<ImageContentBlock>(screenshot.Content[0]);
        Assert.Equal("image/png", image.MimeType);
        byte[] pngBytes = image.Data.ToArray();
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes[..8]);
        TextContentBlock text = Assert.IsType<TextContentBlock>(screenshot.Content[1]);
        using (JsonDocument metadata = JsonDocument.Parse(text.Text))
        {
            Assert.Equal(800, metadata.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(480, metadata.RootElement.GetProperty("height").GetInt32());
            Assert.True(metadata.RootElement.GetProperty("simulated").GetBoolean());
        }

        Assert.Contains(reports, a => a.Tool == "capture_waveform" && a.Ok);
        Assert.Contains(reports, a => a.Tool == "get_screenshot" && a.Ok);
    }

    [Fact]
    public async Task Tools_ConfigureControlAndDisconnect()
    {
        await using ScopeService service = new();
        ScopeMcpTools tools = new(service);

        await tools.ConnectScope("simulator");

        using (JsonDocument result = Parse(await tools.SetChannel(1, enabled: true, voltsPerDiv: 2.0, coupling: "AC", bandwidthLimit20MHz: true, offsetVolts: 1.0)))
        {
            JsonElement channel = result.RootElement.GetProperty("channel");
            Assert.Equal(2.0, channel.GetProperty("voltsPerDiv").GetDouble(), 6);
            Assert.Equal("AC", channel.GetProperty("coupling").GetString());
            Assert.True(channel.GetProperty("bandwidthLimit20MHz").GetBoolean());
            Assert.Equal(13, channel.GetProperty("offsetCounts").GetInt32());
        }

        using (JsonDocument result = Parse(await tools.SetTrigger(source: "ch1", slope: "Falling", levelVolts: 0.5, mode: "Normal", coupling: "AC")))
        {
            JsonElement trigger = result.RootElement.GetProperty("trigger");
            Assert.Equal("Normal", trigger.GetProperty("mode").GetString());
            Assert.Equal("Falling", trigger.GetProperty("edgeSlope").GetString());
            Assert.Equal("AC", trigger.GetProperty("coupling").GetString());
            Assert.InRange(trigger.GetProperty("levelVolts").GetDouble(), 0.4, 0.6);
        }

        using (JsonDocument result = Parse(await tools.SetTimebase(secondsPerDiv: 0.0004)))
        {
            Assert.Equal(16, result.RootElement.GetProperty("reached").GetProperty("index").GetInt32());
            Assert.Equal(0.0004, result.RootElement.GetProperty("reached").GetProperty("secondsPerDiv").GetDouble(), 9);
        }

        using (JsonDocument result = Parse(await tools.SetAcquisition(mode: "Average", averages: 16, memoryDepth: "20K")))
        {
            JsonElement acq = result.RootElement.GetProperty("acquisition");
            Assert.Equal("Average", acq.GetProperty("mode").GetString());
            Assert.Equal(16, acq.GetProperty("averages").GetInt32());
            Assert.Equal("20K", acq.GetProperty("memoryDepth").GetString());
        }

        using (JsonDocument capture = Parse(await tools.CaptureWaveform("both", maxPoints: 64)))
        {
            Assert.All(capture.RootElement.GetProperty("channels").EnumerateArray(), c => Assert.Equal(6400, c.GetProperty("pointCount").GetInt32()));
        }

        using (JsonDocument control = Parse(await tools.ScopeControl("single", 500)))
        {
            Assert.True(control.RootElement.GetProperty("completed").GetBoolean());
            Assert.True(control.RootElement.GetProperty("stopped").GetBoolean());
            Assert.Equal("Stop", control.RootElement.GetProperty("triggerState").GetString());
        }

        using (JsonDocument control = Parse(await tools.ScopeControl("run")))
        {
            Assert.True(control.RootElement.GetProperty("completed").GetBoolean());
            Assert.False(control.RootElement.GetProperty("stopped").GetBoolean());
        }

        using (JsonDocument key = Parse(await tools.PressKey("HZ-TBSUB-KEY")))
        {
            Assert.Equal("HZ-TBSUB-KEY", key.RootElement.GetProperty("pressed").GetProperty("name").GetString());
            Assert.Equal(15, key.RootElement.GetProperty("settings").GetProperty("timebase").GetProperty("index").GetInt32());
        }

        using (JsonDocument settings = Parse(await tools.GetSettings(includeRawFields: true)))
        {
            Assert.True(settings.RootElement.GetProperty("rawFields").TryGetProperty("VERT-CH1-DISP", out _));
            Assert.Equal(15, settings.RootElement.GetProperty("timebase").GetProperty("index").GetInt32());
        }

        using (JsonDocument disconnected = Parse(await tools.DisconnectScope()))
        {
            Assert.False(disconnected.RootElement.GetProperty("connected").GetBoolean());
        }

        await Assert.ThrowsAsync<McpException>(() => tools.GetSettings());
        await Assert.ThrowsAsync<McpException>(() => tools.ConnectScope("does-not-exist"));
        await Assert.ThrowsAsync<McpException>(() => tools.SetChannel(1));
        await Assert.ThrowsAsync<McpException>(() => tools.SetTrigger());
        await Assert.ThrowsAsync<McpException>(() => tools.SetTimebase());
        await Assert.ThrowsAsync<McpException>(() => tools.SetAcquisition());
        await Assert.ThrowsAsync<McpException>(() => tools.PressKey("NOT-A-KEY"));
    }

    [Fact]
    public async Task ActivitySink_ReportsBothSuccessAndFailure()
    {
        await using ScopeService service = new();
        McpActivitySink sink = new();
        List<McpToolActivity> reports = [];
        sink.Reported += (_, activity) => reports.Add(activity);
        ScopeMcpTools tools = new(service, sink);

        await tools.ConnectScope("simulator");
        await tools.CaptureWaveform("ch2", 32, true, true);
        await tools.DisconnectScope();
        await Assert.ThrowsAsync<McpException>(() => tools.CaptureWaveform("ch1"));

        Assert.Contains(reports, a => a.Tool == "connect_scope" && a.Ok);
        Assert.Contains(reports, a => a.Tool == "capture_waveform" && a.Ok);
        Assert.Contains(reports, a => a.Tool == "capture_waveform" && !a.Ok && a.Error is not null);
    }
}
