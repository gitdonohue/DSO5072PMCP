using HantekDso.Core.Analysis;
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

/// <summary>
/// One displayed waveform capture. Composite is true when the scope returned only a subset of
/// the enabled channels in one read and the snapshot was assembled from multiple consecutive
/// reads (or a recent trace of the missing channel was carried over while the scope was free-running).
/// </summary>
public sealed record WaveformSnapshot(
    string CaptureId,
    DateTimeOffset Timestamp,
    string Origin,
    bool Approximate,
    ScopeSettings Settings,
    IReadOnlyList<WaveformTrace> Traces,
    bool Composite = false);

/// <summary>
/// One channel of the complete acquisition record in raw signed 16-bit counts (25 counts per
/// division, including the channel's vertical position).
/// </summary>
public sealed record FullBufferTrace(int Channel, string Label, short[] Samples, double VoltsPerDiv);

/// <summary>
/// Complete deep-memory acquisition record captured from the scope (4,000 / 20,000 / 40,000
/// points). The scope's on-screen window is a slice [WindowStartIndex, WindowStartIndex +
/// WindowPointCount) of this record. Time 0 is the trigger point at RecordPoints / 2; the record
/// spans 50 divisions around it.
/// </summary>
public sealed record FullBufferSnapshot(
    string CaptureId,
    DateTimeOffset Timestamp,
    string Origin,
    ScopeSettings Settings,
    IReadOnlyList<FullBufferTrace> Traces,
    int RecordPoints,
    int WindowStartIndex,
    int WindowPointCount)
{
    public double SampleIntervalSeconds => Settings.SecondsPerDiv() / Settings.PointsPerDiv();
    public double RecordDurationSeconds => RecordPoints * SampleIntervalSeconds;

    /// <summary>Time of a full-record sample relative to the trigger point (0 s = trigger).</summary>
    public double TimeAt(int index) => (index - RecordPoints / 2.0) * SampleIntervalSeconds;

    /// <summary>
    /// Builds a display-window-shaped snapshot from a slice of the full record so the main
    /// waveform plot can show any part of the buffer with the same calibrated axes.
    /// </summary>
    public WaveformSnapshot SliceToSnapshot(int startIndex, int pointCount, string? captureId = null, bool computeMeasurements = true)
    {
        int start = Math.Clamp(startIndex, 0, Math.Max(0, RecordPoints - 1));
        int count = Math.Clamp(pointCount, 2, RecordPoints - start);
        double dt = SampleIntervalSeconds;
        List<WaveformTrace> traces = [];
        foreach (FullBufferTrace trace in Traces)
        {
            if (trace.Samples.Length < start + count)
            {
                continue;
            }

            double[] time = new double[count];
            double[] volts = new double[count];
            sbyte[] raw = new sbyte[count];
            int position = Settings.PositionCounts(trace.Channel);
            double vdiv = Settings.VoltsPerDiv(trace.Channel);
            for (int i = 0; i < count; i++)
            {
                short sample = trace.Samples[start + i];
                time[i] = (start + i - RecordPoints / 2.0) * dt;
                volts[i] = (sample - position) * vdiv / ScopeTables.CountsPerDivision;
                raw[i] = (sbyte)Math.Clamp((int)sample, -127, 127);
            }

            SignalMeasurements? measurements = computeMeasurements ? SignalMeasurementEngine.Measure(time, volts) : null;
            traces.Add(new WaveformTrace(trace.Channel, trace.Label, raw, time, volts, dt, vdiv, measurements));
        }

        return new WaveformSnapshot(
            captureId ?? $"{CaptureId}-slice-{start}",
            DateTimeOffset.Now,
            "full-buffer",
            Approximate: false,
            Settings,
            traces);
    }
}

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
