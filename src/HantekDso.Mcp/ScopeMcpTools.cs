using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Services;
using HantekDso.Core.Settings;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HantekDso.Mcp;

/// <summary>
/// MCP tools for a Hantek DSO5000-series oscilloscope. Both the in-app Streamable HTTP server
/// and the stdio CLI host this same class, backed by the shared <see cref="ScopeService"/>.
/// </summary>
[McpServerToolType]
public sealed class ScopeMcpTools
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ScopeService _scope;
    private readonly McpActivitySink? _activity;

    public ScopeMcpTools(ScopeService scope, McpActivitySink? activity = null)
    {
        _scope = scope;
        _activity = activity;
    }

    // ---- tools: session and discovery ------------------------------------

    [McpServerTool(Name = "scope_status", ReadOnly = true, Title = "Oscilloscope and MCP status")]
    [Description("Check whether a scope is connected, which transport is in use (USB or simulator), the current trigger/timebase/trigger state, the latest capture, and any last error. Call this first. If disconnected, call connect_scope with deviceId 'auto' (real USB hardware) or 'simulator' (synthetic signals for exploring the workflow).")]
    public Task<string> ScopeStatus(CancellationToken cancellationToken = default) =>
        RunJsonAsync("scope_status", async ct => await BuildStatusPayloadAsync(ct).ConfigureAwait(false), cancellationToken);

    [McpServerTool(Name = "list_devices", ReadOnly = true, Title = "List oscilloscope devices")]
    [Description("List the transports/devices available: detected Hantek DSO5000-series USB hardware (Hantek dstusb.sys driver or WinUSB) and the built-in DSO5072P simulator. Use the returned id with connect_scope.")]
    public Task<string> ListDevices(CancellationToken cancellationToken = default) =>
        RunJsonAsync("list_devices", async ct =>
        {
            IReadOnlyList<ScopeDeviceInfo> devices = await Task.Run(_scope.DiscoverDevices, ct).ConfigureAwait(false);
            return new
            {
                devices = devices.Select(d => new
                {
                    id = d.Id,
                    name = d.Name,
                    transport = d.Transport,
                    detail = d.Detail,
                    simulated = d.IsSimulated,
                    available = d.Available,
                }),
                current = _scope.Connection is { } connection ? new { id = connection.DeviceId, transport = connection.TransportName, simulated = connection.IsSimulated } : null,
            };
        }, cancellationToken);

    [McpServerTool(Name = "connect_scope", Title = "Connect to an oscilloscope")]
    [Description("Open the oscilloscope (or simulator) and return its settings. deviceId: 'auto' (first real USB scope, default), 'simulator' (built-in DSO5072P with synthetic 1 kHz CH1 sine and CH2 square), or an id from list_devices. If the app's MCP server is in use, this shares the app's single connection and the UI updates live. Only one program can hold the real scope at a time.")]
    public Task<string> ConnectScope(
        [Description("'auto' for real USB hardware, 'simulator', or an id returned by list_devices.")] string deviceId = "auto",
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("connect_scope", async ct =>
        {
            await _scope.ConnectAsync(deviceId, ct).ConfigureAwait(false);
            return await BuildStatusPayloadAsync(ct).ConfigureAwait(false);
        }, cancellationToken);

    [McpServerTool(Name = "disconnect_scope", Title = "Disconnect from the oscilloscope")]
    [Description("Close the USB scope or simulator connection and release the device for other programs.")]
    public Task<string> DisconnectScope(CancellationToken cancellationToken = default) =>
        RunJsonAsync("disconnect_scope", async ct =>
        {
            await _scope.DisconnectAsync().ConfigureAwait(false);
            return new { connected = false, message = "Disconnected. Call connect_scope to reconnect." };
        }, cancellationToken);

    // ---- tools: settings -------------------------------------------------

    [McpServerTool(Name = "get_settings", ReadOnly = true, Title = "Read oscilloscope settings")]
    [Description("Read the current settings: both channels (on/off, effective V/div including probe, coupling, probe factor, offset), timebase, trigger (state, source, edge, level, mode, hardware frequency counter), acquisition (mode, averages, memory depth) and menu state. Set includeRawFields=true to include every decoded protocol field.")]
    public Task<string> GetSettings(
        [Description("Include the complete name→value map of the 208-byte settings block.")] bool includeRawFields = false,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("get_settings", async ct =>
        {
            ScopeSettings settings = await _scope.ReadSettingsAsync(ct).ConfigureAwait(false);
            return BuildSettingsView(settings, includeRawFields);
        }, cancellationToken);

    [McpServerTool(Name = "capture_waveform", Title = "Capture oscilloscope waveform data")]
    [Description("Read the on-screen waveform window and return calibrated time/voltage arrays, automatic measurements and acquisition metadata. source: 'both' (CH1 and CH2 from the same acquisition), 'ch1' or 'ch2'. This returns the display window only (not off-screen deep memory); at 4K/20K/40K depth it is typically 3200/6400/12800 points across 16 divisions (more if the side menu is hidden). maxPoints downsamples the returned arrays while measurements are always computed on all points. If the scope is stopped and refuses waveform reads, allowScreenFallback=true extracts approximate traces from a screenshot instead (approximate=true in the result). Capture IDs are informational; the data is in this response.")]
    public Task<string> CaptureWaveform(
        [Description("'both' (default), 'ch1' or 'ch2'.")] string source = "both",
        [Description("Maximum returned points per channel (16–5000); measurements use the full record.")] int maxPoints = 500,
        [Description("Include the time and volts arrays. Set false for measurements/metadata only.")] bool includeSamples = true,
        [Description("When the scope refuses waveform data while stopped, fall back to approximate trace extraction from the screen.")] bool allowScreenFallback = true,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("capture_waveform", async ct =>
        {
            int sourceCode = source.Trim().ToLowerInvariant() switch
            {
                "both" or "all" or "4" => DsoCommands.SourceAll,
                "ch1" or "channel1" or "1" or "0" => DsoCommands.SourceCh1,
                "ch2" or "channel2" or "2" or "1" => DsoCommands.SourceCh2,
                _ => throw new ArgumentException($"Unknown waveform source '{source}'. Use 'both', 'ch1' or 'ch2'."),
            };
            int limit = Math.Clamp(maxPoints, 16, 5000);
            WaveformSnapshot snapshot = await _scope.CaptureWaveformAsync(sourceCode, allowScreenFallback, 15.0, "mcp", ct).ConfigureAwait(false);
            ConnectionInfo? connection = _scope.Connection;

            return new
            {
                captureId = snapshot.CaptureId,
                timestamp = snapshot.Timestamp,
                simulated = connection?.IsSimulated ?? false,
                origin = snapshot.Origin,
                approximate = snapshot.Approximate,
                source = sourceCode switch { DsoCommands.SourceCh1 => "ch1", DsoCommands.SourceCh2 => "ch2", _ => "both" },
                timebase = new
                {
                    index = snapshot.Settings.TimebaseIndex,
                    secondsPerDiv = snapshot.Settings.SecondsPerDiv(),
                    screenDivisions = snapshot.Settings.ScreenDivisions,
                    horizontalOffsetSeconds = snapshot.Settings.HorizontalOffsetSeconds,
                    note = "time values are relative to the trigger point (0 s = trigger)",
                },
                channels = snapshot.Traces.Select(trace =>
                {
                    int count = trace.TimeSeconds.Length;
                    (double[] time, double[] volts) = Downsample(trace, limit);
                    return new
                    {
                        label = trace.Label,
                        channel = trace.Channel == 0 ? (int?)null : trace.Channel,
                        voltsPerDiv = trace.VoltsPerDiv,
                        sampleIntervalSeconds = trace.SampleIntervalSeconds,
                        totalTimeSpanSeconds = count > 1 ? trace.TimeSeconds[^1] - trace.TimeSeconds[0] : 0,
                        pointCount = count,
                        measurements = MapMeasurements(trace.Measurements),
                        samples = includeSamples ? new { returnedPoints = time.Length, time, volts } : null,
                    };
                }),
                note = snapshot.Approximate
                    ? "Approximate trace extracted from the scope's screen because the scope refused waveform reads (typically while stopped)."
                    : null,
            };
        }, cancellationToken);

    [McpServerTool(Name = "get_screenshot", Title = "Capture the scope screen")]
    [Description("Fetch the scope's 800×480 display as a PNG image (image content block) plus JSON metadata. If savePng=true the PNG is also written to the HantekDso50xx captures folder and its path is returned. Useful for reading menus, soft keys and checking what the physical front panel shows.")]
    public Task<CallToolResult> GetScreenshot(
        [Description("Save a PNG copy under %LOCALAPPDATA%\\HantekDso50xx\\captures.")] bool savePng = true,
        CancellationToken cancellationToken = default) =>
        RunAsync("get_screenshot", async ct =>
        {
            Screenshot screenshot = await _scope.ReadScreenshotAsync(ct).ConfigureAwait(false);
            byte[] png = screenshot.ToPng();
            string? savedPath = null;
            if (savePng)
            {
                Directory.CreateDirectory(ScopeService.CaptureDirectory);
                savedPath = Path.Combine(ScopeService.CaptureDirectory, $"screen-{screenshot.CapturedAt:yyyyMMdd-HHmmss-fff}.png");
                await File.WriteAllBytesAsync(savedPath, png, ct).ConfigureAwait(false);
            }

            string metadata = JsonSerializer.Serialize(new
            {
                width = Screenshot.Width,
                height = Screenshot.Height,
                capturedAt = screenshot.CapturedAt,
                simulated = _scope.Connection?.IsSimulated ?? false,
                savedPath,
                mimeType = "image/png",
            }, JsonOptions);

            return new CallToolResult
            {
                Content =
                [
                    new ImageContentBlock { Data = png, MimeType = "image/png" },
                    new TextContentBlock { Text = metadata },
                ],
            };
        }, cancellationToken);

    // ---- tools: control and configuration --------------------------------

    [McpServerTool(Name = "scope_control", Title = "Run, stop or trigger the oscilloscope")]
    [Description("Operate the front-panel acquisition controls. action: 'run', 'stop', 'single' (arm a single-shot capture; with waitMs>0 waits until the scope stops or times out), 'autoset', 'force_trigger', or 'trigger_50' (set trigger level to the waveform midpoint on the trigger source). Returns the resulting trigger state. After a single-shot completes, use capture_waveform (which can fall back to screen trace extraction) or get_screenshot.")]
    public Task<string> ScopeControl(
        [Description("'run', 'stop', 'single', 'autoset', 'force_trigger' or 'trigger_50'.")] string action,
        [Description("For 'single': how long to wait for the scope to stop after arming (0–120000 ms). Use 0 to return immediately.")] int waitMs = 0,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("scope_control", async ct =>
        {
            ControlResult result = await _scope.ControlAsync(action, Math.Clamp(waitMs, 0, 120000), ct).ConfigureAwait(false);
            return new
            {
                action = result.Action,
                completed = result.Completed,
                stopped = result.Stopped,
                waitedMs = result.WaitedMs,
                message = result.Message,
                triggerState = _scope.CurrentSettings?.TriggerStateText,
            };
        }, cancellationToken);

    [McpServerTool(Name = "set_channel", Title = "Configure a vertical channel")]
    [Description("Change CH1 or CH2 settings. voltsPerDiv is the effective scale at the BNC including the probe factor (e.g. 1.0 means 1 V/div on screen; the app picks the nearest 1-2-5 step). Changing probe alone preserves the effective V/div. offsetVolts is the vertical screen offset in volts (positive moves the trace up). These writes use only protocol fields that are safe to apply live via command 0x11.")]
    public Task<string> SetChannel(
        [Description("Channel number: 1 or 2.")] int channel,
        [Description("Turn the channel on or off.")] bool? enabled = null,
        [Description("Effective V/div including probe, e.g. 0.5, 1, 2, 5.")] double? voltsPerDiv = null,
        [Description("Input coupling: 'DC', 'AC' or 'GND'.")] string? coupling = null,
        [Description("Probe attenuation factor: 1, 10, 100 or 1000.")] double? probe = null,
        [Description("Enable the 20 MHz bandwidth limit.")] bool? bandwidthLimit20MHz = null,
        [Description("Vertical screen offset in volts (positive moves the trace up).")] double? offsetVolts = null,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("set_channel", async ct =>
        {
            if (enabled is null && voltsPerDiv is null && coupling is null && probe is null && bandwidthLimit20MHz is null && offsetVolts is null)
            {
                throw new ArgumentException("Provide at least one channel setting to change.");
            }

            ScopeSettings settings = await _scope.SetChannelAsync(channel, new ChannelUpdate(enabled, voltsPerDiv, coupling, probe, bandwidthLimit20MHz, offsetVolts), ct).ConfigureAwait(false);
            return new { applied = true, channel = BuildChannelView(settings, channel), settings = BuildSettingsView(settings, false) };
        }, cancellationToken);

    [McpServerTool(Name = "set_trigger", Title = "Configure the trigger")]
    [Description("Change trigger settings. type: Edge, Video, Pulse, Slope, Overtime, Alternate. source: CH1, CH2, EXT, EXT/5, AC50. mode: Auto or Normal (changed through the scope's trigger menu). coupling: DC, AC, Noise reject, HF reject, LF reject. slope: Rising or Falling (edge trigger). levelVolts sets TRIG-VPOS using the source channel's current scale (CH1/CH2 only). holdoffSeconds: 0 (off) or 100 ns–10 s. Only Edge trigger is exercised by the simulator's synthetic signals; other trigger types are accepted by the settings block.")]
    public Task<string> SetTrigger(
        [Description("Trigger type: Edge, Video, Pulse, Slope, Overtime or Alternate.")] string? type = null,
        [Description("Trigger source: CH1, CH2, EXT, EXT/5 or AC50.")] string? source = null,
        [Description("Trigger mode: Auto or Normal.")] string? mode = null,
        [Description("Trigger coupling: DC, AC, Noise reject, HF reject or LF reject.")] string? coupling = null,
        [Description("Edge slope: Rising or Falling.")] string? slope = null,
        [Description("Trigger level in volts on the source channel (CH1/CH2 only).")] double? levelVolts = null,
        [Description("Trigger holdoff in seconds: 0 or between 0.0000001 and 10.")] double? holdoffSeconds = null,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("set_trigger", async ct =>
        {
            if (type is null && source is null && mode is null && coupling is null && slope is null && levelVolts is null && holdoffSeconds is null)
            {
                throw new ArgumentException("Provide at least one trigger setting to change.");
            }

            ScopeSettings settings = await _scope.SetTriggerAsync(new TriggerUpdate(type, source, mode, coupling, slope, levelVolts, holdoffSeconds), ct).ConfigureAwait(false);
            return new { applied = true, trigger = BuildTriggerView(settings), settings = BuildSettingsView(settings, false) };
        }, cancellationToken);

    [McpServerTool(Name = "set_timebase", Title = "Set the horizontal timebase")]
    [Description("Set the horizontal scale. Pass secondsPerDiv (e.g. 0.0002 for 200 µs/div) or an index 0–31. Values snap to the scope's 1-2-5-10 sequence from 2 ns/div to 40 s/div; the change is made with the time/div keys because command 0x11 ignores HORIZ-TB. Returns the timebase actually reached.")]
    public Task<string> SetTimebase(
        [Description("Requested seconds per division (2e-9 to 40).")] double? secondsPerDiv = null,
        [Description("Timebase index 0–31 (2 ns/div = 0).")] int? index = null,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("set_timebase", async ct =>
        {
            if (secondsPerDiv is null && index is null)
            {
                throw new ArgumentException("Provide secondsPerDiv or index.");
            }

            ScopeSettings settings = index.HasValue
                ? await _scope.SetTimebaseIndexAsync(index.Value, ct).ConfigureAwait(false)
                : await _scope.SetTimebaseSecondsAsync(secondsPerDiv!.Value, ct).ConfigureAwait(false);
            return new
            {
                applied = true,
                requested = new { secondsPerDiv, index },
                reached = new { index = settings.TimebaseIndex, secondsPerDiv = settings.SecondsPerDiv(), label = ScopeFormat.Timebase(settings.TimebaseIndex) },
                settings = BuildSettingsView(settings, false),
            };
        }, cancellationToken);

    [McpServerTool(Name = "set_acquisition", Title = "Configure acquisition")]
    [Description("Change acquisition settings. mode: 'Normal', 'Peak detect' or 'Average'; averages: 4, 8, 16, 32, 64, 128 or 256 (only valid when the resulting mode is Average); memoryDepth: '4K', '20K' or '40K' (40K requires a single channel on real hardware and may be refused). These use the scope's Acquire menu keys because writing memory depth with command 0x11 can crash the scope. The result may take a second or two per key-driven change.")]
    public Task<string> SetAcquisition(
        [Description("Acquire mode: Normal, Peak detect or Average.")] string? mode = null,
        [Description("Average count: 4, 8, 16, 32, 64, 128 or 256.")] int? averages = null,
        [Description("Memory depth: 4K, 20K or 40K.")] string? memoryDepth = null,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("set_acquisition", async ct =>
        {
            if (mode is null && averages is null && memoryDepth is null)
            {
                throw new ArgumentException("Provide mode, averages or memoryDepth.");
            }

            ScopeSettings settings = await _scope.SetAcquisitionAsync(new AcquisitionUpdate(mode, averages, memoryDepth), ct).ConfigureAwait(false);
            return new { applied = true, acquisition = BuildAcquisitionView(settings), settings = BuildSettingsView(settings, false) };
        }, cancellationToken);

    [McpServerTool(Name = "press_key", Title = "Press a front-panel key")]
    [Description("Press one of the scope's 49 front-panel keys by exact name (e.g. CT-RS-KEY, CT-SINGLESEQ-KEY, CT-AUTOSET-KEY, TG-FORCE-KEY, HZ-TBADD-KEY, VT-CH1-VBADD-KEY, FN-0-KEY, FN-1-KEY..FN-6-KEY) or code 0–48. Keys 1–6 are side-menu soft keys whose meaning depends on the open menu; read get_settings (menuId) or get_screenshot first. Prefer set_channel/set_trigger/set_timebase/set_acquisition/scope_control for routine changes; press_key is for operations the dedicated tools do not cover. Avoid CT-DS-KEY (default setup) unless intended.")]
    public Task<string> PressKey(
        [Description("Key name from keyprotocol.inf (e.g. CT-RS-KEY) or key code 0–48.")] string key,
        CancellationToken cancellationToken = default) =>
        RunJsonAsync("press_key", async ct =>
        {
            ScopeKey resolved = ScopeKeys.Resolve(key);
            ScopeSettings settings = await _scope.PressKeyAsync(resolved.Name, ct).ConfigureAwait(false);
            return new
            {
                pressed = new { code = resolved.Code, name = resolved.Name, description = resolved.Description },
                menuId = settings.MenuId,
                triggerState = settings.TriggerStateText,
                settings = BuildSettingsView(settings, false),
            };
        }, cancellationToken);

    // ---- views and mapping -----------------------------------------------

    private async Task<object> BuildStatusPayloadAsync(CancellationToken cancellationToken)
    {
        ScopeStatus status = _scope.GetStatusSnapshot();
        ScopeSettings? settings = _scope.IsConnected ? await _scope.ReadSettingsAsync(cancellationToken).ConfigureAwait(false) : null;
        DateTimeOffset? lastScreenshot = _scope.LastScreenshotAt;

        return new
        {
            connected = status.Connected,
            state = status.State,
            device = MapConnection(status.Device),
            simulated = status.Device?.IsSimulated ?? false,
            lastError = status.LastError,
            lastCapture = status.LastCaptureAt is null ? null : new
            {
                captureId = status.LastCaptureId,
                timestamp = status.LastCaptureAt,
                approximate = status.LastCaptureApproximate,
            },
            lastScreenshotAt = lastScreenshot,
            settings = settings is null ? null : BuildSettingsView(settings, false),
            hint = status.Connected
                ? (status.Device?.IsSimulated == true
                    ? "Connected to the simulator: CH1 is a 1 kHz 6 Vpp sine, CH2 a 1 kHz 3.3 Vpp square with +1 V offset. Measurements are synthetic."
                    : "Connected to real hardware. Use capture_waveform for the display window; use scope_control('single', waitMs) then capture_waveform for a stopped capture.")
                : "Not connected. Call connect_scope(deviceId='auto') for USB hardware or connect_scope(deviceId='simulator') to explore without hardware.",
        };
    }

    private static object? MapConnection(ConnectionInfo? connection) => connection is null ? null : new
    {
        id = connection.DeviceId,
        name = connection.DeviceName,
        transport = connection.TransportName,
        simulated = connection.IsSimulated,
        connectedAt = connection.ConnectedAt,
    };

    private static object BuildChannelView(ScopeSettings settings, int channel) => new
    {
        channel,
        enabled = settings.ChannelEnabled(channel),
        voltsPerDiv = settings.VoltsPerDiv(channel),
        rawVoltsPerDiv = settings.RawVoltsPerDiv(channel),
        voltsPerDivIndex = settings.VoltsPerDivIndex(channel),
        probeFactor = settings.ProbeFactor(channel),
        probeIndex = settings.ProbeIndex(channel),
        coupling = ScopeTables.Coupling[Math.Clamp(settings.CouplingIndex(channel), 0, ScopeTables.Coupling.Length - 1)],
        couplingIndex = settings.CouplingIndex(channel),
        bandwidthLimit20MHz = settings.BandwidthLimit20MHz(channel),
        offsetCounts = settings.PositionCounts(channel),
        offsetVolts = settings.OffsetVolts(channel),
    };

    private static object BuildTriggerView(ScopeSettings settings) => new
    {
        state = settings.TriggerStateText,
        stateValue = settings.TriggerStateValue,
        type = TableValue(ScopeTables.TriggerTypes, settings.TriggerTypeIndex),
        typeIndex = settings.TriggerTypeIndex,
        source = TableValue(ScopeTables.TriggerSources, settings.TriggerSourceIndex),
        sourceIndex = settings.TriggerSourceIndex,
        mode = TableValue(ScopeTables.TriggerModes, settings.TriggerModeIndex),
        modeIndex = settings.TriggerModeIndex,
        coupling = TableValue(ScopeTables.TriggerCouplings, settings.TriggerCouplingIndex),
        couplingIndex = settings.TriggerCouplingIndex,
        edgeSlope = TableValue(ScopeTables.EdgeSlopes, settings.EdgeSlopeIndex),
        edgeSlopeIndex = settings.EdgeSlopeIndex,
        levelVolts = settings.TriggerLevelVolts,
        levelCounts = settings.TriggerLevelCounts,
        holdoffSeconds = settings.TriggerHoldoffSeconds,
        frequencyHz = settings.TriggerFrequencyHz,
    };

    private static object BuildAcquisitionView(ScopeSettings settings) => new
    {
        mode = TableValue(ScopeTables.AcquireModes, settings.AcquireModeIndex),
        modeIndex = settings.AcquireModeIndex,
        averages = settings.AveragesCount,
        averagesIndex = settings.AcquireModeIndex == 2 ? settings.AveragesIndex : (int?)null,
        sampleType = TableValue(ScopeTables.AcquireTypes, settings.AcquireTypeIndex),
        sampleTypeIndex = settings.AcquireTypeIndex,
        memoryDepth = ScopeFormat.DepthName(settings.StoreDepthValue),
        memoryDepthValue = settings.StoreDepthValue,
    };

    private static object BuildSettingsView(ScopeSettings settings, bool includeRawFields) => new
    {
        channels = new[] { BuildChannelView(settings, 1), BuildChannelView(settings, 2) },
        timebase = new
        {
            index = settings.TimebaseIndex,
            secondsPerDiv = settings.SecondsPerDiv(),
            label = ScopeFormat.Timebase(settings.TimebaseIndex),
            screenDivisions = settings.ScreenDivisions,
            horizontalOffsetSeconds = settings.HorizontalOffsetSeconds,
        },
        trigger = BuildTriggerView(settings),
        acquisition = BuildAcquisitionView(settings),
        math = new
        {
            enabled = settings.Get("MATH-DISP") != 0,
            modeIndex = settings.Get("MATH-MODE"),
        },
        menu = new
        {
            menuId = settings.MenuId,
            sideMenuVisible = settings.SideMenuVisible,
        },
        rawFields = includeRawFields ? settings.Values : null,
    };

    private static string TableValue(string[] table, int index) =>
        index >= 0 && index < table.Length ? table[index] : $"unknown ({index})";

    private static object? MapMeasurements(SignalMeasurements? m) => m is null ? null : new
    {
        vpp = m.Vpp,
        vmax = m.Vmax,
        vmin = m.Vmin,
        mean = m.Mean,
        rms = m.Rms,
        frequencyHz = m.FrequencyHz,
        periodSeconds = m.PeriodSeconds,
        positiveWidthSeconds = m.PositiveWidthSeconds,
        dutyCyclePercent = m.DutyCyclePercent,
        riseTimeSeconds = m.RiseTimeSeconds,
    };

    private static (double[] Time, double[] Volts) Downsample(WaveformTrace trace, int limit)
    {
        int count = trace.TimeSeconds.Length;
        if (count <= limit)
        {
            return (trace.TimeSeconds, trace.Volts);
        }

        double[] time = new double[limit];
        double[] volts = new double[limit];
        double step = (count - 1) / (double)(limit - 1);
        for (int i = 0; i < limit; i++)
        {
            int index = (int)Math.Round(i * step, MidpointRounding.AwayFromZero);
            index = Math.Clamp(index, 0, count - 1);
            time[i] = trace.TimeSeconds[index];
            volts[i] = trace.Volts[index];
        }

        return (time, volts);
    }

    // ---- tool execution helper -------------------------------------------

    private Task<string> RunJsonAsync<T>(string tool, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken) =>
        RunAsync(tool, async ct =>
        {
            T value = await action(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(value, JsonOptions);
        }, cancellationToken);

    private Task<string> RunJsonAsync<T>(string tool, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken, bool compact) =>
        RunAsync(tool, async ct =>
        {
            T value = await action(ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(value, compact ? CompactJsonOptions : JsonOptions);
        }, cancellationToken);

    private async Task<T> RunAsync<T>(string tool, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            T result = await action(cancellationToken).ConfigureAwait(false);
            Report(tool, started, ok: true);
            return result;
        }
        catch (OperationCanceledException)
        {
            Report(tool, started, ok: false, "The operation was cancelled.");
            throw new McpException("The operation was cancelled.");
        }
        catch (McpException)
        {
            Report(tool, started, ok: false, "MCP error");
            throw;
        }
        catch (Exception ex)
        {
            Report(tool, started, ok: false, ex.Message);
            string message = ex is DsoException or ArgumentException or KeyNotFoundException or IOException or UnauthorizedAccessException
                ? ex.Message
                : ex.Message;
            throw new McpException(message);
        }
    }

    private void Report(string tool, long started, bool ok, string? error = null)
    {
        long ms = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _activity?.Report(tool, ms, ok, error);
    }
}
