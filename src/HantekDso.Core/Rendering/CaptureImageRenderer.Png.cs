using HantekDso.Core.Models;
using HantekDso.Core.Simulator;

namespace HantekDso.Core.Rendering;

public static partial class CaptureImageRenderer
{
    private enum TextAlign
    {
        Left,
        Center,
        Right,
    }

    private static byte[] RenderWaveformPngCore(WaveformSnapshot snapshot)
    {
        List<Series> series = BuildSeries(snapshot);
        (double tMin, double tMax) = TimeRange(series);
        ChartSpec chart = new(series, tMin, tMax, snapshot.Settings.SecondsPerDiv(), null);
        HeaderInfo header = BuildWaveformHeader(snapshot, series, fancySeparators: false);

        const int width = ImageWidth;
        const int height = WaveformPngHeight;
        RasterCanvas canvas = new(width, height, Background);
        DrawHeader(canvas, header, width);
        DrawPlot(canvas, chart, left: 96, top: 98, plotW: width - 96 - 32, plotH: 466, showBandLabel: false);
        DrawFooter(canvas, header.Footer, width, height);
        return RgbPngEncoder.Encode(canvas.Pixels, width, height);
    }

    private static byte[] RenderFullBufferPngCore(FullBufferSnapshot snapshot)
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
        HeaderInfo header = BuildFullBufferHeader(snapshot, wholeSeries, fancySeparators: false);

        const int width = ImageWidth;
        const int height = FullBufferPngHeight;
        RasterCanvas canvas = new(width, height, Background);
        DrawHeader(canvas, header, width);
        double windowMs = snapshot.WindowPointCount * snapshot.SampleIntervalSeconds;
        DrawCaption(canvas, 96, "FULL RECORD", $"{snapshot.RecordPoints:N0} PTS  {FmtTime(snapshot.RecordDurationSeconds)}  WINDOW SHADED", width, Accent);
        DrawPlot(canvas, fullChart, left: 96, top: 116, plotW: width - 96 - 32, plotH: 280, showBandLabel: true);
        DrawCaption(canvas, 444, "ON-SCREEN WINDOW", $"{snapshot.WindowPointCount:N0} PTS  {FmtTime(windowMs)}  INDEX {snapshot.WindowStartIndex:N0}-{winEndIndex:N0}", width, Accent);
        DrawPlot(canvas, windowChart, left: 96, top: 466, plotW: width - 96 - 32, plotH: 280, showBandLabel: false);
        DrawFooter(canvas, header.Footer, width, height);
        return RgbPngEncoder.Encode(canvas.Pixels, width, height);
    }

    private static void DrawHeader(RasterCanvas canvas, HeaderInfo header, int width)
    {
        canvas.DrawText(24, 14, header.Title, 3, TextPrimary);
        if (header.Badge.Length > 0)
        {
            canvas.DrawText(width - 26, 20, header.Badge, 2, header.BadgeColor, TextAlign.Right);
        }

        canvas.DrawText(24, 44, header.Subtitle, 2, TextSecondary);
        int x = 24;
        foreach ((string text, Rgb color) in header.Legend)
        {
            canvas.FillRect(x, 76, 20, 4, color);
            canvas.DrawText(x + 28, 68, text, 2, color);
            x += 28 + TinyFont5x7.MeasureWidth(text, 2) + 28;
        }
    }

    private static void DrawCaption(RasterCanvas canvas, int y, string left, string right, int width, Rgb leftColor)
    {
        canvas.DrawText(26, y, left, 2, leftColor);
        if (right.Length > 0)
        {
            canvas.DrawText(width - 26, y, right, 2, TextMuted, TextAlign.Right);
        }
    }

    private static void DrawFooter(RasterCanvas canvas, string footer, int width, int height)
    {
        canvas.DrawText(26, height - 18, footer, 1, TextMuted);
    }

    private static void DrawPlot(RasterCanvas canvas, ChartSpec spec, int left, int top, int plotW, int plotH, bool showBandLabel)
    {
        int bottom = top + plotH;
        double mid = top + plotH / 2.0;
        double pxPerDiv = plotH / 8.0;

        canvas.FillRect(left, top, plotW, plotH, PlotBackground);
        canvas.StrokeRect(left, top, plotW, plotH, PlotBorder);

        // Horizontal graticule (±4 divisions).
        for (int k = -4; k <= 4; k++)
        {
            int y = (int)Math.Round(mid - k * pxPerDiv);
            canvas.FillRect(left + 1, y, plotW - 2, 1, k == 0 ? GridStrong : GridLine);
        }

        // Vertical graticule: one line per timebase division (thinned for very wide records).
        int divisions = DivisionCount(spec);
        int step = divisions > 24 ? 5 : 1;
        for (int j = 0; j <= divisions; j += step)
        {
            int x = left + (int)Math.Round(plotW * j / (double)divisions);
            canvas.FillRect(x, top + 1, 1, plotH - 2, GridLine);
        }

        // On-screen window band (full-buffer view).
        if (spec.Band is { } band)
        {
            double x0 = Math.Clamp(XOf(band.StartSeconds, spec, left, plotW), left, left + plotW);
            double x1 = Math.Clamp(XOf(band.EndSeconds, spec, left, plotW), left, left + plotW);
            int ix0 = (int)Math.Round(x0);
            int ix1 = (int)Math.Round(x1);
            if (ix1 > ix0 + 1)
            {
                canvas.FillRectAlpha(ix0, top + 1, ix1 - ix0, plotH - 2, BandColor, 0.10);
                canvas.DrawDashedRect(ix0, top, ix1 - ix0, plotH, BandColor, 0.7, 5, 5);
                if (showBandLabel && ix1 - ix0 > 190)
                {
                    canvas.DrawText(ix0 + 8, top + 8, band.Label, 2, Accent);
                }
            }
        }

        // Trigger-time line at t = 0.
        if (spec.TMin < 0 && spec.TMax > 0)
        {
            double x = XOf(0, spec, left, plotW);
            canvas.DrawDashedLine(x, top + 1, x, bottom - 1, TriggerLine, 1, 1.0, 4, 4);
        }

        // Traces: soft glow under a crisp 2 px line, each channel scaled to its own V/div.
        foreach (Series s in spec.Series)
        {
            int count = s.TimeSeconds.Length;
            if (count < 2)
            {
                continue;
            }

            int[] xs = new int[count];
            int[] ys = new int[count];
            for (int i = 0; i < count; i++)
            {
                double x = XOf(s.TimeSeconds[i], spec, left, plotW);
                double y = mid - YDivOf(s, i) * pxPerDiv;
                y = Math.Clamp(y, top + 1, bottom - 1);
                xs[i] = (int)Math.Round(x);
                ys[i] = (int)Math.Round(y);
            }

            for (int i = 1; i < count; i++)
            {
                canvas.DrawLine(xs[i - 1], ys[i - 1], xs[i], ys[i], s.Color, 5, 0.13);
            }

            for (int i = 1; i < count; i++)
            {
                canvas.DrawLine(xs[i - 1], ys[i - 1], xs[i], ys[i], s.Color, 2, 1.0);
            }
        }

        // Y scale labels.
        canvas.DrawText(left - 10, top, "+4 DIV", 2, TextMuted, TextAlign.Right);
        canvas.DrawText(left - 10, (int)Math.Round(mid) - 7, "0", 2, TextMuted, TextAlign.Right);
        canvas.DrawText(left - 10, bottom - 14, "-4 DIV", 2, TextMuted, TextAlign.Right);

        // X tick labels.
        foreach ((double fraction, string text) in AxisTicks(spec))
        {
            int x = left + (int)Math.Round(plotW * fraction);
            TextAlign align = fraction <= 0.0001 ? TextAlign.Left : fraction >= 0.9999 ? TextAlign.Right : TextAlign.Center;
            canvas.DrawText(x, bottom + 10, text, 2, TextSecondary, align);
        }
    }

    private sealed class RasterCanvas
    {
        private readonly int _width;
        private readonly int _height;

        public RasterCanvas(int width, int height, Rgb background)
        {
            _width = width;
            _height = height;
            Pixels = new byte[width * height * 3];
            FillRect(0, 0, width, height, background);
        }

        public byte[] Pixels { get; }

        public void FillRect(int x, int y, int w, int h, Rgb color) => FillRectAlpha(x, y, w, h, color, 1.0);

        public void FillRectAlpha(int x, int y, int w, int h, Rgb color, double alpha)
        {
            if (w <= 0 || h <= 0)
            {
                return;
            }

            int x0 = Math.Clamp(x, 0, _width);
            int y0 = Math.Clamp(y, 0, _height);
            int x1 = Math.Clamp(x + w, 0, _width);
            int y1 = Math.Clamp(y + h, 0, _height);
            if (x1 <= x0 || y1 <= y0)
            {
                return;
            }

            if (alpha >= 0.999)
            {
                for (int yy = y0; yy < y1; yy++)
                {
                    int row = yy * _width * 3;
                    for (int xx = x0; xx < x1; xx++)
                    {
                        int p = row + xx * 3;
                        Pixels[p] = color.R;
                        Pixels[p + 1] = color.G;
                        Pixels[p + 2] = color.B;
                    }
                }

                return;
            }

            double inv = 1.0 - alpha;
            byte r = (byte)Math.Clamp((int)Math.Round(color.R * alpha), 0, 255);
            byte g = (byte)Math.Clamp((int)Math.Round(color.G * alpha), 0, 255);
            byte b = (byte)Math.Clamp((int)Math.Round(color.B * alpha), 0, 255);
            for (int yy = y0; yy < y1; yy++)
            {
                int row = yy * _width * 3;
                for (int xx = x0; xx < x1; xx++)
                {
                    int p = row + xx * 3;
                    Pixels[p] = (byte)(Pixels[p] * inv + r);
                    Pixels[p + 1] = (byte)(Pixels[p + 1] * inv + g);
                    Pixels[p + 2] = (byte)(Pixels[p + 2] * inv + b);
                }
            }
        }

        public void StrokeRect(int x, int y, int w, int h, Rgb color)
        {
            FillRect(x, y, w, 1, color);
            FillRect(x, y + h - 1, w, 1, color);
            FillRect(x, y, 1, h, color);
            FillRect(x + w - 1, y, 1, h, color);
        }

        public void DrawText(int x, int y, string text, int scale, Rgb color, TextAlign align = TextAlign.Left)
        {
            int width = TinyFont5x7.MeasureWidth(text, scale);
            int tx = align switch
            {
                TextAlign.Center => x - width / 2,
                TextAlign.Right => x - width,
                _ => x,
            };
            TinyFont5x7.DrawText(Pixels, _width, _height, tx, y, text, scale, (color.R, color.G, color.B));
        }

        public void DrawLine(double x0, double y0, double x1, double y1, Rgb color, int thickness, double alpha)
        {
            int ix0 = (int)Math.Round(x0);
            int iy0 = (int)Math.Round(y0);
            int ix1 = (int)Math.Round(x1);
            int iy1 = (int)Math.Round(y1);
            int dx = Math.Abs(ix1 - ix0);
            int sx = ix0 < ix1 ? 1 : -1;
            int dy = -Math.Abs(iy1 - iy0);
            int sy = iy0 < iy1 ? 1 : -1;
            int err = dx + dy;
            int t = Math.Max(1, thickness);
            int offset = -(t / 2);

            while (true)
            {
                FillRectAlpha(ix0 + offset, iy0 + offset, t, t, color, alpha);
                if (ix0 == ix1 && iy0 == iy1)
                {
                    break;
                }

                int e2 = 2 * err;
                if (e2 >= dy)
                {
                    err += dy;
                    ix0 += sx;
                }

                if (e2 <= dx)
                {
                    err += dx;
                    iy0 += sy;
                }
            }
        }

        public void DrawDashedLine(double x0, double y0, double x1, double y1, Rgb color, int thickness, double alpha, int dashOn, int dashOff)
        {
            double dx = x1 - x0;
            double dy = y1 - y0;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 0.5)
            {
                return;
            }

            double ux = dx / length;
            double uy = dy / length;
            double position = 0;
            bool draw = true;
            while (position < length)
            {
                double segment = draw ? dashOn : dashOff;
                double end = Math.Min(length, position + segment);
                if (draw)
                {
                    DrawLine(x0 + ux * position, y0 + uy * position, x0 + ux * end, y0 + uy * end, color, thickness, alpha);
                }

                position = end;
                draw = !draw;
            }
        }

        public void DrawDashedRect(int x, int y, int w, int h, Rgb color, double alpha, int dashOn, int dashOff)
        {
            DrawDashedLine(x, y, x + w - 1, y, color, 1, alpha, dashOn, dashOff);
            DrawDashedLine(x, y + h - 1, x + w - 1, y + h - 1, color, 1, alpha, dashOn, dashOff);
            DrawDashedLine(x, y, x, y + h - 1, color, 1, alpha, dashOn, dashOff);
            DrawDashedLine(x + w - 1, y, x + w - 1, y + h - 1, color, 1, alpha, dashOn, dashOff);
        }
    }
}
