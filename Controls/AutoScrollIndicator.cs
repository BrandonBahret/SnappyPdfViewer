using System.Windows;
using System.Windows.Media;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Lightweight overlay that paints the browser-style middle-click autoscroll marker above
/// the Markdown viewport. The PDF canvas paints the same marker via <see cref="AutoScrollVisual"/>.
/// </summary>
public sealed class AutoScrollIndicator : FrameworkElement
{
    private Point _anchor;
    private Point _pointer;
    private bool _active;

    public AutoScrollIndicator()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    public bool IsActive => _active;

    public void Show(Point anchor, Point pointer)
    {
        _active = true;
        _anchor = anchor;
        _pointer = pointer;
        InvalidateVisual();
    }

    public void UpdatePointer(Point pointer)
    {
        if (!_active) return;
        _pointer = pointer;
        InvalidateVisual();
    }

    public void Hide()
    {
        if (!_active) return;
        _active = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_active)
            AutoScrollVisual.Draw(dc, _anchor, _pointer);
    }
}

/// <summary>Shared rendering for the middle-click autoscroll marker.</summary>
internal static class AutoScrollVisual
{
    private const double MarkerRadius = 17.5;

    private static readonly Brush ShadowBrush = CreateFrozenBrush(Color.FromArgb(85, 0, 0, 0));
    private static readonly Brush FaceBrush = CreateFrozenBrush(Color.FromArgb(232, 30, 33, 38));
    private static readonly Pen BorderPen = CreateFrozenPen(Color.FromArgb(238, 214, 219, 227), 1.35);
    private static readonly Brush IdleArrowBrush = CreateFrozenBrush(Color.FromArgb(190, 154, 163, 177));
    private static readonly Brush ActiveArrowBrush = CreateFrozenBrush(Color.FromRgb(143, 194, 255));
    private static readonly Brush CenterDotBrush = CreateFrozenBrush(Color.FromArgb(205, 190, 198, 210));

    private static readonly Geometry UpArrow = CreateFrozenArrow("M -3.8,-7.2 L 0,-12 L 3.8,-7.2 Z");
    private static readonly Geometry DownArrow = CreateFrozenArrow("M -3.8,7.2 L 0,12 L 3.8,7.2 Z");
    private static readonly Geometry LeftArrow = CreateFrozenArrow("M -7.2,-3.8 L -12,0 L -7.2,3.8 Z");
    private static readonly Geometry RightArrow = CreateFrozenArrow("M 7.2,-3.8 L 12,0 L 7.2,3.8 Z");

    public static void Draw(DrawingContext dc, Point anchor, Point pointer)
    {
        // Soft drop shadow keeps the marker readable on both white paper and dark mode.
        dc.DrawEllipse(ShadowBrush, null, new Point(anchor.X, anchor.Y + 1.5), MarkerRadius + 1.5, MarkerRadius + 1.5);
        dc.DrawEllipse(FaceBrush, BorderPen, anchor, MarkerRadius, MarkerRadius);

        bool up = pointer.Y < anchor.Y - AutoScrollPhysics.DeadZonePx;
        bool down = pointer.Y > anchor.Y + AutoScrollPhysics.DeadZonePx;
        bool left = pointer.X < anchor.X - AutoScrollPhysics.DeadZonePx;
        bool right = pointer.X > anchor.X + AutoScrollPhysics.DeadZonePx;

        dc.PushTransform(new TranslateTransform(anchor.X, anchor.Y));
        dc.DrawGeometry(up ? ActiveArrowBrush : IdleArrowBrush, null, UpArrow);
        dc.DrawGeometry(right ? ActiveArrowBrush : IdleArrowBrush, null, RightArrow);
        dc.DrawGeometry(down ? ActiveArrowBrush : IdleArrowBrush, null, DownArrow);
        dc.DrawGeometry(left ? ActiveArrowBrush : IdleArrowBrush, null, LeftArrow);
        dc.DrawEllipse(CenterDotBrush, null, new Point(0, 0), 1.45, 1.45);
        dc.Pop();
    }

    private static Geometry CreateFrozenArrow(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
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
