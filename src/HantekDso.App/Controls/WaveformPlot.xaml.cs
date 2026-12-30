using System.Globalization;
using HantekDso.Core.Models;
using HantekDso.Core.Settings;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace HantekDso.App.Controls;

/// <summary>
/// Scope-style waveform plot drawn with WinUI shapes: graticule, CH1/CH2 traces, ground
/// markers, trigger-level line, time labels and an empty state. No third-party charting package.
/// </summary>
public sealed partial class WaveformPlot : UserControl
{
    private static readonly Color BackgroundColor = Color.FromArgb(255, 10, 17, 32);
    private static readonly Color GridColor = Color.FromArgb(255, 23, 37, 59);
    private static readonly Color GridStrongColor = Color.FromArgb(255, 35, 56, 88);
    private static readonly Color TriggerLineColor = Color.FromArgb(255, 96, 125, 164);
    private static readonly Color Ch1Color = Color.FromArgb(255, 250, 204, 21);
    private static readonly Color Ch2Color = Color.FromArgb(255, 34, 211, 238);
    private static readonly Color TextSecondary = Color.FromArgb(255, 148, 163, 184);
    private static readonly Color TextMuted = Color.FromArgb(255, 100, 116, 139);

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    private WaveformSnapshot? _snapshot;
    private double _width;
    private double _height;

    public WaveformPlot()
    {
        InitializeComponent();
        ShowEmpty("No oscilloscope connected", "Connect USB hardware or choose Simulator in the connection panel.");
    }

    public void ShowEmpty(string title, string subtitle)
    {
        _snapshot = null;
        EmptyTitle.Text = title;
        EmptySubtitle.Text = subtitle;
        EmptyPanel.Visibility = Visibility.Visible;
        Redraw();
    }

    public void ShowSnapshot(WaveformSnapshot snapshot)
    {
        _snapshot = snapshot;
        EmptyPanel.Visibility = Visibility.Collapsed;
        Redraw();
    }

    private void Frame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _width = e.NewSize.Width;
        _height = e.NewSize.Height;
        Redraw();
    }

    private void Redraw()
    {
        PlotCanvas.Children.Clear();
        if (_width < 80 || _height < 60)
        {
            return;
        }

        const double left = 14;
        const double right = 14;
        const double top = 14;
        const double bottom = 26;
        double plotW = _width - left - right;
        double plotH = _height - top - bottom;
        double centerX = left + plotW / 2.0;
        double centerY = top + plotH / 2.0;
        double pxPerDivY = plotH / 8.0;

        WaveformSnapshot? snapshot = _snapshot;
        bool hasData = snapshot is not null && snapshot.Traces.Count > 0;
        ScopeSettings? settings = snapshot?.Settings;

        double secondsPerDiv = settings?.SecondsPerDiv() ?? 0.0002;
        double tMin = -secondsPerDiv * 8.0;
        double tMax = secondsPerDiv * 8.0;
        if (hasData)
        {
            tMin = snapshot!.Traces.Min(t => t.TimeSeconds.Length > 0 ? t.TimeSeconds[0] : 0);
            tMax = snapshot.Traces.Max(t => t.TimeSeconds.Length > 0 ? t.TimeSeconds[^1] : 0);
        }

        if (tMax <= tMin)
        {
            tMax = tMin + secondsPerDiv * 16.0;
        }

        double X(double time) => left + (time - tMin) / (tMax - tMin) * plotW;
        double YDiv(double divisions) => centerY - divisions * pxPerDivY;

        // Horizontal graticule: ±4 divisions around screen centre.
        for (int k = -4; k <= 4; k++)
        {
            double y = YDiv(k);
            AddLine(left, y, left + plotW, y, k == 0 ? GridStrongColor : GridColor, k == 0 ? 1.0 : 1.0);
        }

        // Vertical graticule: one line per timebase division, plus the trigger-time line if it falls inside.
        int halfDivisions = (int)Math.Ceiling((tMax - tMin) / secondsPerDiv / 2.0) + 1;
        for (int k = -halfDivisions; k <= halfDivisions; k++)
        {
            if (k == 0)
            {
                continue;
            }

            double x = X(k * secondsPerDiv);
            if (x < left + 0.5 || x > left + plotW - 0.5)
            {
                continue;
            }

            AddLine(x, top, x, top + plotH, GridColor, 1.0);
        }

        double xTrigger = X(0);
        if (xTrigger >= left && xTrigger <= left + plotW)
        {
            AddDashedLine(xTrigger, top, xTrigger, top + plotH, TriggerLineColor, 1.0, [3, 4]);
        }

        // Frame ticks along the bottom edge.
        for (int k = 0; k <= 8; k++)
        {
            double x = left + plotW * k / 8.0;
            AddLine(x, top + plotH, x, top + plotH + 4, GridStrongColor, 1.0);
        }

        if (!hasData)
        {
            return;
        }

        // Ground markers for enabled channels (coloured arrow at the left edge, at POS counts).
        foreach (WaveformTrace trace in snapshot!.Traces.Where(t => t.Channel is 1 or 2))
        {
            int channel = trace.Channel;
            Color color = channel == 1 ? Ch1Color : Ch2Color;
            double groundY = YDiv(settings!.PositionCounts(channel) / 25.0);
            if (groundY >= top && groundY <= top + plotH)
            {
                Polygon marker = new()
                {
                    Fill = new SolidColorBrush(color),
                    Points = [new Point(left, groundY), new Point(left + 8, groundY - 4.5), new Point(left + 8, groundY + 4.5)],
                };
                PlotCanvas.Children.Add(marker);
            }
        }

        // Trigger level (dashed line in the trigger source channel colour) + right-edge arrow.
        if (settings is not null && settings.TriggerChannel is int triggerCh)
        {
            Color color = triggerCh == 1 ? Ch1Color : Ch2Color;
            double trigY = YDiv(settings.TriggerLevelCounts / 25.0);
            if (trigY >= top + 2 && trigY <= top + plotH - 2)
            {
                AddDashedLine(left, trigY, left + plotW, trigY, Color.FromArgb(150, color.R, color.G, color.B), 1.2, [5, 4]);
                Polygon arrow = new()
                {
                    Fill = new SolidColorBrush(color),
                    Points = [new Point(left + plotW - 12, trigY), new Point(left + plotW - 2, trigY - 5), new Point(left + plotW - 2, trigY + 5)],
                };
                PlotCanvas.Children.Add(arrow);
                AddText("T", left + plotW - 11, trigY - 15, color, 10, 14, FontWeights.SemiBold, TextAlignment.Center);
            }
        }

        // Traces: glow polyline underneath, crisp line on top.
        foreach (WaveformTrace trace in snapshot!.Traces.Where(t => t.Channel is 1 or 2))
        {
            int channel = trace.Channel;
            Color color = channel == 1 ? Ch1Color : Ch2Color;
            int offsetCounts = settings?.PositionCounts(channel) ?? 0;
            double vdiv = trace.VoltsPerDiv > 0 ? trace.VoltsPerDiv : 1.0;
            PointCollection points = BuildPoints(trace, vdiv, offsetCounts, left, plotW, top, plotH, tMin, tMax, pxPerDivY);

            Polyline glow = new()
            {
                Stroke = new SolidColorBrush(Color.FromArgb(34, color.R, color.G, color.B)),
                StrokeThickness = 6,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Points = points,
            };
            PlotCanvas.Children.Add(glow);

            // Each Polyline needs its own PointCollection instance (a collection cannot be shared between elements).
            PointCollection linePoints = [];
            foreach (Point point in points)
            {
                linePoints.Add(point);
            }

            Polyline line = new()
            {
                Stroke = new SolidColorBrush(color),
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Points = linePoints,
            };
            PlotCanvas.Children.Add(line);
        }

        // Legend chips inside the top-left corner.
        double legendY = top + 8;
        foreach (WaveformTrace trace in snapshot.Traces.Where(t => t.Channel is 1 or 2))
        {
            Color color = trace.Channel == 1 ? Ch1Color : Ch2Color;
            AddLegend(trace.Channel, color, left + 10, legendY, trace.VoltsPerDiv);
            legendY += 19;
        }

        AddText(ScopeFormat.Timebase(settings?.TimebaseIndex ?? 15), left + plotW - 120, top + 9, TextSecondary, 11, 112, FontWeights.Normal, TextAlignment.Right, MonoFont);

        if (snapshot.Approximate)
        {
            AddText("APPROX · FROM SCREEN", left + 10, top + plotH - 20, Color.FromArgb(255, 253, 211, 77), 10, 170, FontWeights.SemiBold);
        }
        else if (snapshot.Origin == "full-buffer")
        {
            AddText("FULL-BUFFER VIEW", left + 10, top + plotH - 20, Color.FromArgb(255, 125, 211, 252), 10, 170, FontWeights.SemiBold);
        }

        // Time labels along the bottom.
        AddText(ScopeFormat.Si(tMin, "s"), left, top + plotH + 6, TextMuted, 10, 90, FontWeights.Normal, TextAlignment.Left, MonoFont);
        if (xTrigger >= left + 30 && xTrigger <= left + plotW - 30)
        {
            AddText("0", xTrigger - 20, top + plotH + 6, TriggerLineColor, 10, 40, FontWeights.SemiBold, TextAlignment.Center, MonoFont);
        }

        AddText(ScopeFormat.Si(tMax, "s"), left + plotW - 90, top + plotH + 6, TextMuted, 10, 90, FontWeights.Normal, TextAlignment.Right, MonoFont);

        // Acquisition badge in the bottom-right corner; deep memory (20K/40K) is called out here too.
        int depth = settings?.StoreDepthValue ?? 0;
        string depthSuffix = depth > 0 ? $" · {ScopeFormat.DepthName(depth)} depth" : string.Empty;
        string badge = $"{snapshot.Traces[0].TimeSeconds.Length:N0} pts · {ScopeFormat.Si(SampleInterval(snapshot), "s")}/pt{depthSuffix}";
        AddText(badge, left + plotW - 280, top + plotH - 20, TextMuted, 10, 270, FontWeights.Normal, TextAlignment.Right, MonoFont);
    }

    private static double SampleInterval(WaveformSnapshot snapshot) =>
        snapshot.Traces.Count > 0 ? snapshot.Traces[0].SampleIntervalSeconds : 0;

    private static PointCollection BuildPoints(WaveformTrace trace, double voltsPerDiv, int offsetCounts,
        double left, double plotW, double top, double plotH, double tMin, double tMax, double pxPerDivY)
    {
        int count = trace.TimeSeconds.Length;
        PointCollection points = [];
        if (count == 0)
        {
            return points;
        }

        int maxPoints = 1600;
        int stride = Math.Max(1, (int)Math.Ceiling(count / (double)maxPoints));
        double centerY = top + plotH / 2.0;
        double plotRight = left + plotW;
        double topLimit = top + 1;
        double bottomLimit = top + plotH - 1;

        void AddSample(int i)
        {
            double x = left + (trace.TimeSeconds[i] - tMin) / (tMax - tMin) * plotW;
            double yDiv = trace.Volts[i] / voltsPerDiv + offsetCounts / 25.0;
            double y = centerY - yDiv * pxPerDivY;
            y = Math.Clamp(y, topLimit, bottomLimit);
            x = Math.Clamp(x, left, plotRight);
            points.Add(new Point(x, y));
        }

        for (int i = 0; i < count; i += stride)
        {
            AddSample(i);
        }

        if ((count - 1) % stride != 0)
        {
            AddSample(count - 1);
        }

        return points;
    }

    private void AddLegend(int channel, Color color, double x, double y, double voltsPerDiv)
    {
        Rectangle swatch = new()
        {
            Width = 12,
            Height = 3,
            RadiusX = 1.5,
            RadiusY = 1.5,
            Fill = new SolidColorBrush(color),
        };
        Canvas.SetLeft(swatch, x);
        Canvas.SetTop(swatch, y + 6);
        PlotCanvas.Children.Add(swatch);

        AddText($"CH{channel}  {ScopeFormat.EffectiveVoltsPerDiv(voltsPerDiv)}", x + 18, y, color, 11, 180, FontWeights.SemiBold, TextAlignment.Left, MonoFont);
    }

    private void AddLine(double x1, double y1, double x2, double y2, Color color, double thickness)
    {
        PlotCanvas.Children.Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
        });
    }

    private void AddDashedLine(double x1, double y1, double x2, double y2, Color color, double thickness, double[] pattern)
    {
        DoubleCollection dash = [];
        foreach (double value in pattern)
        {
            dash.Add(value);
        }

        PlotCanvas.Children.Add(new Line
        {
            X1 = x1,
            Y1 = y1,
            X2 = x2,
            Y2 = y2,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            StrokeDashArray = dash,
        });
    }

    private void AddText(string text, double x, double y, Color color, double fontSize, double width,
        Windows.UI.Text.FontWeight weight, TextAlignment alignment = TextAlignment.Left, FontFamily? font = null)
    {
        TextBlock block = new()
        {
            Text = text,
            FontSize = fontSize,
            Foreground = new SolidColorBrush(color),
            FontWeight = weight,
            Width = width,
            TextAlignment = alignment,
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (font is not null)
        {
            block.FontFamily = font;
        }

        Canvas.SetLeft(block, x);
        Canvas.SetTop(block, y);
        PlotCanvas.Children.Add(block);
    }
}
