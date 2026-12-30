using System.Globalization;
using HantekDso.Core.Models;
using HantekDso.Core.Settings;

namespace HantekDso.Core.Rendering;

/// <summary>
/// Renders the cached waveform or full-buffer snapshots as scope-style SVG or PNG images (no
/// external imaging dependencies). Used by the MCP <c>render_last_capture</c> tool.
/// </summary>
public static partial class CaptureImageRenderer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    internal readonly record struct Rgb(byte R, byte G, byte B);

    internal sealed record Series(
        int Channel,
        string Label,
        double VoltsPerDiv,
        double OffsetDivs,
        double[] TimeSeconds,
        double[] Volts,
        Rgb Color);

    internal sealed record BandSpec(double StartSeconds, double EndSeconds, string Label);

    internal sealed record ChartSpec(
        IReadOnlyList<Series> Series,
        double TMin,
        double TMax,
        double SecondsPerDiv,
        BandSpec? Band);

    internal sealed record HeaderInfo(
        string Title,
        string Subtitle,
        string Badge,
        Rgb BadgeColor,
        IReadOnlyList<(string Text, Rgb Color)> Legend,
        string Footer);

    internal const int CanvasWidth = 1200;
    private const int MaxRenderPoints = 1600;

    /// <summary>Pixel width of every rendered image.</summary>
    public const int ImageWidth = CanvasWidth;
    public const int WaveformSvgHeight = 600;
    public const int WaveformPngHeight = 620;
    public const int FullBufferSvgHeight = 870;
    public const int FullBufferPngHeight = 830;

    internal static readonly Rgb Background = new(10, 17, 32);
    internal static readonly Rgb PlotBackground = new(11, 21, 38);
    internal static readonly Rgb PlotBorder = new(30, 42, 68);
    internal static readonly Rgb GridLine = new(23, 37, 59);
    internal static readonly Rgb GridStrong = new(38, 55, 80);
    internal static readonly Rgb TriggerLine = new(124, 147, 181);
    internal static readonly Rgb TextPrimary = new(226, 232, 240);
    internal static readonly Rgb TextSecondary = new(148, 163, 184);
    internal static readonly Rgb TextMuted = new(100, 116, 139);
    internal static readonly Rgb Accent = new(125, 211, 252);
    internal static readonly Rgb Ch1Color = new(250, 204, 21);
    internal static readonly Rgb Ch2Color = new(34, 211, 238);
    internal static readonly Rgb WarnColor = new(253, 211, 77);
    internal static readonly Rgb BandColor = new(56, 189, 248);

    /// <summary>Renders the display-window snapshot (calibrated traces) as a standalone SVG document.</summary>
    public static string RenderWaveformSvg(WaveformSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return RenderWaveformSvgCore(snapshot);
    }

    /// <summary>Renders the display-window snapshot (calibrated traces) as a PNG image.</summary>
    public static byte[] RenderWaveformPng(WaveformSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return RenderWaveformPngCore(snapshot);
    }

    /// <summary>Renders the full deep-memory record (with the on-screen window shaded) and the window detail as SVG.</summary>
    public static string RenderFullBufferSvg(FullBufferSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return RenderFullBufferSvgCore(snapshot);
    }

    /// <summary>Renders the full deep-memory record (with the on-screen window shaded) and the window detail as PNG.</summary>
    public static byte[] RenderFullBufferPng(FullBufferSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return RenderFullBufferPngCore(snapshot);
    }

    // ---- shared data preparation ----------------------------------------

    internal static List<Series> BuildSeries(WaveformSnapshot snapshot, int maxPoints = MaxRenderPoints)
    {
        List<Series> series = [];
        foreach (WaveformTrace trace in snapshot.Traces)
        {
            int count = trace.TimeSeconds.Length;
            if (count == 0)
            {
                continue;
            }

            int stride = Math.Max(1, (int)Math.Ceiling(count / (double)maxPoints));
            int capacity = (count + stride - 1) / stride + 1;
            double[] time = new double[capacity];
            double[] volts = new double[capacity];
            int n = 0;
            for (int i = 0; i < count; i += stride)
            {
                time[n] = trace.TimeSeconds[i];
                volts[n] = trace.Volts[i];
                n++;
            }

            if ((count - 1) % stride != 0)
            {
                time[n] = trace.TimeSeconds[^1];
                volts[n] = trace.Volts[^1];
                n++;
            }

            if (n < capacity)
            {
                Array.Resize(ref time, n);
                Array.Resize(ref volts, n);
            }

            int offsetCounts = trace.Channel is 1 or 2 ? snapshot.Settings.PositionCounts(trace.Channel) : 0;
            double vdiv = trace.VoltsPerDiv > 0 ? trace.VoltsPerDiv : 1.0;
            series.Add(new Series(
                trace.Channel,
                trace.Label,
                vdiv,
                offsetCounts / (double)ScopeTables.CountsPerDivision,
                time,
                volts,
                ChannelColor(trace.Channel)));
        }

        return series;
    }

    private static Rgb ChannelColor(int channel) => channel == 1 ? Ch1Color : channel == 2 ? Ch2Color : Accent;

    internal static (double Min, double Max) TimeRange(IReadOnlyList<Series> series)
    {
        double min = double.MaxValue;
        double max = double.MinValue;
        foreach (Series s in series)
        {
            if (s.TimeSeconds.Length == 0)
            {
                continue;
            }

            min = Math.Min(min, s.TimeSeconds[0]);
            max = Math.Max(max, s.TimeSeconds[^1]);
        }

        if (min == double.MaxValue || max <= min)
        {
            return (-0.001, 0.001);
        }

        return (min, max);
    }

    internal static HeaderInfo BuildWaveformHeader(WaveformSnapshot snapshot, IReadOnlyList<Series> series, bool fancySeparators)
    {
        string sep = fancySeparators ? " · " : " | ";
        string title = $"Hantek DSO5000{sep}{snapshot.CaptureId}";
        int points = snapshot.Traces.Count > 0 ? snapshot.Traces[0].TimeSeconds.Length : 0;
        double dt = snapshot.Traces.Count > 0 ? snapshot.Traces[0].SampleIntervalSeconds : 0;
        (double tMin, double tMax) = TimeRange(series);
        string subtitle = string.Join(sep,
            ScopeFormat.DepthName(snapshot.Settings.StoreDepthValue),
            ScopeFormat.Timebase(snapshot.Settings.TimebaseIndex),
            $"{points:N0} pts",
            FmtTime(tMax - tMin),
            $"{FmtTime(dt)}/pt");
        string badge = snapshot.Approximate ? (fancySeparators ? "APPROX · SCREEN" : "APPROX - SCREEN") : snapshot.Composite ? "MERGED READS" : string.Empty;
        Rgb badgeColor = snapshot.Approximate ? WarnColor : Accent;
        List<(string Text, Rgb Color)> legend = [];
        foreach (Series s in series)
        {
            legend.Add(($"{s.Label}  {FmtVoltsPerDiv(s.VoltsPerDiv)}", s.Color));
        }

        string footer = $"Captured {snapshot.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", Inv)}";
        if (snapshot.Approximate)
        {
            footer += sep + "approximate trace extracted from the scope screen";
        }

        return new HeaderInfo(title, subtitle, badge, badgeColor, legend, footer);
    }

    internal static HeaderInfo BuildFullBufferHeader(FullBufferSnapshot snapshot, IReadOnlyList<Series> legendSeries, bool fancySeparators)
    {
        string sep = fancySeparators ? " · " : " | ";
        string title = $"Hantek DSO5000{sep}{snapshot.CaptureId}";
        double windowDuration = snapshot.WindowPointCount * snapshot.SampleIntervalSeconds;
        string subtitle = string.Join(sep,
            ScopeFormat.DepthName(snapshot.Settings.StoreDepthValue),
            ScopeFormat.Timebase(snapshot.Settings.TimebaseIndex),
            $"{snapshot.RecordPoints:N0} pts",
            FmtTime(snapshot.RecordDurationSeconds),
            $"window {snapshot.WindowPointCount:N0} pts ({FmtTime(windowDuration)})");
        List<(string Text, Rgb Color)> legend = [];
        foreach (Series s in legendSeries)
        {
            legend.Add(($"{s.Label}  {FmtVoltsPerDiv(s.VoltsPerDiv)}", s.Color));
        }

        string footer = $"Full record captured {snapshot.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", Inv)}{sep}times relative to trigger";
        return new HeaderInfo(title, subtitle, "FULL BUFFER", Accent, legend, footer);
    }

    // ---- shared chart geometry -------------------------------------------

    internal static int DivisionCount(ChartSpec spec)
    {
        if (spec.TMax <= spec.TMin || spec.SecondsPerDiv <= 0)
        {
            return 10;
        }

        double divisions = (spec.TMax - spec.TMin) / spec.SecondsPerDiv;
        return Math.Clamp((int)Math.Round(divisions, MidpointRounding.AwayFromZero), 2, 120);
    }

    internal static double XOf(double time, ChartSpec spec, double left, double plotWidth) =>
        left + (time - spec.TMin) / (spec.TMax - spec.TMin) * plotWidth;

    internal static double YDivOf(Series series, int index) =>
        series.Volts[index] / series.VoltsPerDiv + series.OffsetDivs;

    internal static List<(double Fraction, string Text)> AxisTicks(ChartSpec spec)
    {
        List<(double Fraction, string Text)> ticks = [];
        double span = spec.TMax - spec.TMin;
        if (span <= 0)
        {
            return ticks;
        }

        // Choose a 1-2-2.5-5-10 step that yields roughly five intervals across the plot, anchored at 0.
        double exponent = Math.Pow(10, Math.Floor(Math.Log10(span / 5.0)));
        double[] multiples = [1, 2, 2.5, 5, 10];
        double step = exponent;
        double bestDiff = double.MaxValue;
        foreach (double multiple in multiples)
        {
            double candidate = multiple * exponent;
            double diff = Math.Abs(span / candidate - 5.0);
            if (diff < bestDiff - 1e-12)
            {
                bestDiff = diff;
                step = candidate;
            }
        }

        double epsilon = step * 1e-6;
        double first = Math.Ceiling((spec.TMin - epsilon) / step) * step;
        for (double t = first; t <= spec.TMax + epsilon; t += step)
        {
            double value = Math.Abs(t) < epsilon ? 0 : t;
            double fraction = (value - spec.TMin) / span;
            if (fraction < -1e-6 || fraction > 1.0 + 1e-6)
            {
                continue;
            }

            ticks.Add((Math.Clamp(fraction, 0.0, 1.0), FmtTickTime(value)));
        }

        if (ticks.Count == 0)
        {
            for (int k = 0; k <= 4; k++)
            {
                double t = spec.TMin + span * k / 4.0;
                ticks.Add((k / 4.0, FmtTickTime(Math.Abs(t) < span * 1e-6 ? 0 : t)));
            }
        }

        return ticks;
    }

    private static string FmtTime(double seconds)
    {
        double abs = Math.Abs(seconds);
        if (abs >= 1.0 - 1e-12)
        {
            return seconds.ToString("0.###", Inv) + " s";
        }

        if (abs >= 1e-3 - 1e-15)
        {
            return (seconds * 1e3).ToString("0.###", Inv) + " ms";
        }

        if (abs >= 1e-6 - 1e-18)
        {
            return (seconds * 1e6).ToString("0.###", Inv) + " us";
        }

        return (seconds * 1e9).ToString("0.###", Inv) + " ns";
    }

    private static string FmtTickTime(double seconds)
    {
        double abs = Math.Abs(seconds);
        if (abs < 1e-15)
        {
            return "0 ms";
        }

        if (abs >= 1.0 - 1e-12)
        {
            return seconds.ToString("0.##", Inv) + " s";
        }

        if (abs >= 1e-3 - 1e-15)
        {
            return (seconds * 1e3).ToString("0.##", Inv) + " ms";
        }

        if (abs >= 1e-6 - 1e-18)
        {
            return (seconds * 1e6).ToString("0.##", Inv) + " us";
        }

        return (seconds * 1e9).ToString("0.##", Inv) + " ns";
    }

    private static string FmtVoltsPerDiv(double voltsPerDiv)
    {
        if (voltsPerDiv >= 1.0 - 1e-12)
        {
            return voltsPerDiv.ToString("0.###", Inv) + " V/div";
        }

        if (voltsPerDiv >= 1e-3 - 1e-15)
        {
            return (voltsPerDiv * 1e3).ToString("0.###", Inv) + " mV/div";
        }

        return (voltsPerDiv * 1e6).ToString("0.###", Inv) + " uV/div";
    }
}
