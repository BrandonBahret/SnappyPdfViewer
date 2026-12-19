using System.Windows.Media;

namespace SnappyPdfViewer.Services;

public readonly record struct FrameStats(double Fps, double AverageFrameMs, double MaxFrameMs, int SampleCount);

/// <summary>
/// Samples WPF frame pacing through CompositionTarget.Rendering. Subscribes only while the
/// performance overlay is active so idle rendering cost stays at zero when it is hidden.
/// </summary>
public sealed class FrameMetricsMonitor
{
    public const int SampleCapacity = 90;
    private const double MaxPlausibleFrameMs = 500.0;

    private readonly double[] _samples = new double[SampleCapacity];
    private int _writeIndex;
    private int _sampleCount;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;

    public bool IsRunning { get; private set; }

    public void Start()
    {
        if (IsRunning) return;
        Reset();
        CompositionTarget.Rendering += OnRendering;
        IsRunning = true;
    }

    public void Stop()
    {
        if (!IsRunning) return;
        CompositionTarget.Rendering -= OnRendering;
        IsRunning = false;
        Reset();
    }

    public void Reset()
    {
        Array.Clear(_samples, 0, _samples.Length);
        _writeIndex = 0;
        _sampleCount = 0;
        _lastRenderingTime = TimeSpan.MinValue;
    }

    public FrameStats GetStats()
    {
        if (_sampleCount == 0) return default;

        double total = 0;
        double max = 0;
        for (int i = 0; i < _sampleCount; i++)
        {
            double value = _samples[i];
            total += value;
            if (value > max) max = value;
        }

        double avg = total / _sampleCount;
        return new FrameStats(
            avg > 0.0001 ? 1000.0 / avg : 0,
            avg,
            max,
            _sampleCount);
    }

    /// <summary>
    /// Copies recent frame intervals in milliseconds (oldest to newest) into destination
    /// and returns the number of samples written.
    /// </summary>
    public int CopyRecentSamples(double[] destination)
    {
        int count = Math.Min(_sampleCount, destination.Length);
        int start = (_writeIndex - count + SampleCapacity) % SampleCapacity;
        for (int i = 0; i < count; i++)
        {
            destination[i] = _samples[(start + i) % SampleCapacity];
        }
        return count;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs args) return;

        TimeSpan renderingTime = args.RenderingTime;
        if (renderingTime == _lastRenderingTime) return; // Duplicate event raised for the same frame.

        TimeSpan previous = _lastRenderingTime;
        _lastRenderingTime = renderingTime;
        if (previous == TimeSpan.MinValue) return; // First frame only seeds the clock.

        double frameMs = (renderingTime - previous).TotalMilliseconds;
        if (frameMs <= 0) return;

        if (frameMs > MaxPlausibleFrameMs)
        {
            // Window minimized, occluded, or debugger paused; restart sampling cleanly.
            _writeIndex = 0;
            _sampleCount = 0;
            return;
        }

        _samples[_writeIndex] = frameMs;
        _writeIndex = (_writeIndex + 1) % SampleCapacity;
        if (_sampleCount < SampleCapacity) _sampleCount++;
    }
}
