using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using PhantomDM.Domain;

namespace PhantomDM.App.Controls;

/// <summary>
/// Draws one block per download segment, filled proportionally to that
/// segment's downloaded bytes and colored by segment status.
/// </summary>
public sealed class SegmentedProgressBar : FrameworkElement
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments), typeof(IReadOnlyList<DownloadSegment>), typeof(SegmentedProgressBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TotalBytesProperty = DependencyProperty.Register(
        nameof(TotalBytes), typeof(long?), typeof(SegmentedProgressBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<DownloadSegment>? Segments
    {
        get => (IReadOnlyList<DownloadSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public long? TotalBytes
    {
        get => (long?)GetValue(TotalBytesProperty);
        set => SetValue(TotalBytesProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var track = TryFindResource("BrushTrack") as Brush ?? Brushes.LightGray;
        var accent = TryFindResource("BrushAccent") as Brush ?? Brushes.Teal;
        var success = TryFindResource("BrushSuccess") as Brush ?? Brushes.Green;
        var danger = TryFindResource("BrushDanger") as Brush ?? Brushes.Red;
        var warning = TryFindResource("BrushWarning") as Brush ?? Brushes.Orange;
        var border = TryFindResource("BrushBorder") as Brush ?? Brushes.Gray;

        dc.DrawRoundedRectangle(track, new Pen(border, 1), new Rect(0.5, 0.5, width - 1, height - 1), 3, 3);

        var segments = Segments;
        if (segments is null || segments.Count == 0) return;

        long total = TotalBytes ?? 0;
        if (total <= 0)
        {
            foreach (var s in segments)
                if (s.EndByte.HasValue) total = Math.Max(total, s.EndByte.Value + 1);
        }
        if (total <= 0) return;

        foreach (var segment in segments)
        {
            var startX = segment.StartByte * width / total;
            var endByte = segment.EndByte ?? total - 1;
            var segmentWidth = Math.Max(1, (endByte + 1 - segment.StartByte) * width / total);
            var length = segment.Length ?? Math.Max(1, total - segment.StartByte);
            var fraction = Math.Clamp((double)segment.DownloadedBytes / length, 0, 1);
            var brush = segment.Status switch
            {
                SegmentStatus.Completed => success,
                SegmentStatus.Failed => danger,
                SegmentStatus.Paused => warning,
                _ => accent,
            };
            if (fraction > 0)
            {
                dc.DrawRectangle(brush, null,
                    new Rect(startX + 1, 1, Math.Max(0, segmentWidth * fraction - 1), height - 2));
            }
            // Segment separator.
            if (startX > 0)
                dc.DrawLine(new Pen(border, 1), new Point(startX, 1), new Point(startX, height - 1));
        }
    }
}
