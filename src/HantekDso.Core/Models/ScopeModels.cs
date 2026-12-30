using HantekDso.Core.Settings;

namespace HantekDso.Core.Models;

/// <summary>One raw channel record returned by the scope's waveform command (signed 8-bit screen counts).</summary>
public sealed class RawWaveform
{
    public RawWaveform(int source, sbyte[] samples, int declaredLength)
    {
        Source = source;
        Samples = samples;
        DeclaredLength = declaredLength;
    }

    /// <summary>0 = CH1, 1 = CH2, 2 = scope math.</summary>
    public int Source { get; }

    public sbyte[] Samples { get; }
    public int DeclaredLength { get; }
}

/// <summary>Host-side automatic measurements for a single trace.</summary>
public sealed record SignalMeasurements(
    double Vpp,
    double Vmax,
    double Vmin,
    double Mean,
    double Rms,
    double? FrequencyHz,
    double? PeriodSeconds,
    double? PositiveWidthSeconds,
    double? DutyCyclePercent,
    double? RiseTimeSeconds);

/// <summary>A calibrated trace: raw sample counts plus time/voltage arrays and measurements.</summary>
public sealed record WaveformTrace(
    int Channel,
    string Label,
    sbyte[] RawSamples,
    double[] TimeSeconds,
    double[] Volts,
    double SampleIntervalSeconds,
    double VoltsPerDiv,
    SignalMeasurements? Measurements);

public sealed record WaveformSnapshot(
    string CaptureId,
    DateTimeOffset Timestamp,
    string Origin,
    bool Approximate,
    ScopeSettings Settings,
    IReadOnlyList<WaveformTrace> Traces);

public sealed record ConnectionInfo(
    string DeviceId,
    string DeviceName,
    string TransportName,
    bool IsSimulated,
    DateTimeOffset ConnectedAt);

public sealed record ScopeDeviceInfo(
    string Id,
    string Name,
    string Transport,
    string Detail,
    bool IsSimulated,
    bool Available = true);

public sealed record ChannelUpdate(
    bool? Enabled = null,
    double? VoltsPerDiv = null,
    string? Coupling = null,
    double? ProbeFactor = null,
    bool? BandwidthLimit20MHz = null,
    double? OffsetVolts = null);

public sealed record TriggerUpdate(
    string? Type = null,
    string? Source = null,
    string? Mode = null,
    string? Coupling = null,
    string? Slope = null,
    double? LevelVolts = null,
    double? HoldoffSeconds = null);

public sealed record AcquisitionUpdate(
    string? Mode = null,
    int? Averages = null,
    string? MemoryDepth = null);

public sealed record ActivityEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string Source,
    string Level,
    string Message,
    string? Detail = null);

public sealed record ScopeStatus(
    bool Connected,
    string State,
    ConnectionInfo? Device,
    string? LastError,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? LastCaptureAt,
    string? LastCaptureId,
    bool? LastCaptureApproximate,
    DateTimeOffset? LastScreenshotAt,
    ScopeSettings? Settings);
