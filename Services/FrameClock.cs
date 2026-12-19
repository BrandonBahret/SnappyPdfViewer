using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Drives per-frame animation callbacks on the UI thread.
/// <para>
/// <b>VSync on (default):</b> ticks once per WPF composition frame via
/// <see cref="CompositionTarget.Rendering"/>, keeping motion locked to the display refresh.
/// </para>
/// <para>
/// <b>VSync off:</b> ticks from a ~1 ms high-resolution waitable timer on a background thread
/// and posts coalesced callbacks at <see cref="DispatcherPriority.Render"/>. Animation and canvas
/// invalidation are decoupled from the vsync'd composition clock, so WPF can redraw multiple
/// times per display refresh (higher frame throughput, lower input latency, possible tearing).
/// The physical display still refreshes at the monitor's rate because DWM composites windows.
/// </para>
/// </summary>
public sealed class FrameClock : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint Infinite = 0xFFFFFFFF;

    private readonly Dispatcher _dispatcher;
    private readonly Action _tick;
    private readonly Action _uncappedTickAction;
    private bool _running;
    private bool _vsync = true;
    private bool _vsyncHooked;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private CancellationTokenSource? _uncappedCts;
    private Thread? _uncappedThread;
    private int _uncappedTickQueued;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle hTimer, ref long lpDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

    public FrameClock(Dispatcher dispatcher, Action tick)
    {
        _dispatcher = dispatcher;
        _tick = tick;
        _uncappedTickAction = OnUncappedTick;
    }

    public bool IsRunning => _running;

    /// <summary>When true, ticks are locked to the composition/vsync clock; false uses the high-resolution timer.</summary>
    public bool VSync
    {
        get => _vsync;
        set
        {
            if (_vsync == value) return;
            _vsync = value;
            if (_running)
            {
                StopDriver();
                StartDriver();
            }
        }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        StartDriver();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        StopDriver();
    }

    private void StartDriver()
    {
        if (_vsync)
        {
            _lastRenderingTime = TimeSpan.MinValue;
            _vsyncHooked = true;
            CompositionTarget.Rendering += OnVsyncRendering;
        }
        else
        {
            StartUncappedDriver();
        }
    }

    private void StopDriver()
    {
        if (_vsyncHooked)
        {
            CompositionTarget.Rendering -= OnVsyncRendering;
            _vsyncHooked = false;
        }
        StopUncappedDriver();
    }

    private void OnVsyncRendering(object? sender, EventArgs e)
    {
        if (e is RenderingEventArgs re)
        {
            if (re.RenderingTime == _lastRenderingTime) return; // Duplicate event for the same frame.
            _lastRenderingTime = re.RenderingTime;
        }
        _tick();
    }

    private void StartUncappedDriver()
    {
        if (_uncappedCts is not null) return;
        var cts = new CancellationTokenSource();
        _uncappedCts = cts;
        Volatile.Write(ref _uncappedTickQueued, 0);
        var thread = new Thread(() => UncappedLoop(cts.Token))
        {
            IsBackground = true,
            Name = "SnappyPdf Frame Pacer",
            Priority = ThreadPriority.AboveNormal
        };
        _uncappedThread = thread;
        thread.Start();
    }

    private void StopUncappedDriver()
    {
        var cts = _uncappedCts;
        if (cts is null) return;
        _uncappedCts = null;
        _uncappedThread = null;
        try { cts.Cancel(); } catch { /* already cancelled/disposed */ }
        cts.Dispose();
    }

    private void UncappedLoop(CancellationToken token)
    {
        // A high-resolution waitable timer (Windows 10 1803+) gives ~1 ms pacing without raising
        // the global system timer resolution. Fall back to Thread.Sleep(1) if it is unavailable.
        SafeWaitHandle? timer = null;
        try
        {
            timer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (timer is not null && !timer.IsInvalid)
            {
                long dueTime = -10000; // 1 ms relative
                if (!SetWaitableTimer(timer, ref dueTime, 1, IntPtr.Zero, IntPtr.Zero, false))
                {
                    timer.Dispose();
                    timer = null;
                }
            }
            else
            {
                timer?.Dispose();
                timer = null;
            }
        }
        catch
        {
            timer = null;
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                if (timer is not null) WaitForSingleObject(timer, Infinite);
                else Thread.Sleep(1);
                if (token.IsCancellationRequested) break;

                // Coalesce: if the UI thread has not yet processed the previous tick, skip this
                // one instead of building a backlog of dispatcher operations.
                if (Interlocked.Exchange(ref _uncappedTickQueued, 1) == 0)
                {
                    _dispatcher.BeginInvoke(DispatcherPriority.Render, _uncappedTickAction);
                }
            }
        }
        catch
        {
            // Dispatcher or application shutting down.
        }
        finally
        {
            timer?.Dispose();
        }
    }

    private void OnUncappedTick()
    {
        Volatile.Write(ref _uncappedTickQueued, 0);
        if (!_running || _vsync) return;
        _tick();
    }

    public void Dispose() => Stop();
}
