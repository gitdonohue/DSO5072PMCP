using System.Globalization;
using HantekDso.Core.Models;
using HantekDso.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace HantekDso.App.Controls;

public sealed class ViewWindowChangedEventArgs(double start, double span) : EventArgs
{
    /// <summary>Start of the visible window as a fraction (0..1) of the full buffer.</summary>
    public double Start { get; } = start;

    /// <summary>Width of the visible window as a fraction (0..1) of the full buffer.</summary>
    public double Span { get; } = span;
}

/// <summary>
/// Small overview strip of the complete captured record. The highlighted solid box is the portion
/// shown by the main waveform plot (by default the scope's on-screen window); the dashed outline
/// marks the on-screen window when the main view has been panned elsewhere. Click or drag the box
/// to pan; double-click to return to the scope window. Shown when memory depth is above 4K.
/// </summary>
public sealed partial class BufferOverview : UserControl
{
    private static readonly Color GridColor = Color.FromArgb(255, 23, 37, 59);
    private static readonly Color TriggerLineColor = Color.FromArgb(255, 96, 125, 164);
    private static readonly Color Ch1Color = Color.FromArgb(255, 250, 204, 21);
    private static readonly Color Ch2Color = Color.FromArgb(255, 34, 211, 238);
    private static readonly Color AccentColor = Color.FromArgb(255, 56, 189, 248);
    private static readonly Color ScopeWindowColor = Color.FromArgb(210, 253, 211, 77);

    private const double Left = 10;
    private const double Right = 10;
    private const double Top = 22;
    private const double Bottom = 6;

    private FullBufferSnapshot? _full;
    private double _viewStart;
    private double _viewSpan = 1.0;
    private double _scopeStart;
    private double _scopeSpan;
    private double _width;
    private double _height;
    private bool _dragging;
    private double _grabOffset;

    public BufferOverview()
    {
        InitializeComponent();
    }

    public event EventHandler<ViewWindowChangedEventArgs>? ViewChanged;
    public event EventHandler? ResetRequested;

    /// <summary>Sets the full buffer and the slice currently shown in the main plot (in record sample indices).</summary>
    public void SetFullBuffer(FullBufferSnapshot? full, int viewStartIndex, int viewPointCount)
    {
        _full = full;
        if (full is null || full.RecordPoints <= 0)
        {
            _viewStart = 0;
            _viewSpan = 1;
            _scopeStart = 0;
            _scopeSpan = 1;
            UpdateLabels();
            Redraw();
            return;
        }

        double total = full.RecordPoints;
        _scopeStart = Math.Clamp(full.WindowStartIndex / total, 0.0, 1.0);
        _scopeSpan = Math.Clamp(full.WindowPointCount / total, 0.001, 1.0);
        _viewSpan = Math.Clamp(viewPointCount / total, 0.001, 1.0);
        _viewStart = Math.Clamp(viewStartIndex / total, 0.0, Math.Max(0.0, 1.0 - _viewSpan));
        UpdateLabels();
        Redraw();
    }

    /// <summary>Updates the highlighted window without raising <see cref="ViewChanged"/>.</summary>
    public void SetView(int viewStartIndex, int viewPointCount)
    {
        FullBufferSnapshot? full = _full;
        if (full is null || full.RecordPoints <= 0)
        {
            return;
        }

        double total = full.RecordPoints;
        double span = Math.Clamp(viewPointCount / total, 0.001, 1.0);
        double start = Math.Clamp(viewStartIndex / total, 0.0, Math.Max(0.0, 1.0 - span));
        if (Math.Abs(start - _viewStart) < 1e-12 && Math.Abs(span - _viewSpan) < 1e-12)
        {
            return;
        }

        _viewSpan = span;
        _viewStart = start;
        UpdateLabels();
        Redraw();
    }

    private void UpdateLabels()
    {
        FullBufferSnapshot? full = _full;
        if (full is null || full.RecordPoints <= 0)
        {
            BufferLabel.Text = "FULL BUFFER";
            ViewLabel.Text = string.Empty;
            return;
        }

        int viewPoints = Math.Max(2, (int)Math.Round(full.RecordPoints * _viewSpan));
        double viewSeconds = full.RecordDurationSeconds * _viewSpan;
        double zoom = _viewSpan > 0 ? 1.0 / _viewSpan : 1.0;
        BufferLabel.Text = $"FULL BUFFER · {full.RecordPoints:N0} pts · {ScopeFormat.Si(full.RecordDurationSeconds, "s")} · {ScopeFormat.DepthName(full.Settings.StoreDepthValue)}";
        ViewLabel.Text = $"VIEW · {viewPoints:N0} pts · {ScopeFormat.Si(viewSeconds, "s")} · {zoom.ToString("0.#", CultureInfo.InvariantCulture)}× zoom";
    }

    private void Frame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _width = e.NewSize.Width;
        _height = e.NewSize.Height;
        Redraw();
    }

    private void Redraw()
    {
        OverviewCanvas.Children.Clear();
        if (_width < 80 || _height < 30)
        {
            return;
        }

        double plotW = _width - Left - Right;
        double plotH = _height - Top - Bottom;
        if (plotW < 20 || plotH < 10)
        {
            return;
        }

        // Baseline and mid line.
        AddLine(Left, Top + plotH, Left + plotW, Top + plotH, GridColor, 1.0);
        AddLine(Left, Top + plotH / 2, Left + plotW, Top + plotH / 2, GridColor, 1.0);

        FullBufferSnapshot? full = _full;
        if (full is null || full.RecordPoints < 2)
        {
            return;
        }

        double centerY = Top + plotH / 2.0;
        double pxPerDiv = plotH / 8.0;
        int recordPoints = full.RecordPoints;

        // Trigger-time line at the centre of the record (time 0 = trigger).
        double triggerX = Left + plotW / 2.0;
        AddDashedLine(triggerX, Top, triggerX, Top + plotH, TriggerLineColor, 1.0, [3, 3]);

        // Mini traces of the whole record, downsampled to roughly one point per 0.7 px.
        foreach (FullBufferTrace trace in full.Traces.Where(t => t.Channel is 1 or 2))
        {
            int count = Math.Min(trace.Samples.Length, recordPoints);
            if (count < 2)
            {
                continue;
            }

            Color color = trace.Channel == 1 ? Ch1Color : Ch2Color;
            int stride = Math.Max(1, (int)Math.Ceiling(count / 1400.0));
            PointCollection points = [];
            double top = Top;
            double bottom = Top + plotH;
            void AddPoint(int index)
            {
                double yDiv = trace.Samples[index] / 25.0;
                double y = Math.Clamp(centerY - yDiv * pxPerDiv, top, bottom);
                double x = Left + index / (double)(recordPoints - 1) * plotW;
                points.Add(new Point(x, y));
            }

            for (int i = 0; i < count; i += stride)
            {
                AddPoint(i);
            }

            if ((count - 1) % stride != 0)
            {
                AddPoint(count - 1);
            }

            OverviewCanvas.Children.Add(new Polyline
            {
                Stroke = new SolidColorBrush(Color.FromArgb(230, color.R, color.G, color.B)),
                StrokeThickness = 1.25,
                StrokeLineJoin = PenLineJoin.Round,
                Points = points,
            });
        }

        // Dashed outline of the scope's on-screen window (visible when the view has been panned).
        double scopeLeft = Left + _scopeStart * plotW;
        double scopeWidth = Math.Max(3.0, _scopeSpan * plotW);
        Rectangle scopeBox = new()
        {
            Width = scopeWidth,
            Height = plotH,
            Stroke = new SolidColorBrush(ScopeWindowColor),
            StrokeThickness = 1.0,
            StrokeDashArray = [3, 2],
            Fill = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
        };
        Canvas.SetLeft(scopeBox, scopeLeft);
        Canvas.SetTop(scopeBox, Top);
        OverviewCanvas.Children.Add(scopeBox);

        // Dim everything outside the visible window and outline the window itself.
        double x0 = Left + _viewStart * plotW;
        double x1 = Left + Math.Min(1.0, _viewStart + _viewSpan) * plotW;
        if (x0 > Left + 0.5)
        {
            Rectangle leftShade = new()
            {
                Width = x0 - Left,
                Height = plotH,
                Fill = new SolidColorBrush(Color.FromArgb(110, 3, 7, 15)),
            };
            Canvas.SetLeft(leftShade, Left);
            Canvas.SetTop(leftShade, Top);
            OverviewCanvas.Children.Add(leftShade);
        }

        if (x1 < Left + plotW - 0.5)
        {
            Rectangle rightShade = new()
            {
                Width = Left + plotW - x1,
                Height = plotH,
                Fill = new SolidColorBrush(Color.FromArgb(110, 3, 7, 15)),
            };
            Canvas.SetLeft(rightShade, x1);
            Canvas.SetTop(rightShade, Top);
            OverviewCanvas.Children.Add(rightShade);
        }

        Rectangle window = new()
        {
            Width = Math.Max(4, x1 - x0),
            Height = plotH,
            Fill = new SolidColorBrush(Color.FromArgb(30, 56, 189, 248)),
            Stroke = new SolidColorBrush(AccentColor),
            StrokeThickness = 1.5,
            RadiusX = 2,
            RadiusY = 2,
        };
        Canvas.SetLeft(window, x0);
        Canvas.SetTop(window, Top);
        OverviewCanvas.Children.Add(window);

        // Grab handles on both sides of the viewport.
        AddHandle(x0, centerY - 6);
        AddHandle(x1, centerY - 6);
    }

    private void AddHandle(double x, double y)
    {
        Rectangle handle = new()
        {
            Width = 4,
            Height = 12,
            RadiusX = 2,
            RadiusY = 2,
            Fill = new SolidColorBrush(AccentColor),
        };
        Canvas.SetLeft(handle, x - 2);
        Canvas.SetTop(handle, y);
        OverviewCanvas.Children.Add(handle);
    }

    private void AddLine(double x1, double y1, double x2, double y2, Color color, double thickness)
    {
        OverviewCanvas.Children.Add(new Line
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

        OverviewCanvas.Children.Add(new Line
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

    // ---- pointer interaction: click/drag the viewport to pan ----

    private void Frame_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_full is null || _viewSpan >= 0.999 || _viewSpan <= 0 || _full.RecordPoints <= 0)
        {
            return;
        }

        double plotW = _width - Left - Right;
        if (plotW <= 10)
        {
            return;
        }

        double x = e.GetCurrentPoint(OverviewCanvas).Position.X;
        double fraction = Math.Clamp((x - Left) / plotW, 0.0, 1.0);
        if (fraction >= _viewStart && fraction <= _viewStart + _viewSpan)
        {
            _grabOffset = fraction - _viewStart;
        }
        else
        {
            // Clicking outside the window jumps it to be centred on the click.
            _grabOffset = _viewSpan / 2.0;
            MoveViewTo(fraction - _grabOffset);
        }

        _dragging = true;
        Frame.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Frame_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || _full is null)
        {
            return;
        }

        double plotW = _width - Left - Right;
        if (plotW <= 10)
        {
            return;
        }

        double x = e.GetCurrentPoint(OverviewCanvas).Position.X;
        double fraction = Math.Clamp((x - Left) / plotW, 0.0, 1.0);
        MoveViewTo(fraction - _grabOffset);
        e.Handled = true;
    }

    private void Frame_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Frame.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Frame_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
    }

    private void Frame_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_full is not null)
        {
            ResetRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void MoveViewTo(double requestedStart)
    {
        double start = Math.Clamp(requestedStart, 0.0, Math.Max(0.0, 1.0 - _viewSpan));
        if (Math.Abs(start - _viewStart) < 1e-7)
        {
            return;
        }

        _viewStart = start;
        UpdateLabels();
        Redraw();
        ViewChanged?.Invoke(this, new ViewWindowChangedEventArgs(_viewStart, _viewSpan));
    }
}
