using System.Globalization;
using System.Text;
using HantekDso.Core.Analysis;
using HantekDso.Core.Client;
using HantekDso.Core.Models;
using HantekDso.Core.Protocol;
using HantekDso.Core.Settings;
using HantekDso.Core.Transport;

namespace HantekDso.Core.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
}

public sealed record ControlResult(string Action, bool Completed, bool Stopped, int WaitedMs, string Message);

/// <summary>
/// Application-facing oscilloscope session. It serializes all device I/O, keeps immutable
/// snapshots for the UI and MCP tools, handles stopped-scope screenshot fallback, and records
/// human-readable activity. The WinUI app and its in-process MCP server share one instance.
/// </summary>
public sealed class ScopeService : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _activityLock = new();
    private readonly List<ActivityEntry> _activities = [];
    private readonly Func<string, IScopeTransport> _transportFactory;

    private DsoClient? _client;
    private ConnectionInfo? _connection;
    private ScopeSettings? _settings;
    private WaveformSnapshot? _lastCapture;
    private Screenshot? _lastScreenshot;
    private string? _lastError;
    private int _state = (int)ConnectionState.Disconnected;
    private long _lastScreenshotAtUtcTicks;
    private long _captureCounter;
    private long _activityCounter;
    private bool _disposed;

    /// <param name="transportFactory">Optional transport override for embedding and tests; defaults to the USB/simulator catalog.</param>
    public ScopeService(Func<string, IScopeTransport>? transportFactory = null)
    {
        _transportFactory = transportFactory ?? ScopeDeviceCatalog.Create;
        Directory.CreateDirectory(CaptureDirectory);
    }

    public static string CaptureDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HantekDso50xx",
        "captures");

    public event EventHandler? StateChanged;
    public event EventHandler<ActivityEntry>? ActivityLogged;

    public ConnectionState State => (ConnectionState)Volatile.Read(ref _state);
    public bool IsConnected => State == ConnectionState.Connected;
    public ConnectionInfo? Connection => Volatile.Read(ref _connection);
    public ScopeSettings? CurrentSettings => Volatile.Read(ref _settings);
    public WaveformSnapshot? LastCapture => Volatile.Read(ref _lastCapture);
    public Screenshot? LastScreenshot => Volatile.Read(ref _lastScreenshot);
    public DateTimeOffset? LastScreenshotAt
    {
        get
        {
            long ticks = Volatile.Read(ref _lastScreenshotAtUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero).ToLocalTime();
        }
    }

    public string? LastError => Volatile.Read(ref _lastError);
    public int ActivityCount { get { lock (_activityLock) { return _activities.Count; } } }

    public IReadOnlyList<ScopeDeviceInfo> DiscoverDevices() => ScopeDeviceCatalog.Discover();

    // ---- activity and state notifications --------------------------------

    public void AddActivity(string source, string level, string message, string? detail = null)
    {
        ActivityEntry entry = new(Interlocked.Increment(ref _activityCounter), DateTimeOffset.Now, source, level, message, detail);
        lock (_activityLock)
        {
            _activities.Add(entry);
            if (_activities.Count > 250)
            {
                _activities.RemoveRange(0, _activities.Count - 250);
            }
        }

        ActivityLogged?.Invoke(this, entry);
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void SetState(ConnectionState state, string? error = null)
    {
        Volatile.Write(ref _state, (int)state);
        if (error is not null)
        {
            Volatile.Write(ref _lastError, error);
        }
    }

    public ScopeStatus GetStatusSnapshot()
    {
        ScopeSettings? settings = Volatile.Read(ref _settings);
        WaveformSnapshot? capture = Volatile.Read(ref _lastCapture);
        return new ScopeStatus(
            IsConnected,
            State.ToString(),
            Volatile.Read(ref _connection),
            Volatile.Read(ref _lastError),
            Volatile.Read(ref _connection)?.ConnectedAt,
            capture?.Timestamp,
            capture?.CaptureId,
            capture?.Approximate,
            LastScreenshotAt,
            settings);
    }

    // ---- connection ------------------------------------------------------

    public async Task<ScopeSettings> ConnectAsync(string? deviceId = null, CancellationToken cancellationToken = default)
    {
        string id = string.IsNullOrWhiteSpace(deviceId) ? ScopeDeviceCatalog.AutoId : deviceId.Trim();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CloseClientLocked();
            Volatile.Write(ref _lastError, null);
            SetState(ConnectionState.Connecting, null);
            RaiseStateChanged();
            AddActivity("Scope", "info", $"Connecting to {DescribeDeviceId(id)}…");

            try
            {
                (DsoClient client, ConnectionInfo connection, ScopeSettings settings) = await Task.Run(() =>
                {
                    IScopeTransport transport = _transportFactory(id);
                    DsoClient? created = null;
                    try
                    {
                        created = new DsoClient(transport);
                        ScopeSettings initial = created.ReadSettings();
                        string name = transport.IsSimulated ? "Simulator — DSO5072P" : "Hantek DSO5000 series oscilloscope";
                        string resolvedId = transport.IsSimulated ? ScopeDeviceCatalog.SimulatorId : transport.Description;
                        ConnectionInfo info = new(resolvedId, name, transport.Name, transport.IsSimulated, DateTimeOffset.Now);
                        return (created, info, initial);
                    }
                    catch
                    {
                        if (created is not null)
                        {
                            created.Dispose();
                        }
                        else
                        {
                            transport.Dispose();
                        }

                        throw;
                    }
                }, cancellationToken).ConfigureAwait(false);

                _client = client;
                Volatile.Write(ref _connection, connection);
                Volatile.Write(ref _settings, settings);
                Volatile.Write(ref _lastCapture, null);
                Volatile.Write(ref _lastScreenshot, null);
                Volatile.Write(ref _lastScreenshotAtUtcTicks, 0L);
                Volatile.Write(ref _lastError, null);
                SetState(ConnectionState.Connected, null);
                AddActivity("Scope", "success", $"Connected to {connection.DeviceName} via {connection.TransportName}" + (connection.IsSimulated ? " (simulated signals)" : string.Empty));
                return settings;
            }
            catch (Exception ex)
            {
                CloseClientLocked();
                Volatile.Write(ref _connection, null);
                Volatile.Write(ref _settings, null);
                Volatile.Write(ref _lastCapture, null);
                Volatile.Write(ref _lastScreenshot, null);
                SetState(ConnectionState.Disconnected, ex.Message);
                AddActivity("Scope", "error", "Connection failed", ex.Message);
                throw;
            }
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        bool wasConnected;
        try
        {
            wasConnected = _client is not null;
            CloseClientLocked();
            Volatile.Write(ref _connection, null);
            Volatile.Write(ref _settings, null);
            Volatile.Write(ref _lastCapture, null);
            Volatile.Write(ref _lastScreenshot, null);
            Volatile.Write(ref _lastScreenshotAtUtcTicks, 0L);
            Volatile.Write(ref _lastError, null);
            SetState(ConnectionState.Disconnected, null);
            if (wasConnected)
            {
                AddActivity("Scope", "info", "Disconnected from oscilloscope.");
            }
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    private static string DescribeDeviceId(string id) =>
        id.Equals(ScopeDeviceCatalog.SimulatorId, StringComparison.OrdinalIgnoreCase)
            ? "simulator"
            : id.Equals(ScopeDeviceCatalog.AutoId, StringComparison.OrdinalIgnoreCase)
                ? "USB (auto-detect)"
                : id;

    private void CloseClientLocked()
    {
        DsoClient? client = _client;
        _client = null;
        if (client is not null)
        {
            try
            {
                client.Dispose();
            }
            catch
            {
                // Best-effort release.
            }
        }
    }

    private DsoClient RequireClient() => _client ?? throw new DsoNotConnectedException();

    // ---- settings reads and writes --------------------------------------

    public async Task<ScopeSettings> ReadSettingsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ScopeSettings settings = await Task.Run(() => RequireClient().ReadSettings(), cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _settings, settings);
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ScopeSettings> SetChannelAsync(int channel, ChannelUpdate update, CancellationToken cancellationToken = default)
    {
        ScopeSettings.CheckChannel(channel);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (ScopeSettings settings, string message) = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                ScopeSettings current = client.ReadSettings();
                Dictionary<string, long> changes = new(StringComparer.OrdinalIgnoreCase);

                double currentProbeFactor = current.ProbeFactor(channel);
                double targetProbe = update.ProbeFactor ?? currentProbeFactor;
                if (update.ProbeFactor is double requestedProbe)
                {
                    int roundedProbe = (int)Math.Round(requestedProbe);
                    if (Math.Abs(requestedProbe - roundedProbe) > 1e-9 || Array.IndexOf(ScopeTables.ProbeFactors, roundedProbe) < 0)
                    {
                        throw new ArgumentException($"Unsupported probe factor {requestedProbe}. Use 1, 10, 100 or 1000.", nameof(update));
                    }
                }

                if (update.ProbeFactor is not null)
                {
                    changes[$"VERT-CH{channel}-PROBE"] = ScopeTables.ProbeIndex((int)Math.Round(targetProbe));
                }

                double? desiredEffective = update.VoltsPerDiv;
                if (desiredEffective is null && update.ProbeFactor is not null)
                {
                    // Keep the effective V/div stable when only the probe setting changes.
                    desiredEffective = current.VoltsPerDiv(channel);
                }

                double effectiveVdiv = current.VoltsPerDiv(channel);
                if (desiredEffective is double wanted)
                {
                    int vbIndex = ScopeTables.NearestVoltsPerDivIndex(wanted, (int)Math.Round(targetProbe));
                    changes[$"VERT-CH{channel}-VB"] = vbIndex;
                    effectiveVdiv = ScopeTables.VoltsPerDiv[vbIndex] * ScopeTables.ProbeFactors[ScopeTables.ProbeIndex((int)Math.Round(targetProbe))];
                }
                else if (update.ProbeFactor is not null)
                {
                    effectiveVdiv = current.RawVoltsPerDiv(channel) * targetProbe;
                }

                if (update.Enabled is bool enabled)
                {
                    changes[$"VERT-CH{channel}-DISP"] = enabled ? 1 : 0;
                }

                if (update.Coupling is not null)
                {
                    changes[$"VERT-CH{channel}-COUP"] = ScopeTables.IndexOfIgnoreCase(ScopeTables.Coupling, update.Coupling, "coupling");
                }

                if (update.BandwidthLimit20MHz is bool bandwidthLimit)
                {
                    changes[$"VERT-CH{channel}-20MHZ"] = bandwidthLimit ? 1 : 0;
                }

                if (update.OffsetVolts is double offsetVolts)
                {
                    int counts = (int)Math.Round(offsetVolts * ScopeTables.CountsPerDivision / effectiveVdiv, MidpointRounding.AwayFromZero);
                    changes[$"VERT-CH{channel}-POS"] = Math.Clamp(counts, -250, 250);
                }

                if (changes.Count == 0)
                {
                    Volatile.Write(ref _settings, current);
                    return (current, $"CH{channel} unchanged.");
                }

                if (!client.SetFields(changes))
                {
                    throw new DsoProtocolException("The scope rejected the channel settings write.");
                }

                ScopeSettings updated = client.ReadSettings();
                string message = $"CH{channel}: {(updated.ChannelEnabled(channel) ? "on" : "off")}, " +
                                 $"{ScopeFormat.EffectiveVoltsPerDiv(updated.VoltsPerDiv(channel))}, " +
                                 $"{ScopeTables.Coupling[Math.Clamp(updated.CouplingIndex(channel), 0, 2)]}, " +
                                 $"{updated.ProbeFactor(channel)}x probe, offset {updated.OffsetVolts(channel):0.###} V";
                return (updated, message);
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _lastError, null);
            AddActivity("Scope", "info", message);
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ScopeSettings> SetTriggerLevelVoltsAsync(double volts, CancellationToken cancellationToken = default) =>
        await SetTriggerAsync(new TriggerUpdate(LevelVolts: volts), cancellationToken).ConfigureAwait(false);

    public async Task<ScopeSettings> SetTriggerAsync(TriggerUpdate update, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (ScopeSettings settings, string message) = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                ScopeSettings current = client.ReadSettings();
                Dictionary<string, long> changes = new(StringComparer.OrdinalIgnoreCase);
                List<string> notes = [];

                int targetSource = current.TriggerSourceIndex;
                if (update.Type is not null)
                {
                    changes["TRIG-TYPE"] = ScopeTables.IndexOfIgnoreCase(ScopeTables.TriggerTypes, update.Type, "trigger type");
                }

                if (update.Source is not null)
                {
                    targetSource = ScopeTables.IndexOfIgnoreCase(ScopeTables.TriggerSources, update.Source, "trigger source");
                    changes["TRIG-SRC"] = targetSource;
                }

                if (update.Coupling is not null)
                {
                    changes["TRIG-COUP"] = ScopeTables.IndexOfIgnoreCase(ScopeTables.TriggerCouplings, update.Coupling, "trigger coupling");
                }

                if (update.Slope is not null)
                {
                    changes["TRIG-EDGE-SLOPE"] = ScopeTables.IndexOfIgnoreCase(ScopeTables.EdgeSlopes, update.Slope, "edge slope");
                }

                if (update.HoldoffSeconds is double holdoff)
                {
                    if (holdoff != 0 && (holdoff < 1e-7 || holdoff > 10.0))
                    {
                        throw new ArgumentOutOfRangeException(nameof(update), holdoff, "Trigger holdoff must be 0 (off) or between 100 ns and 10 s.");
                    }

                    changes["TRIG-HOLDTIME"] = (long)Math.Round(holdoff * 1e12, MidpointRounding.AwayFromZero);
                }

                if (update.LevelVolts is double levelVolts)
                {
                    if (targetSource is not (0 or 1))
                    {
                        throw new ArgumentException("Trigger level in volts can only be set when the trigger source is CH1 or CH2 (EXT/AC50 use fixed scaling).", nameof(update));
                    }

                    int channel = targetSource + 1;
                    int counts = current.VoltsToCounts(channel, levelVolts);
                    changes["TRIG-VPOS"] = counts;
                    notes.Add($"level {current.CountsToVolts(channel, counts):0.###} V");
                }

                if (changes.Count > 0)
                {
                    if (!client.SetFields(changes))
                    {
                        throw new DsoProtocolException("The scope rejected the trigger settings write.");
                    }
                }

                if (update.Mode is not null)
                {
                    int modeIndex = ScopeTables.IndexOfIgnoreCase(ScopeTables.TriggerModes, update.Mode, "trigger mode");
                    int actual = client.SetTriggerMode(modeIndex);
                    if (actual != modeIndex)
                    {
                        throw new DsoException($"The scope did not accept trigger mode '{ScopeTables.TriggerModes[modeIndex]}' (read back '{ScopeTables.TriggerModes[Math.Clamp(actual, 0, ScopeTables.TriggerModes.Length - 1)]}').");
                    }

                    notes.Add($"mode {ScopeTables.TriggerModes[modeIndex]}");
                }

                ScopeSettings updated = client.ReadSettings();
                StringBuilder message = new("Trigger updated: ");
                message.Append(ScopeTables.TriggerTypes[Math.Clamp(updated.TriggerTypeIndex, 0, ScopeTables.TriggerTypes.Length - 1)]);
                message.Append(" / ").Append(ScopeTables.TriggerSources[Math.Clamp(updated.TriggerSourceIndex, 0, ScopeTables.TriggerSources.Length - 1)]);
                if (updated.TriggerLevelVolts is double actualLevel)
                {
                    message.Append(" @ ").Append(actualLevel.ToString("0.###", CultureInfo.InvariantCulture)).Append(" V");
                }

                message.Append(", ").Append(ScopeFormat.TriggerModeOrState(updated.TriggerModeIndex)).Append(" mode");
                if (notes.Count > 0)
                {
                    message.Append(" (").Append(string.Join(", ", notes)).Append(')');
                }

                return (updated, message.ToString());
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _lastError, null);
            AddActivity("Scope", "info", message);
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ScopeSettings> SetTimebaseSecondsAsync(double secondsPerDiv, CancellationToken cancellationToken = default)
    {
        int index = ScopeTables.NearestTimebaseIndex(secondsPerDiv);
        return await SetTimebaseIndexAsync(index, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScopeSettings> SetTimebaseIndexAsync(int index, CancellationToken cancellationToken = default)
    {
        if (index < 0 || index >= ScopeTables.TimebaseSecondsPerDiv.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"Timebase index must be 0..{ScopeTables.TimebaseSecondsPerDiv.Length - 1}.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (int actual, ScopeSettings settings) = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                int reached = client.SetTimebase(index);
                return (reached, client.ReadSettings());
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _lastError, null);
            string message = actual == index
                ? $"Timebase set to {ScopeFormat.Timebase(actual)}."
                : $"Timebase reached {ScopeFormat.Timebase(actual)} (requested index {index}, {ScopeFormat.Timebase(index)}); the scope refused further steps.";
            AddActivity("Scope", actual == index ? "info" : "warn", message);
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ScopeSettings> SetAcquisitionAsync(AcquisitionUpdate update, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (ScopeSettings settings, string message) = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                ScopeSettings current = client.ReadSettings();
                List<string> changes = [];

                int targetMode = current.AcquireModeIndex;
                if (update.Mode is not null)
                {
                    targetMode = ScopeTables.IndexOfIgnoreCase(ScopeTables.AcquireModes, update.Mode, "acquire mode");
                }

                int? averagesIndex = null;
                if (update.Averages is int averages)
                {
                    averagesIndex = Array.IndexOf(ScopeTables.Averages, averages);
                    if (averagesIndex < 0)
                    {
                        throw new ArgumentException($"Unsupported average count {averages}. Use one of {string.Join(", ", ScopeTables.Averages)}.", nameof(update));
                    }

                    if (targetMode != 2)
                    {
                        throw new ArgumentException("Averages can only be set when the acquire mode is 'Average'.", nameof(update));
                    }
                }

                if (update.MemoryDepth is not null)
                {
                    if (!TryParseMemoryDepth(update.MemoryDepth, out _))
                    {
                        throw new ArgumentException($"Unknown memory depth '{update.MemoryDepth}'. Use 4K, 20K or 40K.", nameof(update));
                    }
                }

                if (update.Mode is not null && targetMode != current.AcquireModeIndex)
                {
                    int actualMode = client.SetAcquireMode(targetMode);
                    if (actualMode != targetMode)
                    {
                        throw new DsoException($"The scope did not accept acquire mode '{ScopeTables.AcquireModes[targetMode]}' (read back '{ScopeTables.AcquireModes[Math.Clamp(actualMode, 0, 2)]}').");
                    }

                    changes.Add($"mode {ScopeTables.AcquireModes[targetMode]}");
                }

                if (averagesIndex is int averageIndex)
                {
                    int actualAverages = client.SetAverages(averageIndex);
                    if (actualAverages != averageIndex)
                    {
                        throw new DsoException($"The scope did not accept {ScopeTables.Averages[averageIndex]} averages (read back {ScopeTables.Averages[Math.Clamp(actualAverages, 0, ScopeTables.Averages.Length - 1)]}).");
                    }

                    changes.Add($"{ScopeTables.Averages[averageIndex]} averages");
                }

                if (update.MemoryDepth is not null)
                {
                    TryParseMemoryDepth(update.MemoryDepth, out int depthValue);
                    int actualDepth = client.SetMemoryDepth(depthValue);
                    if (actualDepth != depthValue)
                    {
                        throw new DsoException($"The scope did not reach memory depth {ScopeFormat.DepthName(depthValue)} (read back {ScopeFormat.DepthName(actualDepth)}). 40K requires a single channel on hardware.");
                    }

                    changes.Add($"depth {ScopeFormat.DepthName(depthValue)}");
                }

                ScopeSettings updated = client.ReadSettings();
                string message = changes.Count > 0
                    ? "Acquisition updated: " + string.Join(", ", changes)
                    : "Acquisition unchanged.";
                return (updated, message);
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _lastError, null);
            AddActivity("Scope", "info", message);
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    private static bool TryParseMemoryDepth(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string normalized = text.Trim().ToUpperInvariant().Replace(" ", string.Empty);
        int index = Array.FindIndex(ScopeTables.StoreDepthNames, n => n.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        value = ScopeTables.StoreDepthValues[index];
        return true;
    }

    public async Task<ScopeSettings> SetMenuVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ScopeSettings settings = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                bool reached = client.SetMenuVisible(visible);
                ScopeSettings updated = client.ReadSettings();
                if (!reached || updated.SideMenuVisible != visible)
                {
                    throw new DsoException($"The scope did not {(visible ? "show" : "hide")} its side menu.");
                }

                return updated;
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            AddActivity("Scope", "info", visible ? "Scope side menu shown." : "Scope side menu hidden.");
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ScopeSettings> PressKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        ScopeKey resolved = ScopeKeys.Resolve(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ScopeSettings settings = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                client.PressKey(resolved.Code);
                return client.ReadSettings();
            }, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _settings, settings);
            AddActivity("Scope", "info", $"Pressed {resolved.Name} — {resolved.Description}.");
            return settings;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<ControlResult> ControlAsync(string action, int waitForStopMs = 0, CancellationToken cancellationToken = default)
    {
        string normalized = (action ?? string.Empty).Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        if (normalized is not ("run" or "stop" or "single" or "autoset" or "force_trigger" or "trigger_50"))
        {
            throw new ArgumentException($"Unknown control action '{action}'. Valid actions: run, stop, single, autoset, force_trigger, trigger_50.", nameof(action));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ControlResult result = await Task.Run(() => RunControl(normalized, Math.Max(0, waitForStopMs)), cancellationToken).ConfigureAwait(false);
            AddActivity("Scope", result.Completed ? "info" : "warn", result.Message);
            return result;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    private ControlResult RunControl(string action, int waitForStopMs)
    {
        DsoClient client = RequireClient();
        ScopeSettings before = client.ReadSettings();
        Volatile.Write(ref _settings, before);

        if (action == "single")
        {
            client.PressKey("CT-SINGLESEQ-KEY");
            if (waitForStopMs > 0)
            {
                ScopeSettings stoppedState = PollForState(client, s => s.IsStopped, waitForStopMs, out int waited);
                Volatile.Write(ref _settings, stoppedState);
                if (!stoppedState.IsStopped)
                {
                    return new ControlResult(action, false, false, waited, $"Single-shot armed, but the scope did not stop within {waitForStopMs} ms (state: {stoppedState.TriggerStateText}).");
                }

                return new ControlResult(action, true, true, waited, $"Single-shot captured; scope is stopped (waited {waited} ms).");
            }

            // Do not block when the caller did not ask to wait; give the scope a brief moment to
            // publish the new trigger state, then return whatever it reports.
            if (client.Transport.KeyReadbackDelayMs > 0)
            {
                Thread.Sleep(150);
            }

            ScopeSettings state = client.ReadSettings();
            Volatile.Write(ref _settings, state);
            return new ControlResult(action, true, state.IsStopped, 0, $"Single-shot armed (state: {state.TriggerStateText}).");
        }

        int waitedMs = 0;
        switch (action)
        {
            case "run":
            {
                if (before.IsStopped)
                {
                    client.PressKey("CT-RS-KEY");
                }

                ScopeSettings state = PollForState(client, s => !s.IsStopped, 2000, out waitedMs);
                Volatile.Write(ref _settings, state);
                bool running = !state.IsStopped;
                return new ControlResult(action, running, !running, waitedMs, running ? $"Scope is running ({state.TriggerStateText})." : $"Scope did not enter Run (state: {state.TriggerStateText}).");
            }

            case "stop":
            {
                if (!before.IsStopped)
                {
                    client.PressKey("CT-RS-KEY");
                }

                ScopeSettings state = PollForState(client, s => s.IsStopped, 2000, out waitedMs);
                Volatile.Write(ref _settings, state);
                return new ControlResult(action, state.IsStopped, state.IsStopped, waitedMs, state.IsStopped ? "Scope stopped." : $"Scope did not stop (state: {state.TriggerStateText}).");
            }

            case "autoset":
                client.PressKey("CT-AUTOSET-KEY");
                break;
            case "force_trigger":
                client.PressKey("TG-FORCE-KEY");
                break;
            case "trigger_50":
                client.PressKey("TG-PHALF-KEY");
                break;
        }

        ScopeSettings after = client.ReadSettings();
        Volatile.Write(ref _settings, after);
        string label = action switch
        {
            "autoset" => "Autoset",
            "force_trigger" => "Force trigger",
            "trigger_50" => "Trigger level 50%",
            _ => action,
        };
        return new ControlResult(action, true, after.IsStopped, 0, $"{label} sent; trigger state is {after.TriggerStateText}.");
    }

    private ScopeSettings PollForState(DsoClient client, Func<ScopeSettings, bool> predicate, int timeoutMs, out int waitedMs)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long deadline = started + (long)timeoutMs * System.Diagnostics.Stopwatch.Frequency / 1000;
        ScopeSettings state = client.ReadSettings();
        while (!predicate(state) && System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
        {
            if (client.Transport.KeyReadbackDelayMs > 0)
            {
                Thread.Sleep(100);
            }

            state = client.ReadSettings();
        }

        waitedMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return state;
    }

    // ---- waveform and screenshot capture --------------------------------

    public async Task<WaveformSnapshot> CaptureWaveformAsync(int source = DsoCommands.SourceAll, bool allowScreenFallback = true,
        double timeoutSeconds = 15.0, string origin = "ui", CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (WaveformSnapshot snapshot, ScopeSettings settings) = await Task.Run(() =>
            {
                DsoClient client = RequireClient();
                ScopeSettings st = client.ReadSettings();
                WaveformSnapshot captured = CaptureLocked(client, st, source, allowScreenFallback, timeoutSeconds, origin);
                return (captured, Volatile.Read(ref _settings) ?? st);
            }, cancellationToken).ConfigureAwait(false);

            if (snapshot.Approximate)
            {
                AddActivity("Scope", "warn", $"Waveform read unavailable; showing an approximate trace extracted from the scope screen ({snapshot.CaptureId}).");
            }

            Volatile.Write(ref _settings, settings);
            Volatile.Write(ref _lastError, null);
            return snapshot;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<WaveformSnapshot?> PollAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return Volatile.Read(ref _lastCapture);
        }

        bool changed = false;
        try
        {
            (ScopeSettings? settings, WaveformSnapshot? capture, Screenshot? screenshot) = await Task.Run(() =>
            {
                DsoClient? client = _client;
                if (client is null)
                {
                    return ((ScopeSettings?)null, (WaveformSnapshot?)null, (Screenshot?)null);
                }

                ScopeSettings current = client.ReadSettings();
                WaveformSnapshot? captured = null;
                if (!current.IsStopped)
                {
                    try
                    {
                        captured = CaptureLocked(client, current, DsoCommands.SourceAll, allowFallback: false, timeoutSeconds: 5.0, origin: "live-poll", keepSettings: true);
                    }
                    catch (DsoNoDataException)
                    {
                        captured = null;
                    }
                    catch (DsoTimeoutException)
                    {
                        captured = null;
                    }
                }

                return (current, captured, null);
            }, cancellationToken).ConfigureAwait(false);

            if (settings is not null)
            {
                Volatile.Write(ref _settings, settings);
                changed = true;
            }

            if (capture is not null)
            {
                changed = true;
            }

            return Volatile.Read(ref _lastCapture);
        }
        catch
        {
            // Polling is best-effort; explicit operations surface errors.
            return Volatile.Read(ref _lastCapture);
        }
        finally
        {
            _gate.Release();
            if (changed)
            {
                RaiseStateChanged();
            }
        }
    }

    private WaveformSnapshot CaptureLocked(DsoClient client, ScopeSettings settings, int source, bool allowFallback, double timeoutSeconds, string origin, bool keepSettings = false)
    {
        if (!keepSettings)
        {
            Volatile.Write(ref _settings, settings);
        }

        try
        {
            IReadOnlyList<RawWaveform> waves = client.ReadWaveform(source, timeoutSeconds);
            WaveformSnapshot snapshot = BuildSnapshot(origin, approximate: false, settings, waves);
            Volatile.Write(ref _lastCapture, snapshot);
            return snapshot;
        }
        catch (DsoNoDataException) when (allowFallback)
        {
            Screenshot screenshot = client.ReadScreenshot();
            Volatile.Write(ref _lastScreenshot, screenshot);
            Volatile.Write(ref _lastScreenshotAtUtcTicks, screenshot.CapturedAt.UtcTicks);
            ScopeSettings latest = client.ReadSettings();
            Volatile.Write(ref _settings, latest);
            WaveformSnapshot? snapshot = BuildScreenSnapshot(latest, screenshot);
            if (snapshot is null)
            {
                throw new DsoNoDataException("The scope has no waveform data and no CH1/CH2 traces could be extracted from its screen. Check that a channel is on and visible.");
            }

            Volatile.Write(ref _lastCapture, snapshot);
            return snapshot;
        }
        catch (DsoNoDataException ex)
        {
            throw new DsoNoDataException(ex.Message + " Use get_screenshot / screen-trace fallback or start a running acquisition.");
        }
    }

    private WaveformSnapshot BuildSnapshot(string origin, bool approximate, ScopeSettings settings, IReadOnlyList<RawWaveform> waves)
    {
        List<WaveformTrace> traces = [];
        foreach (RawWaveform wave in waves)
        {
            int channel = wave.Source switch { 0 => 1, 1 => 2, _ => 1 };
            string label = wave.Source switch { 0 => "CH1", 1 => "CH2", _ => "MATH" };
            double[] time = settings.TimeAxis(wave.Samples.Length);
            double[] volts = settings.ToVolts(channel, wave.Samples);
            SignalMeasurements? measurements = SignalMeasurementEngine.Measure(time, volts);
            traces.Add(new WaveformTrace(
                wave.Source == 1 ? 2 : wave.Source == 0 ? 1 : 0,
                label,
                wave.Samples,
                time,
                volts,
                settings.SampleInterval(wave.Samples.Length),
                settings.VoltsPerDiv(channel),
                measurements));
        }

        return CreateSnapshot(origin, approximate, settings, traces);
    }

    private WaveformSnapshot? BuildScreenSnapshot(ScopeSettings settings, Screenshot screenshot)
    {
        Dictionary<int, double[]> counts = ScreenTraceExtractor.ExtractCounts(screenshot, settings);
        if (counts.Count == 0)
        {
            return null;
        }

        List<WaveformTrace> traces = [];
        foreach ((int channel, double[] countValues) in counts.OrderBy(pair => pair.Key))
        {
            int n = countValues.Length;
            double[] time = settings.TimeAxis(n);
            double[] volts = settings.CountsToVolts(channel, countValues);
            sbyte[] raw = new sbyte[n];
            for (int i = 0; i < n; i++)
            {
                raw[i] = (sbyte)Math.Clamp((int)Math.Round(countValues[i], MidpointRounding.AwayFromZero), -127, 127);
            }

            SignalMeasurements? measurements = SignalMeasurementEngine.Measure(time, volts);
            traces.Add(new WaveformTrace(channel, $"CH{channel}", raw, time, volts, settings.SampleInterval(n), settings.VoltsPerDiv(channel), measurements));
        }

        return traces.Count == 0 ? null : CreateSnapshot("screen-fallback", approximate: true, settings, traces);
    }

    private WaveformSnapshot CreateSnapshot(string origin, bool approximate, ScopeSettings settings, List<WaveformTrace> traces)
    {
        long id = Interlocked.Increment(ref _captureCounter);
        string captureId = $"cap-{id:0000}";
        WaveformSnapshot snapshot = new(captureId, DateTimeOffset.Now, origin, approximate, settings, traces);
        Volatile.Write(ref _lastCapture, snapshot);
        return snapshot;
    }

    public async Task<Screenshot> ReadScreenshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Screenshot screenshot = await Task.Run(() => RequireClient().ReadScreenshot(), cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _lastScreenshot, screenshot);
            Volatile.Write(ref _lastScreenshotAtUtcTicks, screenshot.CapturedAt.UtcTicks);
            AddActivity("Scope", "info", "Captured the 800×480 scope screen.");
            return screenshot;
        }
        finally
        {
            _gate.Release();
            RaiseStateChanged();
        }
    }

    public async Task<string> SaveScreenshotPngAsync(string? filePath = null, CancellationToken cancellationToken = default)
    {
        Screenshot screenshot = await ReadScreenshotAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(CaptureDirectory);
        string path = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(CaptureDirectory, $"screen-{screenshot.CapturedAt:yyyyMMdd-HHmmss}.png")
            : Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllBytesAsync(path, screenshot.ToPng(), cancellationToken).ConfigureAwait(false);
        AddActivity("Scope", "success", $"Screenshot saved to {path}");
        return path;
    }

    public string? ExportLastWaveformCsv(string? filePath = null)
    {
        WaveformSnapshot? snapshot = Volatile.Read(ref _lastCapture);
        if (snapshot is null || snapshot.Traces.Count == 0)
        {
            return null;
        }

        List<WaveformTrace> traces = [.. snapshot.Traces.Where(t => t.Channel is 1 or 2)];
        if (traces.Count == 0)
        {
            return null;
        }

        int length = traces.Min(t => t.TimeSeconds.Length);
        Directory.CreateDirectory(CaptureDirectory);
        string path = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(CaptureDirectory, $"waveform-{snapshot.Timestamp:yyyyMMdd-HHmmss}.csv")
            : Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        StringBuilder csv = new();
        csv.Append("time_s");
        foreach (WaveformTrace trace in traces)
        {
            csv.Append(',').Append(trace.Label).Append("_V");
        }

        csv.AppendLine();
        WaveformTrace primary = traces[0];
        for (int i = 0; i < length; i++)
        {
            csv.Append(primary.TimeSeconds[i].ToString("G9", CultureInfo.InvariantCulture));
            foreach (WaveformTrace trace in traces)
            {
                csv.Append(',').Append(trace.Volts[i].ToString("G9", CultureInfo.InvariantCulture));
            }

            csv.AppendLine();
        }

        File.WriteAllText(path, csv.ToString(), Encoding.UTF8);
        AddActivity("Scope", "success", $"Waveform CSV saved to {path}");
        return path;
    }

    // ---- disposal --------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseClientLocked();
            SetState(ConnectionState.Disconnected, null);
        }
        finally
        {
            _gate.Release();
        }
    }
}
