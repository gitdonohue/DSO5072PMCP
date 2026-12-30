using System.Globalization;
using System.Net;
using System.Text;
using HantekDso.Core.Models;

namespace HantekDso.Core.Rendering;

public static partial class CaptureImageRenderer
{
    private const string SvgFont = "ui-monospace, SFMono-Regular, Consolas, 'Cascadia Mono', monospace";

    private static string RenderWaveformSvgCore(WaveformSnapshot snapshot)
    {
        List<Series> series = BuildSeries(snapshot);
        (double tMin, double tMax) = TimeRange(series);
        ChartSpec chart = new(series, tMin, tMax, snapshot.Settings.SecondsPerDiv(), null);
        HeaderInfo header = BuildWaveformHeader(snapshot, series, fancySeparators: true);

        const int width = ImageWidth;
        const int height = WaveformSvgHeight;
        StringBuilder sb = new(64 * 1024);
        BeginSvg(sb, width, height);
        AppendSvgHeader(sb, header, width, legendBaseline: 88);
        AppendSvgPlot(sb, chart, left: 64, top: 106, plotW: width - 64 - 28, plotH: 428, showBandLabel: false);
        AppendSvgFooter(sb, header.Footer, width, height);
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string RenderFullBufferSvgCore(FullBufferSnapshot snapshot)
    {
        WaveformSnapshot whole = snapshot.SliceToSnapshot(0, snapshot.RecordPoints, computeMeasurements: false);
        List<Series> wholeSeries = BuildSeries(whole);
        (double fullMin, double fullMax) = TimeRange(wholeSeries);
        WaveformSnapshot window = snapshot.SliceToSnapshot(snapshot.WindowStartIndex, snapshot.WindowPointCount, computeMeasurements: false);
        List<Series> windowSeries = BuildSeries(window);
        (double winMin, double winMax) = TimeRange(windowSeries);
        double winStartTime = snapshot.TimeAt(snapshot.WindowStartIndex);
        int winEndIndex = Math.Min(snapshot.RecordPoints - 1, snapshot.WindowStartIndex + snapshot.WindowPointCount - 1);
        double winEndTime = snapshot.TimeAt(winEndIndex);
        BandSpec band = new(winStartTime, winEndTime, "ON-SCREEN WINDOW");

        ChartSpec fullChart = new(wholeSeries, fullMin, fullMax, snapshot.Settings.SecondsPerDiv(), band);
        ChartSpec windowChart = new(windowSeries, winMin, winMax, snapshot.Settings.SecondsPerDiv(), null);
        HeaderInfo header = BuildFullBufferHeader(snapshot, wholeSeries, fancySeparators: true);

        const int width = ImageWidth;
        const int height = FullBufferSvgHeight;
        StringBuilder sb = new(96 * 1024);
        BeginSvg(sb, width, height);
        AppendSvgHeader(sb, header, width, legendBaseline: 88);

        double windowMs = snapshot.WindowPointCount * snapshot.SampleIntervalSeconds;
        AppendSvgCaption(sb, 114, "FULL RECORD", $"{snapshot.RecordPoints:N0} pts · {FmtTime(snapshot.RecordDurationSeconds)} · on-screen window shaded", width, Accent);
        AppendSvgPlot(sb, fullChart, left: 64, top: 124, plotW: width - 64 - 28, plotH: 300, showBandLabel: true);

        AppendSvgCaption(sb, 486, "ON-SCREEN WINDOW", $"{snapshot.WindowPointCount:N0} pts · {FmtTime(windowMs)} · record index {snapshot.WindowStartIndex:N0}-{winEndIndex:N0}", width, Accent);
        AppendSvgPlot(sb, windowChart, left: 64, top: 496, plotW: width - 64 - 28, plotH: 300, showBandLabel: false);

        AppendSvgFooter(sb, header.Footer, width, height);
        sb.Append("</svg>");
        return sb.ToString();
    }

    private static void BeginSvg(StringBuilder sb, int width, int height)
    {
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(width)
            .Append("\" height=\"").Append(height)
            .Append("\" viewBox=\"0 0 ").Append(width).Append(' ').Append(height)
            .Append("\" font-family=\"").Append(SvgFont).Append("\">");
        sb.Append("<rect width=\"").Append(width).Append("\" height=\"").Append(height)
            .Append("\" rx=\"18\" fill=\"").Append(Hex(Background))
            .Append("\" stroke=\"").Append(Hex(PlotBorder)).Append("\"/>");
    }

    private static void AppendSvgHeader(StringBuilder sb, HeaderInfo header, int width, double legendBaseline)
    {
        SvgText(sb, 32, 37, header.Title, 20, TextPrimary, weight: "650");
        if (header.Badge.Length > 0)
        {
            SvgText(sb, width - 32, 37, header.Badge, 12.5, header.BadgeColor, anchor: "end", weight: "650", letterSpacing: "0.07em");
        }

        SvgText(sb, 32, 61, header.Subtitle, 12.5, TextSecondary);

        double x = 32;
        foreach ((string text, Rgb color) in header.Legend)
        {
            double swatchY = legendBaseline - 4;
            sb.Append("<line x1=\"").Append(N(x)).Append("\" y1=\"").Append(N(swatchY))
                .Append("\" x2=\"").Append(N(x + 20)).Append("\" y2=\"").Append(N(swatchY))
                .Append("\" stroke=\"").Append(Hex(color)).Append("\" stroke-width=\"3.5\" stroke-linecap=\"round\"/>");
            SvgText(sb, x + 28, legendBaseline, text, 12.5, color, weight: "600");
            x += 28 + text.Length * 7.6 + 26;
        }
    }

    private static void AppendSvgCaption(StringBuilder sb, double baseline, string left, string right, int width, Rgb leftColor)
    {
        SvgText(sb, 32, baseline, left, 11, leftColor, weight: "650", letterSpacing: "0.09em");
        if (right.Length > 0)
        {
            SvgText(sb, width - 32, baseline, right, 10.5, TextMuted, anchor: "end");
        }
    }

    private static void AppendSvgFooter(StringBuilder sb, string footer, int width, int height)
    {
        SvgText(sb, 32, height - 18, footer, 10.5, TextMuted);
    }

    private static void AppendSvgPlot(StringBuilder sb, ChartSpec spec, double left, double top, double plotW, double plotH, bool showBandLabel)
    {
        double bottom = top + plotH;
        double mid = top + plotH / 2.0;
        double pxPerDiv = plotH / 8.0;

        sb.Append("<rect x=\"").Append(N(left)).Append("\" y=\"").Append(N(top))
            .Append("\" width=\"").Append(N(plotW)).Append("\" height=\"").Append(N(plotH))
            .Append("\" fill=\"").Append(Hex(PlotBackground)).Append("\" stroke=\"").Append(Hex(PlotBorder)).Append("\"/>");

        // Horizontal graticule (±4 divisions).
        for (int k = -4; k <= 4; k++)
        {
            double y = mid - k * pxPerDiv;
            sb.Append("<line x1=\"").Append(N(left)).Append("\" y1=\"").Append(N(y))
                .Append("\" x2=\"").Append(N(left + plotW)).Append("\" y2=\"").Append(N(y))
                .Append("\" stroke=\"").Append(Hex(k == 0 ? GridStrong : GridLine)).Append("\" stroke-width=\"1\"/>");
        }

        // Vertical graticule: one line per timebase division (thinned for very wide records).
        int divisions = DivisionCount(spec);
        int step = divisions > 24 ? 5 : 1;
        for (int j = 0; j <= divisions; j += step)
        {
            double x = left + plotW * j / divisions;
            sb.Append("<line x1=\"").Append(N(x)).Append("\" y1=\"").Append(N(top))
                .Append("\" x2=\"").Append(N(x)).Append("\" y2=\"").Append(N(bottom))
                .Append("\" stroke=\"").Append(Hex(GridLine)).Append("\" stroke-width=\"1\"/>");
        }

        // On-screen window band (full-buffer view).
        if (spec.Band is { } band)
        {
            double x0 = Math.Clamp(XOf(band.StartSeconds, spec, left, plotW), left, left + plotW);
            double x1 = Math.Clamp(XOf(band.EndSeconds, spec, left, plotW), left, left + plotW);
            if (x1 > x0 + 1)
            {
                sb.Append("<rect x=\"").Append(N(x0)).Append("\" y=\"").Append(N(top))
                    .Append("\" width=\"").Append(N(x1 - x0)).Append("\" height=\"").Append(N(plotH))
                    .Append("\" fill=\"").Append(Hex(BandColor)).Append("\" fill-opacity=\"0.09\" stroke=\"").Append(Hex(BandColor))
                    .Append("\" stroke-opacity=\"0.65\" stroke-dasharray=\"5 5\"/>");
                if (showBandLabel && x1 - x0 > 150)
                {
                    SvgText(sb, x0 + 8, top + 18, band.Label, 10.5, Accent, weight: "650", letterSpacing: "0.06em");
                }
            }
        }

        // Trigger-time line at t = 0.
        if (spec.TMin < 0 && spec.TMax > 0)
        {
            double x = XOf(0, spec, left, plotW);
            sb.Append("<line x1=\"").Append(N(x)).Append("\" y1=\"").Append(N(top))
                .Append("\" x2=\"").Append(N(x)).Append("\" y2=\"").Append(N(bottom))
                .Append("\" stroke=\"").Append(Hex(TriggerLine)).Append("\" stroke-width=\"1\" stroke-dasharray=\"4 4\"/>");
        }

        // Traces: soft glow under a crisp line, each scaled to its own V/div on the shared grid.
        foreach (Series s in spec.Series)
        {
            if (s.TimeSeconds.Length < 2)
            {
                continue;
            }

            StringBuilder path = new(s.TimeSeconds.Length * 14);
            for (int i = 0; i < s.TimeSeconds.Length; i++)
            {
                double x = XOf(s.TimeSeconds[i], spec, left, plotW);
                double y = mid - YDivOf(s, i) * pxPerDiv;
                y = Math.Clamp(y, top + 1, bottom - 1);
                path.Append(i == 0 ? 'M' : 'L').Append(N(x)).Append(' ').Append(N(y));
                if (i + 1 < s.TimeSeconds.Length)
                {
                    path.Append(' ');
                }
            }

            string d = path.ToString();
            string hex = Hex(s.Color);
            sb.Append("<path d=\"").Append(d).Append("\" fill=\"none\" stroke=\"").Append(hex)
                .Append("\" stroke-opacity=\"0.13\" stroke-width=\"4.5\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
            sb.Append("<path d=\"").Append(d).Append("\" fill=\"none\" stroke=\"").Append(hex)
                .Append("\" stroke-width=\"1.8\" stroke-linejoin=\"round\" stroke-linecap=\"round\"/>");
        }

        // Y scale labels.
        SvgText(sb, left - 10, top + 11, "+4 div", 10.5, TextMuted, anchor: "end");
        SvgText(sb, left - 10, mid + 4, "0", 10.5, TextMuted, anchor: "end");
        SvgText(sb, left - 10, bottom, "-4 div", 10.5, TextMuted, anchor: "end");

        // X tick labels.
        foreach ((double fraction, string text) in AxisTicks(spec))
        {
            double x = left + plotW * fraction;
            string anchor = fraction <= 0.0001 ? "start" : fraction >= 0.9999 ? "end" : "middle";
            SvgText(sb, x, bottom + 22, text, 10.5, TextSecondary, anchor: anchor);
        }
    }

    private static void SvgText(StringBuilder sb, double x, double y, string text, double fontSize, Rgb color,
        string? anchor = null, string? weight = null, string? letterSpacing = null)
    {
        sb.Append("<text x=\"").Append(N(x)).Append("\" y=\"").Append(N(y))
            .Append("\" font-size=\"").Append(N(fontSize)).Append("\" fill=\"").Append(Hex(color)).Append('"');
        if (anchor is not null)
        {
            sb.Append(" text-anchor=\"").Append(anchor).Append('"');
        }

        if (weight is not null)
        {
            sb.Append(" font-weight=\"").Append(weight).Append('"');
        }

        if (letterSpacing is not null)
        {
            sb.Append(" letter-spacing=\"").Append(letterSpacing).Append('"');
        }

        sb.Append('>').Append(WebUtility.HtmlEncode(text)).Append("</text>");
    }

    private static string Hex(Rgb color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
