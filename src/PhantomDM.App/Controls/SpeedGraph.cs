using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using PhantomDM.Shared;

namespace PhantomDM.App.Controls;

/// <summary>
/// Custom-drawn speed graph: last 60 one-second samples, filled area + line,
/// peak label. Call Refresh() after adding a sample (binding a Queue would
/// not notify, so the details VM calls InvalidateVisual on a timer).
/// </summary>
public sealed class SpeedGraph : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IEnumerable<double>), typeof(SpeedGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<double>? Samples
    {
        get => (IEnumerable<double>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public void Refresh() => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 10 || height <= 10) return;

        var track = TryFindResource("BrushTrack") as Brush ?? Brushes.LightGray;
        var accent = TryFindResource("BrushAccent") as Brush ?? Brushes.Teal;
        var border = TryFindResource("BrushBorder") as Brush ?? Brushes.Gray;
        var muted = TryFindResource("BrushMuted") as Brush ?? Brushes.Gray;

        dc.DrawRoundedRectangle(track, new Pen(border, 1), new Rect(0.5, 0.5, width - 1, height - 1), 3, 3);

        // Horizontal grid lines at 25/50/75%.
        var gridPen = new Pen(border, 0.5) { DashStyle = DashStyles.Dot };
        for (var i = 1; i < 4; i++)
        {
            var y = height * i / 4;
            dc.DrawLine(gridPen, new Point(1, y), new Point(width - 1, y));
        }

        var samples = Samples?.ToList() ?? new List<double>();
        if (samples.Count == 0) return;
        var peak = Math.Max(samples.Max(), 1);

        var points = new List<Point>();
        for (var i = 0; i < samples.Count; i++)
        {
            var x = samples.Count == 1 ? width - 2 : 2 + i * (width - 4) / 59.0;
            var y = height - 2 - samples[i] / peak * (height - 14);
            points.Add(new Point(x, y));
        }

        // Filled area under the line.
        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(points[0].X, height - 1), isFilled: true, isClosed: true);
            foreach (var p in points) ctx.LineTo(p, isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(points[^1].X, height - 1), isStroked: false, isSmoothJoin: false);
        }
        area.Freeze();
        var fill = accent.Clone();
        fill.Opacity = 0.25;
        dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
            foreach (var p in points.Skip(1)) ctx.LineTo(p, isStroked: true, isSmoothJoin: true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(accent, 1.8), line);

        var label = new FormattedText(
            ByteSizeFormatter.FormatSpeed(peak),
            CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 10, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new Point(4, 2));
    }
}
