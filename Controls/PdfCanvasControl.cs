using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnappyPdfViewer.Models;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// High-performance virtualized PDF viewport.
/// Renders only visible pages directly inside OnRender() with a single visual node,
/// avoiding WPF ItemsControl/browser DOM bloat on multi-hundred-page PDFs.
/// Features frame-rate-independent glide scrolling (velocity + exponential friction),
/// cursor-anchored instant zooming, debounced crisp re-rendering, and middle-mouse or
/// Space grab panning with touch-style flick inertia.
/// </summary>
public sealed class PdfCanvasControl : FrameworkElement
{
    private const double VerticalPadding = 20.0;
    private const double HorizontalPadding = 24.0;
    private const double MinZoom = 0.25;
    private const double MaxZoom = 5.0;
    private const double StopEpsilonPx = 0.15;    // Snap & sleep below this residual distance
    private const double StopVelocityPx = 4.0;    // Snap & sleep below this residual speed (px/s)

    private ReaderSettings _readerSettings = new();
    private double _pageGap = 16.0;
    private bool _isAutoScrolling;
    private bool _twoPageMode;

    private static readonly Brush CanvasBgBrush = CreateFrozenBrush(Color.FromRgb(38, 40, 44));
    private static readonly Brush ShadowBrush = CreateFrozenBrush(Color.FromArgb(95, 0, 0, 0));
    private static readonly Brush LightPaperBrush = CreateFrozenBrush(Colors.White);
    private static readonly Brush DarkPaperBrush = CreateFrozenBrush(Color.FromRgb(30, 31, 34));
    private static readonly Pen PageBorderPen = CreateFrozenPen(Color.FromRgb(56, 60, 68), 1.0);
    private static readonly Brush SelectionBrush = CreateFrozenBrush(Color.FromArgb(95, 110, 158, 224));
    private static readonly Brush SearchHighlightBrush = CreateFrozenBrush(Color.FromArgb(105, 255, 190, 40));
    private static readonly Brush LinkHoverBrush = CreateFrozenBrush(Color.FromArgb(58, 76, 145, 226));
    private static readonly Pen LinkHoverPen = CreateFrozenPen(Color.FromArgb(170, 76, 145, 226), 1.0);
    private static readonly Brush VideoBadgeBrush = CreateFrozenBrush(Color.FromArgb(210, 24, 27, 32));
    private static readonly Brush VideoBadgeHoverBrush = CreateFrozenBrush(Color.FromRgb(154, 180, 214));
    private static readonly Brush VideoBadgeIconBrush = CreateFrozenBrush(Color.FromRgb(232, 234, 238));
    private static readonly Brush VideoBadgeHoverIconBrush = CreateFrozenBrush(Color.FromRgb(24, 27, 32));
    private static readonly Pen VideoBadgeRingPen = CreateFrozenPen(Color.FromArgb(120, 255, 255, 255), 1.2);
    private static readonly Pen VideoHoverBorderPen = CreateFrozenPen(Color.FromArgb(230, 154, 180, 214), 1.6);
    private static readonly Brush VideoHoverTintBrush = CreateFrozenBrush(Color.FromArgb(22, 154, 180, 214));
    private static readonly Brush VideoChipBrush = CreateFrozenBrush(Color.FromArgb(232, 21, 23, 27));
    private Pen? _activePageOutlinePen = CreateFrozenPen(Color.FromArgb(140, 79, 140, 255), 1.5);
    private bool _smoothScrolling = true;
    private bool _showPageShadow = true;
    private bool _showActiveOutline = true;
    private double _activeOutlineOpacity = 0.55;

    private PdfDocumentEngine? _engine;
    private PageCacheService? _cache;

    // Layout table computed in O(N) once per zoom/rotation change.
    private double[] _pageTops = Array.Empty<double>();
    private double[] _pageHeights = Array.Empty<double>();
    private double[] _pageWidths = Array.Empty<double>();
    private double _totalContentHeight;
    private double _maxContentWidth;

    private double _zoom = 1.0;
    private int _rotationDegrees;
    private bool _invertColors;
    private DarkFilterSettings _darkFilter = DarkFilterSettings.PresetCharcoal();
    private SoftPaperSettings _softPaper = new();
    private int _softPaperSignature;
    private const int FocusDitherSize = 16;
    private static readonly byte[] FocusBayer16 = BuildBayer16();
    private Brush? _focusOverlayBrush;
    private double _focusOverlayAmount = -1.0;
    private double _focusOverlayDpi;
    private double _focusOverlayViewHeight;
    private int _focusOverlayPixelHeight;
    private double _scrollX;
    private double _scrollY;
    private double _targetScrollX;
    private double _targetScrollY;
    private double _velocityX;
    private double _velocityY;
    private bool _isAnimatingScroll;
    private long _lastFrameTicks;
    private int _scrollDirection = 1;
    private int _currentPageIndex;

    // Render instrumentation for the optional performance overlay.
    private double _lastRenderMs;
    private double _averageRenderMs;
    private long _renderCount;
    private int _lastRenderedPages;

    // Grab-panning state (middle mouse or Space + left mouse). Dragging follows the pointer
    // 1:1 and releasing with speed glides on like touch scrolling.
    private bool _isPanning;
    private MouseButton _panButton;
    private bool _spaceHeld;
    private Point _lastPanPoint;
    private long _lastPanTicks;
    private Vector _panVelocity;
    private bool _isFlinging;
    private const double PanFlingMinSpeedPxPerSec = 60.0;
    private const double PanFlingMaxSpeedPxPerSec = 6000.0;
    private const double PanFlingMaxReleaseDelayMs = 140.0;
    private const double PanFlingFrictionPerSec = 2.6;
    private const double PanFlingStopSpeedPxPerSec = 18.0;

    // PDF text selection state (character indices within a single page).
    private bool _isSelectingText;
    private bool _selectionDragged;
    private int _selPage = -1;
    private int _selAnchor = -1;
    private int _selActive = -1;
    private SearchHit? _searchHighlight;
    private IReadOnlyList<Rect> _searchHighlightRects = Array.Empty<Rect>();
    private Point _selDownPoint;
    private readonly record struct TextLine(int FirstIndex, int LastIndex, Rect Bounds);
    private InternalPageLink? _hoveredInternalLink;
    private int _hoveredLinkPage = -1;
    private readonly Dictionary<int, List<EmbeddedVideoAnnotation>> _embeddedVideosByPage = new();
    private EmbeddedVideoAnnotation? _hoveredEmbeddedVideo;
    private int _hoveredVideoPage = -1;
    private Point _lastMousePosition;
    private bool _mouseInside;

    // Cached dark-filter signature and render scaling mode (Linear while in motion avoids
    // expensive high-quality resampling of multi-megapixel page bitmaps every frame).
    private int _filterSignature;
    private BitmapScalingMode _scalingMode = BitmapScalingMode.HighQuality;

    // Async page metadata loading so UI-thread hit-testing / highlighting never blocks on the
    // PDFium render lock held by the background rasterizer.
    private int _documentVersion;
    private readonly Dictionary<int, List<Action<IReadOnlyList<PageChar>>>> _charLoadCallbacks = new();
    private readonly HashSet<int> _linkLoadPending = new();
    private readonly ConcurrentQueue<PageCacheKey> _renderedKeys = new();
    private int _invalidateQueued;

    // Animation clock driver. VSync on = tick on CompositionTarget.Rendering (one update per
    // composition frame). VSync off = tick on a 1 ms high-resolution waitable timer, decoupled
    // from the vsync'd rendering event so WPF can redraw as fast as it is able to.
    private bool _vsyncEnabled = true;
    private FrameClock? _frameClock;

    // Recent canvas paint intervals (from OnRender timestamps) used by the performance overlay
    // when VSync is off, where the vsync-quantized composition clock under-reports paint rate.
    private const int PaintSampleCapacity = 90;
    private readonly double[] _paintSamples = new double[PaintSampleCapacity];
    private int _paintSampleIndex;
    private int _paintSampleCount;
    private long _lastPaintTicks;

    public bool HasSelection => _selPage >= 0 && _selAnchor >= 0 && _selActive >= 0 && (_selectionDragged || _selAnchor != _selActive);

    // Debounce timer so rapid zooming scales cached bitmaps instantly on GPU
    // and only triggers crisp PDFium re-rasterization once zoom settles.
    private readonly DispatcherTimer _renderDebounceTimer;

    public event Action<int>? CurrentPageChanged;
    public event Action<double>? ZoomChanged;
    public event Action<double, double, double, double>? ScrollChanged; // scrollY, maxScrollY, scrollX, maxScrollX
    public event Action? FitModeInvalidated;
    public event Action<bool>? AutoScrollChanged;
    public event Action<InternalPageLink>? InternalLinkNavigationRequested;
    public event Action<EmbeddedVideoAnnotation>? EmbeddedVideoActivated;
    public event Action<bool>? HistoryNavigationRequested; // true = back, false = forward
    public event Action<string, int>? TextSelected; // selected text, page index

    public double Zoom => _zoom;
    public int RotationDegrees => _rotationDegrees;
    public bool InvertColors => _invertColors;
    public DarkFilterSettings DarkFilter => _darkFilter;
    public SoftPaperSettings SoftPaper => _softPaper;
    public bool SoftPaperActive => _softPaper.Enabled && !_invertColors;

    /// <summary>
    /// Raised when the active reading filter (dark mode, dark filter sliders, or Soft Paper)
    /// changes, so sibling overlays can mirror the page treatment.
    /// </summary>
    public event Action? ReadingAppearanceChanged;

    /// <summary>
    /// The current focus-band overlay brush for the viewport, or null when the band is off.
    /// Shared with overlays positioned above the canvas (such as inline embedded video).
    /// </summary>
    public Brush? FocusOverlayBrush => GetFocusOverlayBrush(ActualHeight, GetDpiScale());
    public bool SmoothScrolling => _smoothScrolling;
    public bool VSyncEnabled => _vsyncEnabled;
    public bool ShowPageShadow => _showPageShadow;
    public bool ShowActiveOutline => _showActiveOutline;
    public double ActiveOutlineOpacity => _activeOutlineOpacity;
    public bool IsAutoScrolling => _isAutoScrolling;
    public ReaderSettings ReaderSettings => _readerSettings;
    public int CurrentPageIndex => _currentPageIndex;
    public void SetSearchHighlight(SearchHit? hit)
    {
        _searchHighlight = hit;
        _searchHighlightRects = Array.Empty<Rect>();
        if (hit is { CharacterStart: >= 0 } && _engine is not null && _engine.IsOpen)
        {
            if (_engine.TryGetCachedPageCharacters(hit.PageIndex, out var cachedChars))
            {
                _searchHighlightRects = BuildSearchHighlightRects(hit, cachedChars);
            }
            else
            {
                WithPageCharacters(hit.PageIndex, chars =>
                {
                    if (!ReferenceEquals(_searchHighlight, hit)) return;
                    _searchHighlightRects = BuildSearchHighlightRects(hit, chars);
                    InvalidateVisual();
                });
            }
        }
        InvalidateVisual();
    }
    public bool TwoPageMode => _twoPageMode;
    public double ScrollY => _scrollY;
    public double MaxScrollY => Math.Max(0, _totalContentHeight - ActualHeight);
    public double ScrollX => _scrollX;
    public double MaxScrollX => Math.Max(0, _maxContentWidth - ActualWidth);
    public double ScrollVelocityY => _velocityY;
    public bool IsAnimatingScroll => _isAnimatingScroll;
    public bool IsPanning => _isPanning;
    public (int First, int Last) VisiblePages => GetVisiblePageRange();
    public int RenderScaleBucket => PageCacheService.ComputeRenderScaleBucket(_zoom, GetDpiScale());
    public double LastRenderMs => _lastRenderMs;
    public double AverageRenderMs => _averageRenderMs;
    public long RenderCount => _renderCount;
    public int LastRenderedPages => _lastRenderedPages;

    public PdfCanvasControl()
    {
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = false;
        UseLayoutRounding = false;

        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

        _renderDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _renderDebounceTimer.Tick += (_, _) =>
        {
            _renderDebounceTimer.Stop();
            ScheduleVisibleRenders();
            RefreshScalingMode();
        };

        var ctx = new ContextMenu();
        var copyItem = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
        copyItem.Click += (_, _) => CopySelectionToClipboard();
        var selectAllItem = new MenuItem { Header = "Select all on page", InputGestureText = "Ctrl+A" };
        selectAllItem.Click += (_, _) => SelectAllOnCurrentPage();
        var clearItem = new MenuItem { Header = "Clear selection" };
        clearItem.Click += (_, _) => ClearSelection();
        ctx.Opened += (_, _) =>
        {
            copyItem.IsEnabled = HasSelection;
            selectAllItem.IsEnabled = _engine is not null && _engine.IsOpen;
            clearItem.IsEnabled = HasSelection;
        };
        ctx.Items.Add(copyItem);
        ctx.Items.Add(selectAllItem);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(clearItem);
        ContextMenu = ctx;
    }

    public void Attach(PdfDocumentEngine engine, PageCacheService cache)
    {
        if (_cache is not null)
        {
            _cache.PageRendered -= OnCachePageRendered;
        }

        _engine = engine;
        _cache = cache;
        _cache.PageRendered += OnCachePageRendered;
    }

    public void DocumentLoaded(int initialPage = 0, double initialZoom = 1.0, int initialRotation = 0)
    {
        _rotationDegrees = ((initialRotation % 360) + 360) % 360;
        _zoom = Math.Clamp(initialZoom, MinZoom, MaxZoom);
        _scrollX = 0;
        _scrollY = 0;
        _targetScrollX = 0;
        _targetScrollY = 0;
        _velocityX = 0;
        _velocityY = 0;
        SetAutoScroll(false);
        StopScrollAnimation();
        ClearSelection();
        _documentVersion++;
        _charLoadCallbacks.Clear();
        _linkLoadPending.Clear();
        _searchHighlight = null;
        _searchHighlightRects = Array.Empty<Rect>();
        _hoveredInternalLink = null;
        _hoveredLinkPage = -1;
        _embeddedVideosByPage.Clear();
        _hoveredEmbeddedVideo = null;
        _hoveredVideoPage = -1;
        UpdateStyleSignatures();
        _lastRenderMs = 0;
        _averageRenderMs = 0;
        _renderCount = 0;
        _lastRenderedPages = 0;

        RebuildLayout();
        ScrollToPage(initialPage, immediate: true);
        ZoomChanged?.Invoke(_zoom);
        ScheduleVisibleRenders();
        InvalidateVisual();
    }

    public void DocumentClosed()
    {
        SetAutoScroll(false);
        StopScrollAnimation();
        ClearSelection();
        _documentVersion++;
        _charLoadCallbacks.Clear();
        _linkLoadPending.Clear();
        _pageTops = Array.Empty<double>();
        _pageHeights = Array.Empty<double>();
        _pageWidths = Array.Empty<double>();
        _totalContentHeight = 0;
        _maxContentWidth = 0;
        _scrollX = 0;
        _scrollY = 0;
        _targetScrollX = 0;
        _targetScrollY = 0;
        _velocityX = 0;
        _velocityY = 0;
        _currentPageIndex = 0;
        _hoveredInternalLink = null;
        _hoveredLinkPage = -1;
        _embeddedVideosByPage.Clear();
        _hoveredEmbeddedVideo = null;
        _hoveredVideoPage = -1;
        InvalidateVisual();
        NotifyScrollChanged();
    }

    /// <summary>
    /// Publishes the embedded-video annotations found in the open document. Rectangles are
    /// normalized to top-left page coordinates and rotate with the canvas like other overlays.
    /// </summary>
    public void SetEmbeddedVideos(IReadOnlyList<EmbeddedVideoAnnotation>? videos)
    {
        _embeddedVideosByPage.Clear();
        if (videos is { Count: > 0 })
        {
            foreach (var video in videos)
            {
                if (video.NormalizedRect.Width <= 0.001 || video.NormalizedRect.Height <= 0.001) continue;
                if (!_embeddedVideosByPage.TryGetValue(video.PageIndex, out var pageVideos))
                {
                    pageVideos = new List<EmbeddedVideoAnnotation>();
                    _embeddedVideosByPage[video.PageIndex] = pageVideos;
                }
                pageVideos.Add(video);
            }
        }
        _hoveredEmbeddedVideo = null;
        _hoveredVideoPage = -1;
        InvalidateVisual();
        if (_mouseInside) UpdateHoverState(_lastMousePosition);
    }

    public void SetScrollPosition(double x, double y, bool immediate = true)
    {
        CancelFling();
        double clampedX = ClampScrollX(x);
        double clampedY = ClampScrollY(y);
        if (Math.Abs(clampedY - _scrollY) > 0.5)
        {
            _scrollDirection = clampedY >= _scrollY ? 1 : -1;
        }

        if (immediate)
        {
            StopScrollAnimation();
            _scrollX = clampedX;
            _scrollY = clampedY;
            _targetScrollX = clampedX;
            _targetScrollY = clampedY;
            _velocityX = 0;
            _velocityY = 0;
            UpdateCurrentPageFromScroll();
            ScheduleVisibleRenders();
            InvalidateVisual();
            NotifyScrollChanged();
        }
        else
        {
            _targetScrollX = clampedX;
            _targetScrollY = clampedY;
            StartScrollAnimation();
        }
    }

    /// <summary>
    /// Adds smooth gliding scroll distance onto the current target so rapid wheel ticks
    /// seamlessly accumulate into a continuous, desk-glide motion.
    /// </summary>
    public void ScrollBy(double deltaX, double deltaY, bool smooth = true)
    {
        CancelFling();
        if (!smooth || !_smoothScrolling)
        {
            SetScrollPosition(_scrollX + deltaX, _scrollY + deltaY, immediate: true);
            return;
        }

        // Accumulate onto the live target (not current position) so fast spinning never loses distance.
        double baseTargetX = _isAnimatingScroll ? _targetScrollX : _scrollX;
        double baseTargetY = _isAnimatingScroll ? _targetScrollY : _scrollY;

        // Reversing direction mid-glide: stop dead instantly instead of bleeding momentum.
        // Zero the velocity and discard the pending glide on that axis, so the new delta
        // applies from the current position and motion reverses on the very next frame.
        // Checked per axis: a horizontal reversal must not kill a vertical glide (or vice versa).
        if (_isAnimatingScroll)
        {
            if (ReversesGlide(deltaX, baseTargetX - _scrollX, _velocityX))
            {
                _velocityX = 0;
                baseTargetX = _scrollX;
            }
            if (ReversesGlide(deltaY, baseTargetY - _scrollY, _velocityY))
            {
                _velocityY = 0;
                baseTargetY = _scrollY;
            }
        }

        double nextTargetX = ClampScrollX(baseTargetX + deltaX);
        double nextTargetY = ClampScrollY(baseTargetY + deltaY);

        if (Math.Abs(deltaY) > 0.1) _scrollDirection = deltaY > 0 ? 1 : -1;

        _targetScrollX = nextTargetX;
        _targetScrollY = nextTargetY;

        StartScrollAnimation();
    }

    /// <summary>
    /// True when an incoming scroll delta opposes an in-flight glide on one axis. Pending
    /// travel (target - position) is checked alongside velocity so a reversal arriving
    /// before the first frame has built up speed still stops instantly.
    /// </summary>
    private static bool ReversesGlide(double delta, double pending, double velocity)
    {
        if (delta == 0) return false;
        double direction = delta > 0 ? 1.0 : -1.0;
        return direction * pending < -StopEpsilonPx || direction * velocity < -StopVelocityPx;
    }

    public void ScrollToPage(int pageIndex, bool immediate = false)
    {
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return;

        int clamped = Math.Clamp(pageIndex, 0, _pageTops.Length - 1);
        double targetY = Math.Max(0, _pageTops[clamped] - 12.0);
        SetScrollPosition(0, targetY, immediate);
    }

    public void NavigateToTarget(PdfNavigationTarget target, bool immediate = false)
    {
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return;
        int page = Math.Clamp(target.PageIndex, 0, _pageTops.Length - 1);
        Point point = target.NormalizedPoint is Point normalized
            ? RotateNormalizedPoint(normalized)
            : new Point(0.5, 0.0);
        double targetY = Math.Max(0, _pageTops[page] + point.Y * _pageHeights[page] - 48.0);
        SetScrollPosition(0, targetY, immediate);
    }

    public PdfNavigationTarget GetCurrentNavigationTarget()
    {
        if (_pageTops.Length == 0) return new PdfNavigationTarget(_currentPageIndex);
        int page = 0;
        for (int i = 0; i < _pageTops.Length; i++)
        {
            if (_pageTops[i] <= _scrollY) page = i;
            else break;
        }
        if (_scrollY > _pageTops[page] + _pageHeights[page] && page + 1 < _pageTops.Length)
            page++;
        double y = Math.Clamp((_scrollY + 48.0 - _pageTops[page]) / Math.Max(1, _pageHeights[page]), 0, 1);
        return new PdfNavigationTarget(page, new Point(0.5, y));
    }

    private Point RotateNormalizedPoint(Point point)
    {
        int rot = ((_rotationDegrees % 360) + 360) % 360;
        return rot switch
        {
            90 => new Point(1.0 - point.Y, point.X),
            180 => new Point(1.0 - point.X, 1.0 - point.Y),
            270 => new Point(point.Y, 1.0 - point.X),
            _ => point
        };
    }

    public void SetTwoPageMode(bool enabled)
    {
        if (_twoPageMode == enabled) return;
        int current = _currentPageIndex;
        _twoPageMode = enabled;
        RebuildLayout();
        ScrollToPage(current, immediate: true);
        ScheduleVisibleRenders();
        InvalidateVisual();
    }

    public void SetZoom(double newZoom, Point? anchorInControl = null, bool notifyFitInvalidated = false)
    {
        if (_engine is null || !_engine.IsOpen) return;

        double clamped = Math.Clamp(newZoom, MinZoom, MaxZoom);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        // Anchor zoom around mouse cursor (or viewport center) so content stays locked under the pointer.
        Point anchor = _readerSettings.AnchorZoomToCursor && anchorInControl.HasValue
            ? anchorInControl.Value
            : new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        double contentXBefore = _scrollX + anchor.X - HorizontalOffset();
        double contentYBefore = _scrollY + anchor.Y;
        double ratio = clamped / _zoom;

        // Preserve relative page position cleanly across layout rebuild.
        double docHeightBefore = Math.Max(1.0, _totalContentHeight);
        double relY = contentYBefore / docHeightBefore;

        _zoom = clamped;
        RebuildLayout();

        double contentYAfter = relY * _totalContentHeight;
        double newScrollY = ClampScrollY(contentYAfter - anchor.Y);
        double newScrollX = ClampScrollX(contentXBefore * ratio - anchor.X + HorizontalOffset());

        StopScrollAnimation();
        _scrollX = newScrollX;
        _scrollY = newScrollY;
        _targetScrollX = newScrollX;
        _targetScrollY = newScrollY;
        _velocityX = 0;
        _velocityY = 0;

        if (notifyFitInvalidated) FitModeInvalidated?.Invoke();
        ZoomChanged?.Invoke(_zoom);
        UpdateCurrentPageFromScroll();
        NotifyScrollChanged();
        InvalidateVisual();

        // Instant visual feedback now; crisp hi-res PDFium render once zooming settles.
        _renderDebounceTimer.Stop();
        _renderDebounceTimer.Start();
        RefreshScalingMode();
    }

    public void FitWidth()
    {
        if (_engine is null || !_engine.IsOpen || ActualWidth <= 40) return;

        var metric = _engine.PageMetrics[Math.Clamp(_currentPageIndex, 0, _engine.PageCount - 1)];
        bool swapped = _rotationDegrees % 180 != 0;
        double pagePtsW = swapped ? metric.HeightPoints : metric.WidthPoints;
        double baseWidthPx = pagePtsW * (96.0 / 72.0);
        double available = Math.Max(100, ActualWidth - HorizontalPadding * 2);
        SetZoom(available / baseWidthPx, anchorInControl: new Point(ActualWidth * 0.5, ActualHeight * 0.25));
    }

    public void FitPage()
    {
        if (_engine is null || !_engine.IsOpen || ActualWidth <= 40 || ActualHeight <= 40) return;

        int p = Math.Clamp(_currentPageIndex, 0, _engine.PageCount - 1);
        var metric = _engine.PageMetrics[p];
        bool swapped = _rotationDegrees % 180 != 0;
        double pagePtsW = swapped ? metric.HeightPoints : metric.WidthPoints;
        double pagePtsH = swapped ? metric.WidthPoints : metric.HeightPoints;

        double baseW = pagePtsW * (96.0 / 72.0);
        double baseH = pagePtsH * (96.0 / 72.0);

        double zoomW = Math.Max(100, ActualWidth - HorizontalPadding * 2) / baseW;
        double zoomH = Math.Max(100, ActualHeight - VerticalPadding * 2) / baseH;
        SetZoom(Math.Min(zoomW, zoomH));
        ScrollToPage(p, immediate: true);
    }

    public void SetRotation(int degrees)
    {
        int norm = ((degrees % 360) + 360) % 360;
        if (_rotationDegrees == norm) return;

        int current = _currentPageIndex;
        _rotationDegrees = norm;
        RebuildLayout();
        ScrollToPage(current, immediate: true);
        ScheduleVisibleRenders();
        InvalidateVisual();
    }

    public void RotateBy(int deltaDegrees) => SetRotation(_rotationDegrees + deltaDegrees);

    public void SetInvertColors(bool invert)
    {
        if (_invertColors == invert) return;
        _invertColors = invert;
        UpdateStyleSignatures();
        _renderDebounceTimer.Stop();
        ScheduleVisibleRenders();
        InvalidateVisual();
        ReadingAppearanceChanged?.Invoke();
    }

    /// <summary>
    /// Applies the light-mode "Soft Paper" comfort look. Page toning runs on the background
    /// cache worker against cached raw rasters (so it is part of each cached bitmap, exactly
    /// like dark mode), while the focus band is a lightweight viewport overlay drawn in
    /// OnRender. Neither depends on a compositor shader pass, so scrolling stays artifact-free.
    /// </summary>
    public void SetSoftPaper(SoftPaperSettings settings)
    {
        var normalized = settings.Clone();
        normalized.Normalize();
        _softPaper = normalized;

        int newSignature = !_invertColors && normalized.Enabled ? normalized.ComputeSignature() : 0;
        bool pagesChanged = newSignature != _softPaperSignature;
        _softPaperSignature = newSignature;
        if (pagesChanged)
        {
            _renderDebounceTimer.Stop();
            ScheduleVisibleRenders();
        }
        InvalidateVisual();
        ReadingAppearanceChanged?.Invoke();
    }

    /// <summary>
    /// Returns the cached translucent viewport overlay that dims everything outside a soft
    /// horizontal reading band centered on the middle of the viewport, or null when the focus
    /// band is off, dark mode is active, or the strength is zero.
    /// </summary>
    private Brush? GetFocusOverlayBrush(double viewHeight, double dpiScale)
    {
        double amount = !_invertColors && _softPaper.Enabled ? _softPaper.EffectiveFocus : 0.0;
        if (amount <= 0.0 || viewHeight <= 0.0)
        {
            _focusOverlayBrush = null;
            _focusOverlayAmount = -1.0;
            return null;
        }

        int pixelHeight = Math.Max(1, (int)Math.Ceiling(viewHeight * dpiScale));
        if (_focusOverlayBrush is not null
            && _focusOverlayAmount == amount
            && _focusOverlayDpi == dpiScale
            && _focusOverlayViewHeight == viewHeight
            && _focusOverlayPixelHeight == pixelHeight)
        {
            return _focusOverlayBrush;
        }

        _focusOverlayBrush = BuildFocusOverlayBrush(amount, pixelHeight, viewHeight, dpiScale);
        _focusOverlayAmount = amount;
        _focusOverlayDpi = dpiScale;
        _focusOverlayViewHeight = viewHeight;
        _focusOverlayPixelHeight = pixelHeight;
        return _focusOverlayBrush;
    }

    /// <summary>
    /// Builds a 16-pixel-wide, device-resolution vertical overlay texture whose alpha ramp is
    /// ordered-dithered. WPF's normal <see cref="LinearGradientBrush"/> quantizes a low-alpha
    /// gradient to 8-bit steps, producing visible horizontal banding over light paper; the
    /// dithered texture breaks those steps into sub-1-level noise that composites smoothly.
    /// Horizontal tiling keeps the texture tiny while matching physical pixels 1:1.
    /// </summary>
    private static Brush? BuildFocusOverlayBrush(double amount, int pixelHeight, double viewHeight, double dpiScale)
    {
        // Up to 52% dimming at the top/bottom edges; fades to clear across the middle 20% band.
        double maxAlpha = amount * 0.52;
        if (maxAlpha * 255.0 < 0.5) return null;

        const int width = FocusDitherSize;
        var pixels = new byte[width * pixelHeight * 4];

        for (int y = 0; y < pixelHeight; y++)
        {
            double ny = (y + 0.5) / pixelHeight;
            double factor;
            if (ny < 0.08) factor = 1.0;
            else if (ny < 0.40) factor = 1.0 - (ny - 0.08) / 0.32;
            else if (ny < 0.60) factor = 0.0;
            else if (ny < 0.92) factor = (ny - 0.60) / 0.32;
            else factor = 1.0;

            double alphaF = maxAlpha * factor * 255.0;
            int alpha = (int)(alphaF + 0.5);
            if (alpha > 255) alpha = 255;

            // Composite the continuous overlay over pure white to get the ideal output level
            // for each channel. Ordered dithering then picks floor/ceil of that output level,
            // and the premultiplied source bytes are solved back from the quantized target.
            // Dithering alpha alone cannot fix banding because the final 8-bit blend rounds
            // adjacent alpha values to the same displayed pixel value.
            double targetB = 255.0 - alphaF * (255.0 - 10.0) / 255.0;
            double targetG = 255.0 - alphaF * (255.0 - 11.0) / 255.0;
            double targetR = 255.0 - alphaF * (255.0 - 12.0) / 255.0;
            int minSrc = alpha - 255;

            int rowOffset = y * width * 4;
            int bayerRow = (y & 15) * 16;
            for (int x = 0; x < width; x++)
            {
                double threshold = (FocusBayer16[bayerRow + x] + 0.5) / 256.0;
                int qB = (int)Math.Floor(targetB + threshold);
                int qG = (int)Math.Floor(targetG + threshold);
                int qR = (int)Math.Floor(targetR + threshold);

                int srcB = Math.Clamp(qB + minSrc, 0, alpha);
                int srcG = Math.Clamp(qG + minSrc, 0, alpha);
                int srcR = Math.Clamp(qR + minSrc, 0, alpha);

                int i = rowOffset + x * 4;
                pixels[i] = (byte)srcB;
                pixels[i + 1] = (byte)srcG;
                pixels[i + 2] = (byte)srcR;
                pixels[i + 3] = (byte)alpha;
            }
        }

        var bitmap = BitmapSource.Create(
            width,
            pixelHeight,
            96,
            96,
            PixelFormats.Pbgra32,
            palette: null,
            pixels,
            width * 4);
        bitmap.Freeze();

        var brush = new ImageBrush(bitmap)
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, width / dpiScale, viewHeight),
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        return brush;
    }

    private static byte[] BuildBayer16()
    {
        var matrix = new int[1, 1];
        int size = 1;
        while (size < 16)
        {
            var next = new int[size * 2, size * 2];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int v = matrix[x, y] * 4;
                    next[x, y] = v;
                    next[x + size, y] = v + 2;
                    next[x, y + size] = v + 3;
                    next[x + size, y + size] = v + 1;
                }
            }
            matrix = next;
            size *= 2;
        }

        var flat = new byte[16 * 16];
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                flat[y * 16 + x] = (byte)matrix[x, y];
        return flat;
    }

    public void SetDarkFilter(DarkFilterSettings settings, bool immediate = false)
    {
        int previousSignature = _darkFilter.ComputeSignature();
        _darkFilter = settings.Clone();
        int newSignature = _darkFilter.ComputeSignature();
        if (newSignature == previousSignature) return;

        UpdateStyleSignatures();
        ReadingAppearanceChanged?.Invoke();
        if (!_invertColors) return;

        // Dark-filter changes do not need the zoom raster debounce: the raw page rasters are
        // already cached, so the worker only re-tones pixels and live slider drags update
        // continuously instead of waiting for the drag to pause.
        _renderDebounceTimer.Stop();
        ScheduleVisibleRenders();
        if (immediate) InvalidateVisual();
    }

    public void SetSmoothScrolling(bool enabled) => _smoothScrolling = enabled;

    public void SetShowPageShadow(bool show)
    {
        if (_showPageShadow == show) return;
        _showPageShadow = show;
        InvalidateVisual();
    }

    public void SetShowActiveOutline(bool show)
    {
        if (_showActiveOutline == show) return;
        _showActiveOutline = show;
        InvalidateVisual();
    }

    public void SetActiveOutlineOpacity(double opacity)
    {
        double clamped = Math.Clamp(opacity, 0.0, 1.0);
        if (Math.Abs(_activeOutlineOpacity - clamped) < 0.005) return;
        _activeOutlineOpacity = clamped;
        byte alpha = (byte)Math.Round(clamped * 255.0);
        _activePageOutlinePen = alpha == 0
            ? null
            : CreateFrozenPen(Color.FromArgb(alpha, 154, 180, 214), 1.5);
        InvalidateVisual();
    }

    public void ApplyReaderSettings(ReaderSettings settings)
    {
        bool gapChanged = Math.Abs(settings.PageGapPx - _pageGap) > 0.25;
        bool vsyncChanged = _vsyncEnabled != settings.VSyncEnabled;
        _readerSettings = settings.Clone();
        _vsyncEnabled = settings.VSyncEnabled;
        _pageGap = Math.Clamp(settings.PageGapPx, 4.0, 48.0);
        _renderDebounceTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(settings.RenderDebounceMs, 40, 300));

        if (gapChanged && _engine is not null && _engine.IsOpen)
        {
            double relPageY = _pageTops.Length > 0 ? _scrollY / Math.Max(1.0, _totalContentHeight) : 0;
            RebuildLayout();
            SetScrollPosition(_scrollX, relPageY * _totalContentHeight, immediate: true);
        }

        if (!_readerSettings.AutoScrollEnabled)
        {
            if (_isAutoScrolling) SetAutoScroll(false);
        }

        // Swap the animation clock immediately if the user toggles VSync mid-glide.
        if (vsyncChanged && _isAnimatingScroll && _frameClock is not null)
        {
            _lastFrameTicks = Stopwatch.GetTimestamp();
            _frameClock.VSync = _vsyncEnabled;
        }
    }

    private void CancelFling()
    {
        if (!_isFlinging) return;
        _isFlinging = false;
        _velocityX = 0;
        _velocityY = 0;
    }

    public void SetAutoScroll(bool enabled)
    {
        if (enabled && !_readerSettings.AutoScrollEnabled) enabled = false;
        if (_isAutoScrolling == enabled) return;
        if (enabled && (_engine is null || !_engine.IsOpen)) return;
        if (enabled && _isPanning) EndPan(allowFling: false);

        _isAutoScrolling = enabled;
        AutoScrollChanged?.Invoke(_isAutoScrolling);
        if (_isAutoScrolling)
        {
            CancelFling();
            _scrollDirection = 1;
            _targetScrollX = _scrollX;
            _targetScrollY = _scrollY;
            _velocityX = 0;
            _velocityY = 0;
            StartScrollAnimation();
        }
        else
        {
            StopScrollAnimation();
            InvalidateVisual(); // Snap to crisp pixel grid on pause.
        }
    }

    public void ToggleAutoScroll() => SetAutoScroll(!_isAutoScrolling);

    private void BeginPan(Point point, MouseButton button)
    {
        if (_engine is null || !_engine.IsOpen) return;
        if (_isAutoScrolling) SetAutoScroll(false);
        _isPanning = true;
        _panButton = button;
        StopScrollAnimation();

        _lastPanPoint = point;
        _lastPanTicks = Stopwatch.GetTimestamp();
        _panVelocity = default;
        _velocityX = 0;
        _velocityY = 0;

        _hoveredInternalLink = null;
        _hoveredLinkPage = -1;
        Cursor = Cursors.ScrollAll;
        SetScalingMode(BitmapScalingMode.Linear);
        CaptureMouse();
        InvalidateVisual();
    }

    private void UpdatePan(Point current)
    {
        Vector delta = current - _lastPanPoint;
        _lastPanPoint = current;

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Max(0.001, (now - _lastPanTicks) / (double)Stopwatch.Frequency);
        _lastPanTicks = now;

        // Content moves with the pointer; smoothed pointer velocity becomes the scroll
        // velocity used for a touch-style flick when the button is released.
        var instant = new Vector(-delta.X / dt, -delta.Y / dt);
        double alpha = 1.0 - Math.Exp(-dt / 0.045);
        _panVelocity = _panVelocity * (1.0 - alpha) + instant * alpha;

        SetScrollPosition(_scrollX - delta.X, _scrollY - delta.Y, immediate: true);
    }

    private void EndPan(bool allowFling)
    {
        if (!_isPanning) return;
        _isPanning = false;
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (_spaceHeld) Cursor = Cursors.Hand;
        else if (_mouseInside) UpdateHoverState(_lastMousePosition);
        else Cursor = Cursors.Arrow;

        Vector velocity = _panVelocity;
        _panVelocity = default;

        if (allowFling
            && _smoothScrolling
            && Stopwatch.GetElapsedTime(_lastPanTicks).TotalMilliseconds <= PanFlingMaxReleaseDelayMs)
        {
            double speed = velocity.Length;
            if (speed >= PanFlingMinSpeedPxPerSec)
            {
                if (speed > PanFlingMaxSpeedPxPerSec)
                    velocity *= PanFlingMaxSpeedPxPerSec / speed;

                // Dedicated touch-style coasting: exponential friction keeps the page moving
                // with decaying velocity until it naturally slows to a stop (or hits an edge).
                _velocityX = velocity.X;
                _velocityY = velocity.Y;
                _targetScrollX = _scrollX;
                _targetScrollY = _scrollY;
                _isFlinging = true;
                StartScrollAnimation();
                ScheduleVisibleRenders();
                return;
            }
        }

        RefreshScalingMode();
        ScheduleVisibleRenders();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_isPanning) EndPan(allowFling: false);
    }

    public void SetSpacePanActive(bool active)
    {
        _spaceHeld = active;
        if (!_isPanning)
        {
            Cursor = active ? Cursors.Hand : Cursors.Arrow;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _scrollX = ClampScrollX(_scrollX);
        _scrollY = ClampScrollY(_scrollY);
        _targetScrollX = ClampScrollX(_targetScrollX);
        _targetScrollY = ClampScrollY(_targetScrollY);
        NotifyScrollChanged();
        ScheduleVisibleRenders();
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _focusOverlayBrush = null;
        _focusOverlayAmount = -1.0;
        ReadingAppearanceChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_engine is null || !_engine.IsOpen) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            double step = Math.Clamp(_readerSettings.WheelZoomFactor, 1.05, 1.40);
            double factor = e.Delta > 0 ? step : (1.0 / step);
            SetZoom(_zoom * factor, e.GetPosition(this), notifyFitInvalidated: true);
            e.Handled = true;
            return;
        }

        if (_isAutoScrolling && _readerSettings.PauseAutoScrollOnWheel)
        {
            SetAutoScroll(false);
        }

        // Convert wheel delta into smooth gliding distance.
        bool isPrecisionTouchpad = Math.Abs(e.Delta) < 120;
        double sign = _readerSettings.InvertScrollDirection ? 1.0 : -1.0;
        double impulse = Math.Clamp(_readerSettings.WheelStepPx, 40.0, 240.0);
        double distance = (e.Delta / 120.0) * impulse * sign;

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            ScrollBy(distance, 0, smooth: !isPrecisionTouchpad);
            e.Handled = true;
            return;
        }

        if (isPrecisionTouchpad)
        {
            // Small smooth scroll steps on touchpads map directly for 1:1 finger tracking.
            SetScrollPosition(_scrollX, _scrollY + distance * 0.9, immediate: true);
        }
        else
        {
            ScrollBy(0, distance, smooth: true);
        }

        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            HistoryNavigationRequested?.Invoke(e.ChangedButton == MouseButton.XButton1);
            e.Handled = true;
            return;
        }

        // Middle mouse grabs the page for direct panning (like a touch surface), at any zoom.
        // Space + left mouse keeps the same grab gesture for trackpad users.
        if (e.ChangedButton == MouseButton.Middle ||
            (e.ChangedButton == MouseButton.Left && _spaceHeld))
        {
            if (_engine is not null && _engine.IsOpen)
            {
                BeginPan(e.GetPosition(this), e.ChangedButton);
                e.Handled = true;
                return;
            }
        }

        if (e.ChangedButton == MouseButton.Left && _engine is not null && _engine.IsOpen && _embeddedVideosByPage.Count > 0)
        {
            Point videoPoint = e.GetPosition(this);
            if (TryHitTestEmbeddedVideo(videoPoint, out _, out EmbeddedVideoAnnotation? video) && video is not null)
            {
                ClearSelection();
                EmbeddedVideoActivated?.Invoke(video);
                e.Handled = true;
                return;
            }
        }

        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
        {
            // Double-click toggles between Fit Width and 135% reading zoom.
            if (Math.Abs(_zoom - 1.0) > 0.15)
            {
                FitWidth();
            }
            else
            {
                SetZoom(1.35, e.GetPosition(this), notifyFitInvalidated: true);
            }
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Left && _engine is not null && _engine.IsOpen)
        {
            Point pt = e.GetPosition(this);
            if (TryHitTestInternalLink(pt, out _, out _, out InternalPageLink? link) && link is InternalPageLink targetLink)
            {
                ClearSelection();
                InternalLinkNavigationRequested?.Invoke(targetLink);
                e.Handled = true;
                return;
            }
            if (TryHitTestChar(pt, out int hitPage, out int hitChar))
            {
                _isSelectingText = true;
                _selectionDragged = false;
                _selDownPoint = pt;
                _selPage = hitPage;
                _selAnchor = hitChar;
                _selActive = hitChar;
                CaptureMouse();
                InvalidateVisual();
                e.Handled = true;
            }
            else
            {
                ClearSelection();
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point current = e.GetPosition(this);
        _lastMousePosition = current;
        _mouseInside = true;

        if (_isPanning)
        {
            UpdatePan(current);
            e.Handled = true;
            return;
        }

        if (_isSelectingText && _selPage >= 0)
        {
            if (!_selectionDragged && (current - _selDownPoint).Length > 3.0)
                _selectionDragged = true;

            int idx = FindNearestCharIndex(_selPage, current);
            if (idx >= 0 && idx != _selActive)
            {
                _selActive = idx;
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }

        if (!_spaceHeld) UpdateHoverState(current);
    }

    private void UpdateHoverState(Point current)
    {
        if (_spaceHeld || _isPanning || _engine is null || !_engine.IsOpen) return;

        bool overVideo = TryHitTestEmbeddedVideo(current, out int videoPage, out EmbeddedVideoAnnotation? video);
        if (_hoveredVideoPage != (overVideo ? videoPage : -1) || !Equals(_hoveredEmbeddedVideo, video))
        {
            _hoveredVideoPage = overVideo ? videoPage : -1;
            _hoveredEmbeddedVideo = overVideo ? video : null;
            InvalidateVisual();
        }

        bool overLink = false;
        int page = -1;
        InternalPageLink? link = null;
        if (!overVideo)
        {
            overLink = TryHitTestInternalLink(current, out _, out page, out link);
        }
        if (_hoveredLinkPage != (overLink ? page : -1) || _hoveredInternalLink != link)
        {
            _hoveredLinkPage = overLink ? page : -1;
            _hoveredInternalLink = overLink ? link : null;
            InvalidateVisual();
        }
        Cursor targetCursor = (overVideo || overLink) ? Cursors.Hand : TryHitTestChar(current, out _, out _) ? Cursors.IBeam : Cursors.Arrow;
        if (!ReferenceEquals(Cursor, targetCursor)) Cursor = targetCursor;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseInside = false;
        bool hadHover = _hoveredInternalLink is not null || _hoveredEmbeddedVideo is not null;
        _hoveredInternalLink = null;
        _hoveredLinkPage = -1;
        _hoveredEmbeddedVideo = null;
        _hoveredVideoPage = -1;
        if (!hadHover) return;
        Cursor = Cursors.Arrow;
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        if (_isPanning && e.ChangedButton == _panButton)
        {
            EndPan(allowFling: true);
            e.Handled = true;
            return;
        }

        if (_isSelectingText)
        {
            _isSelectingText = false;
            ReleaseMouseCapture();
            if (!_selectionDragged)
            {
                ClearSelection();
            }
            else
            {
                InvalidateVisual();
                NotifyTextSelected();
            }
            e.Handled = true;
        }
    }

    public void ClearSelection()
    {
        if (_selPage < 0 && _selAnchor < 0 && _selActive < 0) return;
        _selPage = -1;
        _selAnchor = -1;
        _selActive = -1;
        _selectionDragged = false;
        InvalidateVisual();
    }

    public void SelectAllOnCurrentPage()
    {
        if (_engine is null || !_engine.IsOpen) return;
        int page = _currentPageIndex;
        WithPageCharacters(page, chars =>
        {
            if (chars.Count == 0 || page != _currentPageIndex) return;
            _selPage = page;
            _selAnchor = 0;
            _selActive = chars.Count - 1;
            _selectionDragged = true;
            InvalidateVisual();
            NotifyTextSelected();
        });
    }

    public bool TryGetSelectedText(out string text, out int pageIndex)
    {
        text = string.Empty;
        pageIndex = _selPage;
        if (!HasSelection || _engine is null || !_engine.IsOpen || _selPage < 0) return false;
        if (!_engine.TryGetCachedPageCharacters(_selPage, out var chars) || chars.Count == 0) return false;

        int start = Math.Clamp(Math.Min(_selAnchor, _selActive), 0, chars.Count - 1);
        int end = Math.Clamp(Math.Max(_selAnchor, _selActive), 0, chars.Count - 1);

        text = SelectedTextFormatter.Format(chars, start, end);
        return text.Length > 0;
    }

    private void NotifyTextSelected()
    {
        if (!TryGetSelectedText(out string text, out int pageIndex)) return;
        TextSelected?.Invoke(text, pageIndex);
    }

    public bool CopySelectionToClipboard()
    {
        if (!TryGetSelectedText(out string text, out _)) return false;
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private Rect GetPageScreenRect(int pageIndex)
    {
        double pw = _pageWidths[pageIndex];
        double ph = _pageHeights[pageIndex];
        double rawX = GetPageX(pageIndex) + HorizontalOffset() - _scrollX;
        double rawY = _pageTops[pageIndex] - _scrollY;
        return new Rect(rawX, rawY, pw, ph);
    }

    private Rect RotateNormalizedRect(Rect n)
    {
        int rot = ((_rotationDegrees % 360) + 360) % 360;
        return rot switch
        {
            90 => new Rect(1.0 - n.Bottom, n.Left, n.Height, n.Width),
            180 => new Rect(1.0 - n.Right, 1.0 - n.Bottom, n.Width, n.Height),
            270 => new Rect(n.Top, 1.0 - n.Right, n.Height, n.Width),
            _ => n
        };
    }

    private Rect ToScreenRect(Rect pageScreenRect, Rect normalizedRect)
    {
        var r = RotateNormalizedRect(normalizedRect);
        return new Rect(
            pageScreenRect.X + r.X * pageScreenRect.Width,
            pageScreenRect.Y + r.Y * pageScreenRect.Height,
            Math.Max(1.0, r.Width * pageScreenRect.Width),
            Math.Max(1.0, r.Height * pageScreenRect.Height));
    }

    private bool TryHitTestChar(Point pt, out int pageIndex, out int charIndex)
    {
        pageIndex = -1;
        charIndex = -1;
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return false;

        var (first, last) = GetVisiblePageRange();
        for (int p = first; p <= last; p++)
        {
            var pageRect = GetPageScreenRect(p);
            if (!pageRect.Contains(pt)) continue;

            if (!_engine.TryGetCachedPageCharacters(p, out var chars))
            {
                RequestPageCharacters(p);
                return false;
            }
            for (int i = 0; i < chars.Count; i++)
            {
                Rect normalized = chars[i].NormalizedRect;
                if (normalized.IsEmpty || normalized.Width <= 0 || normalized.Height <= 0) continue;
                var r = ToScreenRect(pageRect, normalized);
                r.Inflate(2.0, 2.0);
                if (r.Contains(pt))
                {
                    pageIndex = p;
                    charIndex = i;
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    /// <summary>
    /// Returns the current viewport-space rectangle of an embedded video annotation so an
    /// inline player can be positioned directly over the page region.
    /// </summary>
    public bool TryGetEmbeddedVideoScreenRect(EmbeddedVideoAnnotation video, out Rect rect)
    {
        rect = Rect.Empty;
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return false;
        if (video.PageIndex < 0 || video.PageIndex >= _pageTops.Length) return false;
        var pageRect = GetPageScreenRect(video.PageIndex);
        rect = ToScreenRect(pageRect, video.NormalizedRect);
        return true;
    }

    private bool TryHitTestEmbeddedVideo(Point pt, out int pageIndex, out EmbeddedVideoAnnotation? video)
    {
        pageIndex = -1;
        video = null;
        if (_engine is null || !_engine.IsOpen || _embeddedVideosByPage.Count == 0 || _pageTops.Length == 0)
            return false;

        var (first, last) = GetVisiblePageRange();
        for (int p = first; p <= last; p++)
        {
            if (!_embeddedVideosByPage.TryGetValue(p, out var pageVideos)) continue;
            var pageRect = GetPageScreenRect(p);
            if (!pageRect.Contains(pt)) continue;

            foreach (var candidate in pageVideos)
            {
                if (ToScreenRect(pageRect, candidate.NormalizedRect).Contains(pt))
                {
                    pageIndex = p;
                    video = candidate;
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    private bool TryHitTestInternalLink(Point pt, out int destinationPage, out int pageIndex, out InternalPageLink? hitLink)
    {
        destinationPage = -1;
        pageIndex = -1;
        hitLink = null;
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return false;
        var (first, last) = GetVisiblePageRange();
        for (int p = first; p <= last; p++)
        {
            var pageRect = GetPageScreenRect(p);
            if (!pageRect.Contains(pt)) continue;
            if (!_engine.TryGetCachedInternalPageLinks(p, out var links))
            {
                RequestPageLinks(p);
                return false;
            }
            foreach (var link in links)
            {
                if (ToScreenRect(pageRect, link.NormalizedRect).Contains(pt))
                {
                    destinationPage = link.DestinationPageIndex;
                    pageIndex = p;
                    hitLink = link;
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    private int FindNearestCharIndex(int pageIndex, Point pt)
    {
        if (_engine is null || !_engine.IsOpen || pageIndex < 0 || pageIndex >= _pageTops.Length)
            return -1;

        if (!_engine.TryGetCachedPageCharacters(pageIndex, out var chars)) return -1;
        if (chars.Count == 0) return -1;

        var pageRect = GetPageScreenRect(pageIndex);
        int bestIdx = -1;
        double bestDist = double.MaxValue;

        for (int i = 0; i < chars.Count; i++)
        {
            Rect normalized = chars[i].NormalizedRect;
            if (normalized.IsEmpty || normalized.Width <= 0 || normalized.Height <= 0) continue;
            var r = ToScreenRect(pageRect, normalized);
            double cx = r.Left + r.Width * 0.5;
            double cy = r.Top + r.Height * 0.5;
            double dx = pt.X - cx;
            double dy = pt.Y - cy;
            // Weight vertical distance slightly higher so dragging along a line stays locked to that line.
            double dist = dx * dx + (dy * dy * 4.0);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static bool IsSameTextLine(Rect lineBounds, Rect charBounds)
    {
        double minHeight = Math.Min(lineBounds.Height, charBounds.Height);
        double overlap = Math.Min(lineBounds.Bottom, charBounds.Bottom) -
                         Math.Max(lineBounds.Top, charBounds.Top);
        if (overlap > 0 && (minHeight <= 0 || overlap >= minHeight * 0.25))
            return true;

        // Size/style changes within a line (inline code, superscripts, drop caps)
        // can shift a glyph box outside the current band without starting a new line.
        double maxHeight = Math.Max(lineBounds.Height, charBounds.Height);
        double centerY = charBounds.Top + charBounds.Height * 0.5;
        return centerY >= lineBounds.Top - maxHeight * 0.25 &&
               centerY <= lineBounds.Bottom + maxHeight * 0.25;
    }

    private static List<TextLine> BuildTextLines(IReadOnlyList<PageChar> chars, int start, int end)
    {
        var lines = new List<TextLine>();
        int lineStart = -1;
        int lineEnd = -1;
        Rect bounds = Rect.Empty;

        void FlushLine()
        {
            if (lineStart >= 0) lines.Add(new TextLine(lineStart, lineEnd, bounds));
            lineStart = -1;
            lineEnd = -1;
            bounds = Rect.Empty;
        }

        for (int i = start; i <= end; i++)
        {
            var c = chars[i];
            if (c.Char == '\r' || c.Char == '\n')
            {
                FlushLine();
                continue;
            }

            Rect r = c.NormalizedRect;
            // PDFium emits generated spaces/newlines as zero-area boxes. They must not
            // split a line into per-word highlight fragments or widen its vertical band.
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;

            if (lineStart < 0)
            {
                lineStart = i;
                lineEnd = i;
                bounds = r;
            }
            else if (IsSameTextLine(bounds, r))
            {
                lineEnd = i;
                bounds = Rect.Union(bounds, r);
            }
            else
            {
                FlushLine();
                lineStart = i;
                lineEnd = i;
                bounds = r;
            }
        }

        FlushLine();
        return lines;
    }

    private void DrawSelectionForPage(DrawingContext dc, int pageIndex, Rect pageRect)
    {
        if (!HasSelection || pageIndex != _selPage || _engine is null) return;
        if (!_engine.TryGetCachedPageCharacters(pageIndex, out var chars) || chars.Count == 0) return;

        int start = Math.Clamp(Math.Min(_selAnchor, _selActive), 0, chars.Count - 1);
        int end = Math.Clamp(Math.Max(_selAnchor, _selActive), 0, chars.Count - 1);

        // One uniform, gap-free highlight band per visual line.
        foreach (var line in BuildTextLines(chars, start, end))
        {
            dc.DrawRectangle(SelectionBrush, null, ToScreenRect(pageRect, line.Bounds));
        }
    }

    private IReadOnlyList<Rect> BuildSearchHighlightRects(SearchHit hit, IReadOnlyList<PageChar> chars)
    {
        if (chars.Count == 0 || hit.CharacterStart < 0 || hit.CharacterStart >= chars.Count || hit.CharacterLength <= 0)
            return Array.Empty<Rect>();

        int start = Math.Max(0, hit.CharacterStart);
        int end = Math.Min(chars.Count - 1, start + hit.CharacterLength - 1);
        var lines = BuildTextLines(chars, start, end);
        if (lines.Count == 0) return Array.Empty<Rect>();

        var merged = new List<Rect>(lines.Count);
        foreach (var line in lines) merged.Add(line.Bounds);
        return merged;
    }

    private void WithPageCharacters(int pageIndex, Action<IReadOnlyList<PageChar>> callback)
    {
        if (_engine is null || !_engine.IsOpen || pageIndex < 0 || pageIndex >= _engine.PageCount)
        {
            callback(Array.Empty<PageChar>());
            return;
        }
        if (_engine.TryGetCachedPageCharacters(pageIndex, out var cached))
        {
            callback(cached);
            return;
        }
        if (_charLoadCallbacks.TryGetValue(pageIndex, out var pending))
        {
            pending.Add(callback);
            return;
        }
        _charLoadCallbacks[pageIndex] = new List<Action<IReadOnlyList<PageChar>>> { callback };
        int requestVersion = _documentVersion;
        var engine = _engine;
        Task.Run(() =>
        {
            IReadOnlyList<PageChar> chars;
            try { chars = engine.GetPageCharacters(pageIndex); }
            catch { chars = Array.Empty<PageChar>(); }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (requestVersion != _documentVersion) return;
                if (!_charLoadCallbacks.TryGetValue(pageIndex, out var callbacks)) return;
                _charLoadCallbacks.Remove(pageIndex);
                foreach (var cb in callbacks) cb(chars);
                if (_mouseInside) UpdateHoverState(_lastMousePosition);
            });
        });
    }

    private void RequestPageCharacters(int pageIndex)
    {
        if (_engine is null || !_engine.IsOpen || pageIndex < 0 || pageIndex >= _engine.PageCount) return;
        if (_engine.TryGetCachedPageCharacters(pageIndex, out _)) return;
        if (_charLoadCallbacks.ContainsKey(pageIndex)) return;
        WithPageCharacters(pageIndex, static _ => { });
    }

    private void RequestPageLinks(int pageIndex)
    {
        if (_engine is null || !_engine.IsOpen || pageIndex < 0 || pageIndex >= _engine.PageCount) return;
        if (!_linkLoadPending.Add(pageIndex)) return;
        int requestVersion = _documentVersion;
        var engine = _engine;
        Task.Run(() =>
        {
            try { engine.GetInternalPageLinks(pageIndex); }
            catch { /* corrupt link table is non-fatal */ }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (requestVersion != _documentVersion) return;
                _linkLoadPending.Remove(pageIndex);
                if (_mouseInside) UpdateHoverState(_lastMousePosition);
            });
        });
    }

    private void PrefetchVisiblePageMetadata()
    {
        if (_engine is null || !_engine.IsOpen || _pageTops.Length == 0) return;
        var (first, last) = GetVisiblePageRange();
        for (int p = first; p <= last; p++)
        {
            if (!_engine.TryGetCachedPageCharacters(p, out _)) RequestPageCharacters(p);
            if (!_engine.TryGetCachedInternalPageLinks(p, out _)) RequestPageLinks(p);
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        long renderStart = Stopwatch.GetTimestamp();
        RecordPaintFrame(renderStart);
        double viewW = ActualWidth;
        double viewH = ActualHeight;

        dc.DrawRectangle(CanvasBgBrush, null, new Rect(0, 0, viewW, viewH));

        if (_engine is null || !_engine.IsOpen || _cache is null || _pageTops.Length == 0)
        {
            RecordRenderSample(renderStart, 0);
            return;
        }

        var (first, last) = GetVisiblePageRange();
        double dpi = GetDpiScale();
        int targetScaleBucket = PageCacheService.ComputeRenderScaleBucket(_zoom, dpi);
        double horizOffset = HorizontalOffset();
        Brush paperBrush = _invertColors ? DarkPaperBrush : LightPaperBrush;

        // While actively gliding, allow sub-pixel positions for silky motion.
        // Once settled, snap cleanly to physical monitor pixels for razor-sharp text.
        bool snapToPixels = !_isAnimatingScroll;

        for (int p = first; p <= last; p++)
        {
            double pw = _pageWidths[p];
            double ph = _pageHeights[p];
            double rawX = GetPageX(p) + horizOffset - _scrollX;
            double rawY = _pageTops[p] - _scrollY;

            double x = snapToPixels ? Math.Round(rawX * dpi) / dpi : rawX;
            double y = snapToPixels ? Math.Round(rawY * dpi) / dpi : rawY;
            double drawW = snapToPixels ? Math.Round(pw * dpi) / dpi : pw;
            double drawH = snapToPixels ? Math.Round(ph * dpi) / dpi : ph;

            var pageRect = new Rect(x, y, drawW, drawH);

            if (_showPageShadow)
            {
                dc.DrawRectangle(ShadowBrush, null, new Rect(x + 3, y + 4, drawW, drawH));
            }

            int filterSig = _filterSignature;
            int softPaperSig = _softPaperSignature;
            var exactKey = new PageCacheKey(p, targetScaleBucket, _rotationDegrees, _invertColors, filterSig, softPaperSig, RenderTier.Page);
            BitmapSource? bmp = _cache.TryGetExact(exactKey)
                ?? _cache.TryGetBestFallback(p, _rotationDegrees, _invertColors, filterSig, softPaperSig, targetScaleBucket);

            if (bmp is not null)
            {
                dc.DrawImage(bmp, pageRect);
            }
            else
            {
                dc.DrawRectangle(paperBrush, PageBorderPen, pageRect);
            }

            if (_hoveredInternalLink is InternalPageLink hovered && p == _hoveredLinkPage)
                dc.DrawRectangle(LinkHoverBrush, LinkHoverPen, ToScreenRect(pageRect, hovered.NormalizedRect));

            DrawSelectionForPage(dc, p, pageRect);

            if (_searchHighlight is { } searchHit && searchHit.PageIndex == p && _searchHighlightRects.Count > 0)
            {
                // Plain rectangles keep the highlight on WPF's fast axis-aligned fill path;
                // rounded geometry over large page bitmaps caused periodic missed vsyncs.
                foreach (var normalizedRect in _searchHighlightRects)
                    dc.DrawRectangle(SearchHighlightBrush, null, ToScreenRect(pageRect, normalizedRect));
            }

            if (_embeddedVideosByPage.TryGetValue(p, out var pageVideos))
            {
                foreach (var video in pageVideos)
                    DrawEmbeddedVideoOverlay(dc, pageRect, p, video);
            }

            if (_showActiveOutline && _activePageOutlinePen is not null && p == _currentPageIndex && _pageTops.Length > 1)
            {
                dc.DrawRectangle(null, _activePageOutlinePen, pageRect);
            }
        }

        if (GetFocusOverlayBrush(viewH, dpi) is { } focusOverlay)
        {
            dc.DrawRectangle(focusOverlay, null, new Rect(0, 0, viewW, viewH));
        }

        RecordRenderSample(renderStart, Math.Max(0, last - first + 1));
    }

    private void DrawEmbeddedVideoOverlay(DrawingContext dc, Rect pageRect, int pageIndex, EmbeddedVideoAnnotation video)
    {
        Rect rect = ToScreenRect(pageRect, video.NormalizedRect);
        if (rect.Width < 8 || rect.Height < 8) return;

        bool hovered = pageIndex == _hoveredVideoPage && Equals(_hoveredEmbeddedVideo, video);
        double radius = Math.Min(8.0, Math.Min(rect.Width, rect.Height) * 0.08);
        if (hovered)
        {
            dc.DrawRoundedRectangle(VideoHoverTintBrush, VideoHoverBorderPen, rect, radius, radius);
        }

        double diameter = Math.Min(Math.Min(rect.Width, rect.Height) * 0.34, 68.0);
        diameter = Math.Max(30.0, diameter);
        diameter = Math.Min(diameter, Math.Max(16.0, Math.Min(rect.Width, rect.Height) - 6.0));

        double cx = rect.X + rect.Width * 0.5;
        double cy = rect.Y + rect.Height * 0.5;
        var center = new Point(cx, cy);
        dc.DrawEllipse(
            hovered ? VideoBadgeHoverBrush : VideoBadgeBrush,
            hovered ? null : VideoBadgeRingPen,
            center,
            diameter * 0.5,
            diameter * 0.5);

        double triWidth = diameter * 0.34;
        double triHeight = diameter * 0.40;
        double triLeft = cx - diameter * 0.15;
        var triangle = new StreamGeometry();
        using (var ctx = triangle.Open())
        {
            ctx.BeginFigure(new Point(triLeft, cy - triHeight * 0.5), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(triLeft + triWidth, cy), isStroked: true, isSmoothJoin: false);
            ctx.LineTo(new Point(triLeft, cy + triHeight * 0.5), isStroked: true, isSmoothJoin: false);
        }
        triangle.Freeze();
        dc.DrawGeometry(hovered ? VideoBadgeHoverIconBrush : VideoBadgeIconBrush, null, triangle);

        if (hovered && !string.IsNullOrWhiteSpace(video.DisplayName))
        {
            DrawEmbeddedVideoChip(dc, rect, video.DisplayName);
        }
    }

    private void DrawEmbeddedVideoChip(DrawingContext dc, Rect videoRect, string label)
    {
        double maxTextWidth = Math.Max(48.0, Math.Min(260.0, videoRect.Width - 28.0));
        var text = new FormattedText(
            label,
            System.Globalization.CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            11.5,
            VideoBadgeIconBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = maxTextWidth,
            MaxTextHeight = 24,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Left
        };

        const double padX = 9.0;
        const double padY = 5.0;
        double width = Math.Min(maxTextWidth, text.WidthIncludingTrailingWhitespace) + padX * 2;
        double height = text.Height + padY * 2;
        double x = videoRect.X + 10;
        double y = videoRect.Bottom - height - 10;
        if (y < videoRect.Top + 6) y = videoRect.Top + 6;
        var chip = new Rect(x, y, width, height);
        dc.DrawRoundedRectangle(VideoChipBrush, null, chip, 5, 5);
        dc.DrawText(text, new Point(chip.X + padX, chip.Y + padY - 0.5));
    }

    private void RecordRenderSample(long startTicks, int pagesDrawn)
    {
        double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        _lastRenderMs = elapsedMs;
        _averageRenderMs = _renderCount == 0 ? elapsedMs : _averageRenderMs * 0.85 + elapsedMs * 0.15;
        _renderCount++;
        _lastRenderedPages = pagesDrawn;
    }

    private void RecordPaintFrame(long nowTicks)
    {
        if (_lastPaintTicks != 0)
        {
            double ms = (nowTicks - _lastPaintTicks) * 1000.0 / Stopwatch.Frequency;
            if (ms > 500.0)
            {
                // Long pause (idle, minimized, new document): restart the sample window.
                _paintSampleIndex = 0;
                _paintSampleCount = 0;
            }
            else if (ms > 0)
            {
                _paintSamples[_paintSampleIndex] = ms;
                _paintSampleIndex = (_paintSampleIndex + 1) % PaintSampleCapacity;
                if (_paintSampleCount < PaintSampleCapacity) _paintSampleCount++;
            }
        }
        _lastPaintTicks = nowTicks;
    }

    /// <summary>Frame stats over recent canvas paint passes (OnRender timestamps).</summary>
    public FrameStats PaintFrameStats
    {
        get
        {
            int count = _paintSampleCount;
            if (count == 0) return default;
            double total = 0, max = 0;
            int start = (_paintSampleIndex - count + PaintSampleCapacity) % PaintSampleCapacity;
            for (int i = 0; i < count; i++)
            {
                double v = _paintSamples[(start + i) % PaintSampleCapacity];
                total += v;
                if (v > max) max = v;
            }
            double avg = total / count;
            return new FrameStats(avg > 0.0001 ? 1000.0 / avg : 0, avg, max, count);
        }
    }

    /// <summary>Copies recent paint intervals in milliseconds (oldest to newest); returns count written.</summary>
    public int CopyRecentPaintSamples(double[] destination)
    {
        int count = Math.Min(_paintSampleCount, destination.Length);
        int start = (_paintSampleIndex - count + PaintSampleCapacity) % PaintSampleCapacity;
        for (int i = 0; i < count; i++)
        {
            destination[i] = _paintSamples[(start + i) % PaintSampleCapacity];
        }
        return count;
    }

    private void RebuildLayout()
    {
        if (_engine is null || !_engine.IsOpen)
        {
            _pageTops = Array.Empty<double>();
            _pageHeights = Array.Empty<double>();
            _pageWidths = Array.Empty<double>();
            _totalContentHeight = 0;
            _maxContentWidth = 0;
            return;
        }

        int count = _engine.PageCount;
        _pageTops = new double[count];
        _pageHeights = new double[count];
        _pageWidths = new double[count];

        bool swapped = _rotationDegrees % 180 != 0;
        double dipPerPoint = (96.0 / 72.0) * _zoom;
        double y = VerticalPadding;
        double maxW = 0;
        double maxRowH = 0;
        double rowW = 0;
        int rowStart = 0;

        for (int i = 0; i < count; i++)
        {
            var m = _engine.PageMetrics[i];
            double w = (swapped ? m.HeightPoints : m.WidthPoints) * dipPerPoint;
            double h = (swapped ? m.WidthPoints : m.HeightPoints) * dipPerPoint;

            _pageWidths[i] = w;
            _pageHeights[i] = h;
            if (_twoPageMode)
            {
                if (i == rowStart)
                {
                    _pageTops[i] = y;
                    rowW = w;
                    maxRowH = h;
                }
                else
                {
                    _pageTops[i] = y;
                    rowW += _pageGap + w;
                    maxRowH = Math.Max(maxRowH, h);
                }

                maxW = Math.Max(maxW, rowW);
                bool rowComplete = i % 2 == 1 || i == count - 1;
                if (rowComplete)
                {
                    if (i % 2 == 1) _pageTops[i] = y + (maxRowH - h) * 0.5;
                    y += maxRowH + _pageGap;
                    rowStart = i + 1;
                }
            }
            else
            {
                _pageTops[i] = y;
                maxW = Math.Max(maxW, w);
                y += h + _pageGap;
            }
        }

        _totalContentHeight = _twoPageMode ? Math.Max(0, y - _pageGap + VerticalPadding) : y - _pageGap + VerticalPadding;
        _maxContentWidth = maxW + HorizontalPadding * 2;
        NotifyScrollChanged();
    }

    private double GetPageX(int pageIndex)
    {
        if (!_twoPageMode) return (_maxContentWidth - _pageWidths[pageIndex]) * 0.5;
        int first = pageIndex / 2 * 2;
        if (pageIndex == first) return (_maxContentWidth - RowWidth(first)) * 0.5;
        return (_maxContentWidth - RowWidth(first)) * 0.5 + _pageWidths[first] + _pageGap;
    }

    private double RowWidth(int firstPage)
    {
        if (firstPage + 1 >= _pageWidths.Length) return _pageWidths[firstPage];
        return _pageWidths[firstPage] + _pageGap + _pageWidths[firstPage + 1];
    }

    private double HorizontalOffset()
    {
        return _maxContentWidth < ActualWidth
            ? (ActualWidth - _maxContentWidth) * 0.5
            : 0;
    }

    private double ClampScrollX(double x) => Math.Clamp(x, 0, MaxScrollX);
    private double ClampScrollY(double y) => Math.Clamp(y, 0, MaxScrollY);

    private (int First, int Last) GetVisiblePageRange()
    {
        if (_pageTops.Length == 0) return (0, 0);

        if (_twoPageMode)
        {
            var pageTops = _pageTops;
            var pageHeights = _pageHeights;
            if (pageTops.Length == 0) return (0, 0);
            double top = _scrollY;
            double bottom = _scrollY + Math.Max(1, ActualHeight);
            int loTwoPage = 0, hiTwoPage = pageTops.Length - 1, lastAtOrAbove = -1;
            while (loTwoPage <= hiTwoPage)
            {
                int mid = (loTwoPage + hiTwoPage) >> 1;
                if (pageTops[mid] <= top) { lastAtOrAbove = mid; loTwoPage = mid + 1; }
                else hiTwoPage = mid - 1;
            }
            int firstRow = Math.Max(0, lastAtOrAbove / 2 * 2);
            while (firstRow > 0 && pageTops[firstRow] + Math.Max(pageHeights[firstRow], firstRow + 1 < pageHeights.Length ? pageHeights[firstRow + 1] : 0) >= top)
                firstRow -= 2;
            int visibleFirst = firstRow;
            int visibleLast = visibleFirst;
            while (visibleLast < pageTops.Length && pageTops[visibleLast] <= bottom)
                visibleLast = Math.Min(pageTops.Length - 1, visibleLast + 2);
            if (visibleLast + 1 < pageTops.Length) visibleLast++;
            return (visibleFirst, visibleLast);
        }

        double viewTop = _scrollY;
        double viewBottom = _scrollY + Math.Max(1, ActualHeight);

        // Binary search for first page whose bottom is below viewTop.
        int lo = 0, hi = _pageTops.Length - 1, first = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_pageTops[mid] + _pageHeights[mid] >= viewTop)
            {
                first = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        int last = first;
        while (last + 1 < _pageTops.Length && _pageTops[last + 1] <= viewBottom)
        {
            last++;
        }

        return (first, last);
    }

    private void UpdateCurrentPageFromScroll()
    {
        if (_pageTops.Length == 0) return;

        double midY = _scrollY + ActualHeight * 0.35;
        if (_twoPageMode)
        {
            int row = 0;
            for (int p = 2; p < _pageTops.Length; p += 2)
            {
                if (_pageTops[p] <= midY) row = p;
                else break;
            }
            int spreadStart = Math.Clamp(row, 0, _pageTops.Length - 1);
            if (spreadStart != _currentPageIndex)
            {
                _currentPageIndex = spreadStart;
                CurrentPageChanged?.Invoke(_currentPageIndex);
            }
            return;
        }
        int lo = 0, hi = _pageTops.Length - 1, candidate = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (_pageTops[mid] <= midY)
            {
                candidate = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (candidate != _currentPageIndex)
        {
            _currentPageIndex = candidate;
            CurrentPageChanged?.Invoke(_currentPageIndex);
        }
    }

    private void ScheduleVisibleRenders()
    {
        if (_engine is null || !_engine.IsOpen || _cache is null || _pageTops.Length == 0)
            return;

        var (first, last) = GetVisiblePageRange();
        _cache.UpdateViewport(
            first,
            last,
            _zoom,
            GetDpiScale(),
            _rotationDegrees,
            _invertColors,
            _darkFilter,
            _scrollDirection,
            _filterSignature,
            _softPaper,
            limitPrefetch: _isAnimatingScroll || _isPanning);
        PrefetchVisiblePageMetadata();
    }

    private void OnCachePageRendered(PageCacheKey key, BitmapSource bitmap)
    {
        if (key.Tier != RenderTier.Page) return;
        _renderedKeys.Enqueue(key);
        // Coalesce bursts of worker completions into a single UI invalidation.
        if (Interlocked.Exchange(ref _invalidateQueued, 1) != 0) return;

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            Volatile.Write(ref _invalidateQueued, 0);
            var (first, last) = GetVisiblePageRange();
            int scaleBucket = PageCacheService.ComputeRenderScaleBucket(_zoom, GetDpiScale());
            bool visibleChanged = false;
            while (_renderedKeys.TryDequeue(out var rendered))
            {
                // Offscreen prefetch completions and stale zoom/filter variants should not
                // trigger extra full-viewport repaints while the user is scrolling or zooming.
                if (rendered.PageIndex < first || rendered.PageIndex > last) continue;
                if (rendered.ScaleBucketPercent != scaleBucket ||
                    rendered.RotationDegrees != _rotationDegrees ||
                    rendered.InvertColors != _invertColors ||
                    rendered.FilterSignature != _filterSignature ||
                    rendered.SoftPaperSignature != _softPaperSignature) continue;
                visibleChanged = true;
            }
            RefreshScalingMode();
            if (visibleChanged) InvalidateVisual();
        });
    }

    private void SetScalingMode(BitmapScalingMode mode)
    {
        if (_scalingMode == mode) return;
        _scalingMode = mode;
        RenderOptions.SetBitmapScalingMode(this, mode);
    }

    private bool HasAllVisibleExactPages()
    {
        if (_engine is null || !_engine.IsOpen || _cache is null || _pageTops.Length == 0) return true;
        int scaleBucket = PageCacheService.ComputeRenderScaleBucket(_zoom, GetDpiScale());
        var (first, last) = GetVisiblePageRange();
        for (int p = first; p <= last; p++)
        {
            var key = new PageCacheKey(p, scaleBucket, _rotationDegrees, _invertColors, _filterSignature, _softPaperSignature, RenderTier.Page);
            if (!_cache.HasExact(key)) return false;
        }
        return true;
    }

    /// <summary>
    /// Uses cheap linear bitmap scaling while zooming, panning, gliding, or showing a stretched
    /// fallback bitmap; switches back to high-quality scaling only once crisp exact pages are ready.
    /// </summary>
    private void RefreshScalingMode()
    {
        bool useLinear = _isPanning
            || _isAnimatingScroll
            || _renderDebounceTimer.IsEnabled
            || !HasAllVisibleExactPages();
        SetScalingMode(useLinear ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);
    }

    private void UpdateStyleSignatures()
    {
        _filterSignature = _invertColors ? _darkFilter.ComputeSignature() : 0;
        _softPaperSignature = !_invertColors && _softPaper.Enabled ? _softPaper.ComputeSignature() : 0;
    }

    private void StartScrollAnimation()
    {
        if (_isAnimatingScroll) return;
        _isAnimatingScroll = true;
        _lastFrameTicks = Stopwatch.GetTimestamp();
        SetScalingMode(BitmapScalingMode.Linear);
        _frameClock ??= new FrameClock(Dispatcher, OnFrameClockTick);
        _frameClock.VSync = _vsyncEnabled;
        _frameClock.Start();
    }

    private void StopScrollAnimation()
    {
        _isFlinging = false;
        if (!_isAnimatingScroll) return;
        _isAnimatingScroll = false;
        _frameClock?.Stop();
        if (!_isPanning) RefreshScalingMode();
    }

    /// <summary>Stops the animation frame clock and releases its timer thread (window closing).</summary>
    public void ShutdownAnimation()
    {
        _isAnimatingScroll = false;
        _frameClock?.Dispose();
        _frameClock = null;
    }

    private void OnFrameClockTick()
    {
        if (!_isAnimatingScroll) return;
        AdvanceScrollAnimation(Stopwatch.GetTimestamp());
    }

    /// <summary>
    /// Frame-rate-independent critically damped spring integration.
    /// Produces a silky, zero-bounce glide like sliding a page across a desk on 60–240 Hz monitors.
    /// </summary>
    private void AdvanceScrollAnimation(long now)
    {
        double dt = (now - _lastFrameTicks) / (double)Stopwatch.Frequency;
        _lastFrameTicks = now;

        // Guard against frame spikes/debugger pauses so the page never teleports.
        if (dt <= 0) return;
        if (dt > 0.05) dt = 0.05;

        double maxX = MaxScrollX;
        double maxY = MaxScrollY;

        if (_isAutoScrolling)
        {
            double speed = Math.Clamp(_readerSettings.AutoScrollSpeedPxPerSec, 10.0, 240.0);
            _scrollY += speed * dt;
            _targetScrollY = _scrollY;
            _velocityY = speed;
            _scrollDirection = 1;

            if (_scrollY >= maxY)
            {
                _scrollY = maxY;
                _targetScrollY = maxY;
                _velocityY = 0;
                SetAutoScroll(false);
            }
        }
        else if (_isFlinging)
        {
            // Analytical exponential friction: v(t) = v0 * e^(-k t), so the coasting
            // distance and velocity are exact and independent of frame rate.
            double decay = Math.Exp(-PanFlingFrictionPerSec * dt);
            double travel = (1.0 - decay) / PanFlingFrictionPerSec;
            _scrollX += _velocityX * travel;
            _scrollY += _velocityY * travel;
            _velocityX *= decay;
            _velocityY *= decay;

            if (_scrollX < 0) { _scrollX = 0; _velocityX = 0; }
            else if (_scrollX > maxX) { _scrollX = maxX; _velocityX = 0; }

            if (_scrollY < 0) { _scrollY = 0; _velocityY = 0; }
            else if (_scrollY > maxY) { _scrollY = maxY; _velocityY = 0; }

            if (Math.Abs(_velocityX) < PanFlingStopSpeedPxPerSec) _velocityX = 0;
            if (Math.Abs(_velocityY) < PanFlingStopSpeedPxPerSec) _velocityY = 0;
            if (Math.Abs(_velocityY) > 0.1) _scrollDirection = _velocityY > 0 ? 1 : -1;

            _targetScrollX = _scrollX;
            _targetScrollY = _scrollY;

            if (_velocityX == 0 && _velocityY == 0)
            {
                StopScrollAnimation();
            }
        }
        else
        {
            double stiffness = Math.Clamp(_readerSettings.GlideStiffness, 4.0, 22.0);
            (_scrollX, _velocityX) = StepCriticallyDampedSpring(_scrollX, _targetScrollX, _velocityX, stiffness, dt);
            (_scrollY, _velocityY) = StepCriticallyDampedSpring(_scrollY, _targetScrollY, _velocityY, stiffness, dt);

            if (_scrollX < 0) { _scrollX = 0; _velocityX = 0; }
            else if (_scrollX > maxX) { _scrollX = maxX; _velocityX = 0; }

            if (_scrollY < 0) { _scrollY = 0; _velocityY = 0; }
            else if (_scrollY > maxY) { _scrollY = maxY; _velocityY = 0; }

            bool settledX = Math.Abs(_targetScrollX - _scrollX) < StopEpsilonPx && Math.Abs(_velocityX) < StopVelocityPx;
            bool settledY = Math.Abs(_targetScrollY - _scrollY) < StopEpsilonPx && Math.Abs(_velocityY) < StopVelocityPx;

            if (settledX && settledY)
            {
                _scrollX = _targetScrollX;
                _scrollY = _targetScrollY;
                _velocityX = 0;
                _velocityY = 0;
                StopScrollAnimation(); // Final frame snaps cleanly to physical pixels for razor-sharp text.
            }
        }

        UpdateCurrentPageFromScroll();
        ScheduleVisibleRenders();
        InvalidateVisual();
        NotifyScrollChanged();
    }

    /// <summary>
    /// Exact analytical solution for a critically damped spring (ζ = 1).
    /// Unconditionally stable for any frame rate (60/120/144/240 Hz), zero overshoot, feather-soft settle.
    /// </summary>
    private static (double Position, double Velocity) StepCriticallyDampedSpring(
        double current,
        double target,
        double velocity,
        double omega,
        double dt)
    {
        double x0 = current - target;
        double c = velocity + omega * x0;
        double exp = Math.Exp(-omega * dt);

        double newPos = target + (x0 + c * dt) * exp;
        double newVel = (velocity - c * omega * dt) * exp;
        return (newPos, newVel);
    }

    private void NotifyScrollChanged() =>
        ScrollChanged?.Invoke(_scrollY, MaxScrollY, _scrollX, MaxScrollX);

    private double GetDpiScale()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return Math.Max(1.0, Math.Max(dpi.DpiScaleX, dpi.DpiScaleY));
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var p = new Pen(CreateFrozenBrush(color), thickness);
        p.Freeze();
        return p;
    }
}
