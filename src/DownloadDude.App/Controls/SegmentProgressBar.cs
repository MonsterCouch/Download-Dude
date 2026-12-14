using DownloadDude.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace DownloadDude.App.Controls;

/// <summary>
/// IDM-style multi-segment progress bar showing live byte-range progress for every active/split connection.
/// </summary>
public sealed class SegmentProgressBar : Grid
{
    private static readonly SolidColorBrush TrackBrush = new(Color.FromArgb(40, 148, 163, 184));
    private static readonly SolidColorBrush CompletedSegBrush = new(Color.FromArgb(255, 34, 197, 94));
    private static readonly SolidColorBrush ActiveSegBrush = new(Color.FromArgb(255, 14, 165, 233));
    private static readonly SolidColorBrush ActiveTipBrush = new(Color.FromArgb(255, 249, 115, 22));
    private static readonly SolidColorBrush PausedSegBrush = new(Color.FromArgb(255, 245, 158, 11));
    private static readonly SolidColorBrush DividerBrush = new(Color.FromArgb(140, 15, 23, 42));

    private readonly Canvas _canvas = new();
    private List<DownloadSegment> _segments = [];
    private long _totalBytes;
    private DownloadStatus _status;

    public SegmentProgressBar()
    {
        Height = 20;
        CornerRadius = new CornerRadius(5);
        Background = TrackBrush;
        Children.Add(_canvas);
        SizeChanged += (_, _) => Redraw();
    }

    public void UpdateSegments(IReadOnlyList<DownloadSegment> segments, long? totalBytes, DownloadStatus status)
    {
        _segments = segments.Select(s => s.Clone()).ToList();
        _totalBytes = totalBytes ?? 0;
        _status = status;
        Redraw();
    }

    private void Redraw()
    {
        _canvas.Children.Clear();
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 2 || height <= 2) return;

        if (_status == DownloadStatus.Completed)
        {
            AddRect(0, width, height, CompletedSegBrush);
            return;
        }

        if (_totalBytes <= 0 || _segments.Count == 0)
            return;

        foreach (var seg in _segments)
        {
            double xStart = Math.Clamp((double)seg.StartOffset / _totalBytes * width, 0, width);
            double xEnd = seg.EndOffset >= 0
                ? Math.Clamp((double)(seg.EndOffset + 1) / _totalBytes * width, xStart, width)
                : width;

            double segWidth = Math.Max(0, xEnd - xStart);
            double segDownloaded = Math.Clamp((double)seg.DownloadedBytes / _totalBytes * width, 0, segWidth);
            if (seg.DownloadedBytes > 0 && segDownloaded < 2.0 && segWidth >= 2.0)
                segDownloaded = 2.0; // ensure active segments on multi-GB files remain immediately visible

            if (segDownloaded > 0.5)
            {
                var brush = seg.State == SegmentState.Completed
                    ? CompletedSegBrush
                    : (_status == DownloadStatus.Paused ? PausedSegBrush : ActiveSegBrush);
                AddRect(xStart, segDownloaded, height, brush);

                // Tiny orange glowing tip on active download heads so you can watch chunks race
                if (seg.State == SegmentState.Active && _status == DownloadStatus.Downloading && segDownloaded >= 2.0)
                {
                    AddRect(xStart + Math.Max(0, segDownloaded - 2.5), Math.Min(2.5, segDownloaded), height, ActiveTipBrush);
                }
            }

            // Subtle segment boundary divider line
            if (xStart > 1)
            {
                AddRect(xStart, 1, height, DividerBrush);
            }
        }
    }

    private void AddRect(double left, double width, double height, Brush fill)
    {
        if (width <= 0) return;
        var rect = new Rectangle
        {
            Width = width,
            Height = height,
            Fill = fill
        };
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, 0);
        _canvas.Children.Add(rect);
    }
}
