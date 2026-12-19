using System.Windows;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Browser-style middle-click autoscroll physics: the pointer's offset from the clicked
/// anchor sets direction and speed, with a small dead zone around the anchor so the page
/// stays still until the pointer is deliberately moved.
/// </summary>
public static class AutoScrollPhysics
{
    public const double DeadZonePx = 20.0;

    private const double MaxVerticalSpeedPxPerSec = 2400.0;
    private const double MaxHorizontalSpeedPxPerSec = 1800.0;
    private const double SpeedCurveExponent = 1.35;

    /// <summary>
    /// Returns the scroll velocity in device-independent pixels per second.
    /// Positive X scrolls right; positive Y scrolls down.
    /// </summary>
    public static (double X, double Y) ComputeVelocity(
        Point anchor,
        Point pointer,
        double viewportWidth,
        double viewportHeight)
    {
        double vx = ComputeAxisVelocity(pointer.X - anchor.X, viewportWidth, MaxHorizontalSpeedPxPerSec);
        double vy = ComputeAxisVelocity(pointer.Y - anchor.Y, viewportHeight, MaxVerticalSpeedPxPerSec);
        return (vx, vy);
    }

    private static double ComputeAxisVelocity(double delta, double viewportExtent, double maxSpeed)
    {
        double distance = Math.Abs(delta);
        if (distance <= DeadZonePx) return 0.0;

        // Reaching roughly half a viewport away from the anchor gives top speed. Using the
        // viewport size keeps the feel consistent on small and large windows.
        double fullSpeedDistance = Math.Max(180.0, viewportExtent * 0.5);
        double ratio = Math.Clamp((distance - DeadZonePx) / fullSpeedDistance, 0.0, 1.0);
        double speed = maxSpeed * Math.Pow(ratio, SpeedCurveExponent);
        return Math.CopySign(speed, delta);
    }
}
