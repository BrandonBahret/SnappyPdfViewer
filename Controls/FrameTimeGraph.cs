using System.Windows;
using System.Windows.Media;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Compact frame-time bar graph for the performance HUD. The 60 FPS (16.7 ms) budget sits at
/// roughly three-quarter height; bars turn amber above 25 ms and red below 30 FPS.
/// </summary>
public sealed class FrameTimeGraph : FrameworkElement
{
    private const double BudgetMs = 1000.0 / 60.0;
    private const double WarnMs = 25.0;
    private const double BadMs = BudgetMs * 2.0; // 33.3 ms (below 30 FPS)

    private static readonly Brush BackgroundBrush = CreateFrozenBrush(Color.FromRgb(0x13, 0x15, 0x19));
    private static readonly Pen BorderPen = CreateFrozenPen(Color.FromRgb(0x30, 0x34, 0x3B), 1.0);
    private static readonly Pen BudgetPen = CreateFrozenPen(Color.FromArgb(0x90, 0x5C, 0x8F, 0xC9), 1.0);
    private static readonly Brush NormalBarBrush = CreateFrozenBrush(Color.FromRgb(0x8F, 0xB4, 0xE0));
    private static readonly Brush WarnBarBrush = CreateFrozenBrush(Color.FromRgb(0xE2, 0xB0, 0x62));
    private static readonly Brush BadBarBrush = CreateFrozenBrush(Color.FromRgb(0xE0, 0x7B, 0x6C));

    private readonly double[] _samples = new double[FrameMetricsMonitor.SampleCapacity];
    private int _sampleCount;

    /// <summary>Supplies the most recent frame intervals (milliseconds, oldest to newest).</summary>
    public void SetSamples(double[] samples, int count)
    {
        int n = Math.Clamp(count, 0, Math.Min(samples.Length, _samples.Length));
        if (n > 0) Array.Copy(samples, 0, _samples, 0, n);
        _sampleCount = n;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        dc.DrawRoundedRectangle(BackgroundBrush, BorderPen, new Rect(0, 0, w, h), 4, 4);

        const double padX = 2.0;
        const double padY = 2.0;
        double plotW = w - padX * 2;
        double plotH = h - padY * 2;
        double plotRight = w - padX;
        double plotBottom = h - padY;

        double maxSample = 0;
        for (int i = 0; i < _sampleCount; i++)
        {
            if (_samples[i] > maxSample) maxSample = _samples[i];
        }
        double scaleMax = Math.Max(BudgetMs * 1.35, maxSample * 1.08);

        // 60 FPS budget reference line.
        double budgetY = Math.Round(plotBottom - Math.Min(1.0, BudgetMs / scaleMax) * plotH) + 0.5;
        dc.DrawLine(BudgetPen, new Point(padX, budgetY), new Point(plotRight, budgetY));

        if (_sampleCount == 0) return;

        double slot = plotW / _samples.Length;
        double barW = Math.Max(1.0, slot - 1.0);
        for (int i = 0; i < _sampleCount; i++)
        {
            double value = _samples[i];
            double norm = Math.Clamp(value / scaleMax, 0.0, 1.0);
            double barH = Math.Max(1.0, norm * plotH);
            double x = plotRight - (_sampleCount - i) * slot + (slot - barW) * 0.5;
            double y = plotBottom - barH;
            Brush brush = value <= WarnMs ? NormalBarBrush : value <= BadMs ? WarnBarBrush : BadBarBrush;
            dc.DrawRectangle(brush, null, new Rect(x, y, barW, barH));
        }
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness);
        pen.Freeze();
        return pen;
    }
}
