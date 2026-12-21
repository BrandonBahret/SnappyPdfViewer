using System.Diagnostics;
using System.Windows.Media.Imaging;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

public readonly record struct PageCacheStats(
    int CachedPages,
    int CachedThumbnails,
    long UsedBytes,
    long PageBudgetBytes,
    int PendingJobs,
    int RenderingJobs);

public readonly record struct RasterStats(
    long CompletedRenders,
    double LastRenderMs,
    double AverageRenderMs);

/// <summary>
/// Memory-bounded LRU bitmap cache paired with a priority-based background render queue.
/// Prioritizes visible pages first, then velocity-biased lookahead pages in the scroll direction,
/// and drops obsolete jobs whenever the user rapidly scrolls, zooms, or tweaks dark mode filters.
/// </summary>
public sealed class PageCacheService : IDisposable
{
    private const double DipPerPdfPoint = 96.0 / 72.0; // WPF uses 96 DIPs/in; PDF uses 72 pts/in.
    private long _maxPageCacheBytes = 256L * 1024 * 1024;           // Configurable MB cap for hi-res pages
    private const long MaxThumbnailCacheBytes = 32L * 1024 * 1024;  // 32 MB cap for sidebar thumbnails
    private int _prefetchAheadCount = 4;

    private readonly PdfDocumentEngine _engine;
    private readonly object _cacheLock = new();
    private readonly object _queueLock = new();

    private readonly Dictionary<PageCacheKey, CachedPageBitmap> _pageCache = new();
    private readonly Dictionary<PageCacheKey, CachedPageBitmap> _thumbCache = new();
    private long _pageCacheBytes;
    private long _thumbCacheBytes;
    private long _accessTick;

    // Unfiltered page rasters for dark reading mode. Keeping these separate from the filtered
    // bitmap cache means a dark-filter slider tick only re-runs the cheap pixel transform;
    // PDFium rasterization happens once per page/scale/rotation instead of once per tick.
    private readonly Dictionary<RawPageKey, CachedRawPage> _rawCache = new();
    private long _rawCacheBytes;
    private long _rawCacheBudgetBytes = 128L * 1024 * 1024;

    private readonly HashSet<PageCacheKey> _inFlight = new();
    private readonly List<RenderRequest> _pendingQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    private volatile int _currentFirstVisible;
    private volatile int _currentLastVisible;
    private volatile int _currentScaleBucket = 135;
    private volatile int _currentRotation;
    private volatile bool _currentInvertColors;
    private volatile int _currentFilterSignature;
    private volatile int _currentSoftPaperSignature;
    private DarkFilterSettings _currentFilter = DarkFilterSettings.PresetCharcoal();
    private SoftPaperSettings _currentSoftPaper = new();
    private int _scrollDirection = 1; // +1 down, -1 up
    private int _generation;

    // Tracks the last viewport request so repeated animation ticks with an unchanged
    // visible range skip queue/lock churn entirely.
    private int _lastRequestedFirst = -1;
    private int _lastRequestedLast = -1;
    private int _lastRequestedStart = -1;
    private int _lastRequestedEnd = -1;
    private int _lastRequestedDir;
    private int _lastRequestedGen = -1;

    // Raster timing for the optional performance overlay (worker writes, UI thread reads).
    private double _lastRenderMs;
    private double _averageRenderMs;
    private long _completedRenders;

    public event Action<PageCacheKey, BitmapSource>? PageRendered;
    public event Action? CacheStatsChanged;

    public PageCacheService(PdfDocumentEngine engine)
    {
        _engine = engine;
        _workerTask = Task.Run(WorkerLoopAsync);
    }

    public void Configure(int cacheLimitMb, int prefetchAheadPages)
    {
        long pageBudget = Math.Clamp(cacheLimitMb, 64, 1024) * 1024L * 1024L;
        Volatile.Write(ref _maxPageCacheBytes, pageBudget);
        // Raw sources share the configured memory envelope: half the page budget, capped so
        // large cache settings do not double RAM use just for unfiltered source pixels.
        Volatile.Write(ref _rawCacheBudgetBytes, Math.Clamp(pageBudget / 2, 24L * 1024 * 1024, 128L * 1024 * 1024));
        _prefetchAheadCount = Math.Clamp(prefetchAheadPages, 1, 10);
        _lastRequestedGen = -1;
        List<byte[]>? releaseRaw;
        lock (_cacheLock)
        {
            EvictIfNeeded(RenderTier.Page);
            releaseRaw = EvictRawIfNeededLocked();
        }
        ReleaseRawBuffers(releaseRaw);
    }

    public PageCacheStats GetStats()
    {
        int pending;
        int rendering;
        lock (_queueLock)
        {
            pending = _pendingQueue.Count;
            rendering = _inFlight.Count;
        }
        lock (_cacheLock)
        {
            return new PageCacheStats(
                _pageCache.Count,
                _thumbCache.Count,
                _pageCacheBytes + _thumbCacheBytes,
                Volatile.Read(ref _maxPageCacheBytes),
                pending,
                rendering);
        }
    }

    public RasterStats GetRasterStats() => new(
        Interlocked.Read(ref _completedRenders),
        Volatile.Read(ref _lastRenderMs),
        Volatile.Read(ref _averageRenderMs));

    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        _lastRequestedGen = -1;
        lock (_queueLock)
        {
            _pendingQueue.Clear();
        }
        List<byte[]>? releaseRaw;
        lock (_cacheLock)
        {
            _pageCache.Clear();
            _thumbCache.Clear();
            _pageCacheBytes = 0;
            _thumbCacheBytes = 0;
            releaseRaw = ClearRawCacheLocked();
        }
        ReleaseRawBuffers(releaseRaw);
        Interlocked.Exchange(ref _completedRenders, 0);
        Volatile.Write(ref _lastRenderMs, 0);
        Volatile.Write(ref _averageRenderMs, 0);
        CacheStatsChanged?.Invoke();
    }

    public BitmapSource? TryGetExact(PageCacheKey key)
    {
        lock (_cacheLock)
        {
            var dict = key.Tier == RenderTier.Thumbnail ? _thumbCache : _pageCache;
            if (dict.TryGetValue(key, out var entry))
            {
                entry.LastAccessTick = ++_accessTick;
                return entry.Bitmap;
            }
            return null;
        }
    }

    public bool HasExact(PageCacheKey key)
    {
        lock (_cacheLock)
        {
            return key.Tier == RenderTier.Thumbnail
                ? _thumbCache.ContainsKey(key)
                : _pageCache.ContainsKey(key);
        }
    }

    /// <summary>
    /// Returns the best available fallback bitmap for instant display while the exact zoom
    /// or dark filter renders in the background.
    /// </summary>
    public BitmapSource? TryGetBestFallback(
        int pageIndex,
        int rotationDegrees,
        bool invertColors,
        int filterSignature,
        int softPaperSignature,
        int targetScaleBucket)
    {
        lock (_cacheLock)
        {
            CachedPageBitmap? bestSameFilter = null;
            int bestSameDiff = int.MaxValue;
            CachedPageBitmap? bestAnyFilter = null;
            int bestAnyDiff = int.MaxValue;

            foreach (var kv in _pageCache)
            {
                var k = kv.Key;
                if (k.PageIndex != pageIndex || k.RotationDegrees != rotationDegrees)
                    continue;
                if (k.InvertColors != invertColors)
                    continue;

                int diff = Math.Abs(k.ScaleBucketPercent - targetScaleBucket);
                if (k.FilterSignature == filterSignature && k.SoftPaperSignature == softPaperSignature)
                {
                    if (diff < bestSameDiff)
                    {
                        bestSameDiff = diff;
                        bestSameFilter = kv.Value;
                    }
                }
                else if (diff < bestAnyDiff)
                {
                    bestAnyDiff = diff;
                    bestAnyFilter = kv.Value;
                }
            }

            if (bestSameFilter is not null)
            {
                bestSameFilter.LastAccessTick = ++_accessTick;
                return bestSameFilter.Bitmap;
            }

            if (bestAnyFilter is not null)
            {
                bestAnyFilter.LastAccessTick = ++_accessTick;
                return bestAnyFilter.Bitmap;
            }

            var thumbKey = new PageCacheKey(pageIndex, 25, rotationDegrees, invertColors, filterSignature, 0, RenderTier.Thumbnail);
            if (_thumbCache.TryGetValue(thumbKey, out var thumb))
            {
                thumb.LastAccessTick = ++_accessTick;
                return thumb.Bitmap;
            }

            return null;
        }
    }

    public void UpdateViewport(
        int firstVisible,
        int lastVisible,
        double zoomScale,
        double dpiScale,
        int rotationDegrees,
        bool invertColors,
        DarkFilterSettings darkFilter,
        int scrollDirection,
        int filterSignature = -1,
        SoftPaperSettings? softPaper = null,
        bool limitPrefetch = false)
    {
        if (!_engine.IsOpen) return;

        int pageCount = _engine.PageCount;
        int scaleBucket = ComputeRenderScaleBucket(zoomScale, dpiScale);
        int filterSig = invertColors ? (filterSignature >= 0 ? filterSignature : darkFilter.ComputeSignature()) : 0;
        int softPaperSig = !invertColors && softPaper is { Enabled: true } ? softPaper.ComputeSignature() : 0;
        int dir = scrollDirection == 0 ? 1 : Math.Sign(scrollDirection);

        int first = Math.Clamp(firstVisible, 0, pageCount - 1);
        int last = Math.Clamp(lastVisible, first, pageCount - 1);

        bool styleChanged =
            scaleBucket != _currentScaleBucket ||
            rotationDegrees != _currentRotation ||
            invertColors != _currentInvertColors ||
            filterSig != _currentFilterSignature ||
            softPaperSig != _currentSoftPaperSignature;
        int previousFilterSig = _currentFilterSignature;
        int previousSoftPaperSig = _currentSoftPaperSignature;

        _currentFirstVisible = first;
        _currentLastVisible = last;
        _scrollDirection = dir;
        if (styleChanged)
        {
            _currentScaleBucket = scaleBucket;
            _currentRotation = rotationDegrees;
            _currentInvertColors = invertColors;
            _currentFilterSignature = filterSig;
            _currentSoftPaperSignature = softPaperSig;
            _currentFilter = darkFilter.Clone();
            _currentSoftPaper = softPaper?.Clone() ?? new SoftPaperSettings();
            Interlocked.Increment(ref _generation);
            if (invertColors && filterSig != previousFilterSig)
            {
                // Live slider drags produce a new filter signature every tick. Keep only the
                // active and immediately previous filter bitmaps so stale variants do not fill
                // the cache or make eviction scan old entries on every frame.
                PurgeObsoleteFilterEntries(filterSig, previousFilterSig);
            }
            if (!invertColors && softPaperSig != previousSoftPaperSig)
            {
                // Same bounded retention for live Soft Paper slider drags.
                PurgeObsoleteSoftPaperEntries(softPaperSig, previousSoftPaperSig);
            }
        }

        // Adapt lookahead to how many pages actually fit in the cache budget. With very tight
        // budgets (e.g. 64 MB for large image pages) prefetching many pages just evicts and
        // re-renders them, so spend the spare slots on the immediately upcoming page instead.
        long budget = Volatile.Read(ref _maxPageCacheBytes);
        long estimatedBytes = EstimatePageBytes(first, scaleBucket, rotationDegrees);
        int capacity = (int)Math.Min(int.MaxValue, Math.Max(1L, budget / Math.Max(1L, estimatedBytes)));
        int visibleCount = last - first + 1;
        int spareSlots = Math.Max(0, capacity - visibleCount);
        int aheadCount = Math.Min(_prefetchAheadCount, spareSlots);
        int behindCount = Math.Min(2, Math.Max(0, spareSlots - aheadCount));
        if (limitPrefetch)
        {
            // While the viewport is actively moving, keep background work close to the
            // visible pages so old lookahead renders cannot delay the page just scrolled into view.
            aheadCount = Math.Min(aheadCount, 1);
            behindCount = Math.Min(behindCount, 1);
        }

        int start = dir >= 0 ? first - behindCount : first - aheadCount;
        int end = dir >= 0 ? last + aheadCount : last + behindCount;
        start = Math.Clamp(start, 0, pageCount - 1);
        end = Math.Clamp(end, start, pageCount - 1);

        int gen = _generation;
        if (!styleChanged &&
            first == _lastRequestedFirst && last == _lastRequestedLast &&
            start == _lastRequestedStart && end == _lastRequestedEnd &&
            dir == _lastRequestedDir && gen == _lastRequestedGen)
        {
            return;
        }
        _lastRequestedFirst = first;
        _lastRequestedLast = last;
        _lastRequestedStart = start;
        _lastRequestedEnd = end;
        _lastRequestedDir = dir;
        _lastRequestedGen = gen;

        double center = (first + last) * 0.5;
        bool addedAny = false;
        var filterSnapshot = _currentFilter;
        var softPaperSnapshot = _currentSoftPaper;

        lock (_queueLock)
        {
            _pendingQueue.RemoveAll(r =>
                r.Generation != gen ||
                (r.Key.Tier == RenderTier.Page && (r.Key.PageIndex < start - 1 || r.Key.PageIndex > end + 1)));

            lock (_cacheLock)
            {
                for (int p = start; p <= end; p++)
                {
                    var key = new PageCacheKey(p, scaleBucket, rotationDegrees, invertColors, filterSig, softPaperSig, RenderTier.Page);
                    if (_pageCache.ContainsKey(key) || _inFlight.Contains(key)) continue;

                    bool isVisible = p >= first && p <= last;
                    double priority = isVisible
                        ? Math.Abs(p - center)
                        : 100.0 + Math.Abs(p - center) + (Math.Sign(p - center) == dir ? 0 : 25.0);

                    var existingIdx = _pendingQueue.FindIndex(r => r.Key.Equals(key));
                    if (existingIdx >= 0)
                    {
                        _pendingQueue[existingIdx] = _pendingQueue[existingIdx] with { Priority = priority, Generation = gen };
                    }
                    else
                    {
                        _pendingQueue.Add(new RenderRequest(key, scaleBucket / 100.0, priority, gen, filterSnapshot, softPaperSnapshot));
                        addedAny = true;
                    }
                }
            }
        }

        if (addedAny)
        {
            _signal.Release();
        }
    }

    private long EstimatePageBytes(int pageIndex, int scaleBucket, int rotationDegrees)
    {
        var metrics = _engine.PageMetrics;
        if (metrics.Count == 0) return 1;
        var m = metrics[Math.Clamp(pageIndex, 0, metrics.Count - 1)];
        bool swapped = ((rotationDegrees % 180) + 180) % 180 != 0;
        double baseW = swapped ? m.HeightPoints : m.WidthPoints;
        double baseH = swapped ? m.WidthPoints : m.HeightPoints;
        double scale = Math.Clamp(scaleBucket / 100.0, 0.1, 12.0);
        double maxSide = Math.Max(baseW, baseH);
        if (maxSide * scale > 8192) scale = 8192 / maxSide;
        double pixels = baseW * baseH * scale * scale;
        if (pixels > 32L * 1024 * 1024) scale *= Math.Sqrt(32L * 1024 * 1024 / pixels);
        long w = Math.Max(16, (int)Math.Ceiling(baseW * scale));
        long h = Math.Max(16, (int)Math.Ceiling(baseH * scale));
        return w * h * 4;
    }

    private void PurgeObsoleteFilterEntries(int activeSig, int previousSig)
    {
        lock (_cacheLock)
        {
            List<PageCacheKey>? pageVictims = null;
            foreach (var key in _pageCache.Keys)
            {
                if (key.InvertColors && key.FilterSignature != activeSig && key.FilterSignature != previousSig)
                    (pageVictims ??= new List<PageCacheKey>()).Add(key);
            }
            if (pageVictims is not null)
            {
                foreach (var key in pageVictims)
                {
                    if (_pageCache.Remove(key, out var entry)) _pageCacheBytes -= entry.EstimatedBytes;
                }
            }

            List<PageCacheKey>? thumbVictims = null;
            foreach (var key in _thumbCache.Keys)
            {
                if (key.InvertColors && key.FilterSignature != activeSig && key.FilterSignature != previousSig)
                    (thumbVictims ??= new List<PageCacheKey>()).Add(key);
            }
            if (thumbVictims is not null)
            {
                foreach (var key in thumbVictims)
                {
                    if (_thumbCache.Remove(key, out var entry)) _thumbCacheBytes -= entry.EstimatedBytes;
                }
            }
        }
    }

    private void PurgeObsoleteSoftPaperEntries(int activeSig, int previousSig)
    {
        lock (_cacheLock)
        {
            List<PageCacheKey>? victims = null;
            foreach (var key in _pageCache.Keys)
            {
                if (key.Tier != RenderTier.Page || key.InvertColors) continue;
                if (key.SoftPaperSignature != activeSig && key.SoftPaperSignature != previousSig)
                    (victims ??= new List<PageCacheKey>()).Add(key);
            }
            if (victims is not null)
            {
                foreach (var key in victims)
                {
                    if (_pageCache.Remove(key, out var entry)) _pageCacheBytes -= entry.EstimatedBytes;
                }
            }
        }
    }

    public void RequestThumbnail(int pageIndex, int rotationDegrees, bool invertColors, DarkFilterSettings darkFilter)
    {
        if (!_engine.IsOpen || pageIndex < 0 || pageIndex >= _engine.PageCount) return;

        int filterSig = invertColors ? darkFilter.ComputeSignature() : 0;
        var key = new PageCacheKey(pageIndex, 25, rotationDegrees, invertColors, filterSig, 0, RenderTier.Thumbnail);
        if (HasCached(key)) return;

        var filterSnapshot = darkFilter.Clone();
        lock (_queueLock)
        {
            if (_inFlight.Contains(key)) return;
            if (_pendingQueue.Any(r => r.Key.Equals(key))) return;

            double distance = Math.Abs(pageIndex - (_currentFirstVisible + _currentLastVisible) * 0.5);
            _pendingQueue.Add(new RenderRequest(key, 0.25, 1000.0 + distance, _generation, filterSnapshot, null));
        }

        _signal.Release();
    }

    /// <summary>
    /// Returns a leased raw page raster, rasterizing through PDFium only on a cache miss.
    /// Callers must pair every successful acquire with <see cref="ReleaseRawLease"/>.
    /// </summary>
    private CachedRawPage? AcquireRawPage(int pageIndex, int scaleBucket, int rotationDegrees, int generation)
    {
        var key = new RawPageKey(pageIndex, scaleBucket, rotationDegrees);
        lock (_cacheLock)
        {
            if (_rawCache.TryGetValue(key, out var hit))
            {
                hit.LastAccessTick = ++_accessTick;
                hit.RefCount++;
                return hit;
            }
        }

        var rendered = _engine.RenderRawPage(pageIndex, scaleBucket / 100.0, rotationDegrees);
        if (rendered is null) return null;
        var raster = rendered.Value;
        if (generation != Volatile.Read(ref _generation))
        {
            _engine.ReleaseRawBuffer(raster.Pixels);
            return null;
        }
        return StoreRawPage(key, raster, generation);
    }

    private CachedRawPage StoreRawPage(RawPageKey key, RawPageRaster raster, int generation)
    {
        List<byte[]>? release = null;
        CachedRawPage entry;
        lock (_cacheLock)
        {
            // A document reset while PDFium was rendering: use the raster for this request only
            // and return its buffer as soon as the worker releases the temporary lease.
            if (generation != Volatile.Read(ref _generation) || _rawCache.ContainsKey(key))
            {
                return new CachedRawPage(raster, 0);
            }

            bool active = IsActiveRawKey(key);
            long budget = Volatile.Read(ref _rawCacheBudgetBytes);
            while (_rawCacheBytes + raster.ByteLength > budget)
            {
                RawPageKey? victim = null;
                long oldestTick = long.MaxValue;
                foreach (var kv in _rawCache)
                {
                    if (IsActiveRawKey(kv.Key)) continue;
                    if (kv.Value.LastAccessTick < oldestTick)
                    {
                        oldestTick = kv.Value.LastAccessTick;
                        victim = kv.Key;
                    }
                }
                if (victim is null) break;
                release = RemoveRawLocked(victim.Value, release);
            }

            bool fits = _rawCacheBytes + raster.ByteLength <= budget;
            if (active || fits)
            {
                // One reference is owned by the cache; the second is the worker's lease.
                entry = new CachedRawPage(raster, ++_accessTick, initialRefCount: 2);
                _rawCache[key] = entry;
                _rawCacheBytes += raster.ByteLength;
            }
            else
            {
                // A prefetch raster that cannot fit beside the visible raw pages: keep it only
                // for the current filter pass, then return its buffer to the pool.
                entry = new CachedRawPage(raster, 0);
            }
        }

        ReleaseRawBuffers(release);
        return entry;
    }

    private void ReleaseRawLease(CachedRawPage entry)
    {
        bool release;
        lock (_cacheLock)
        {
            entry.RefCount--;
            release = entry.RefCount <= 0;
        }
        if (release) _engine.ReleaseRawBuffer(entry.Raster.Pixels);
    }

    private bool IsActiveRawKey(RawPageKey key) =>
        key.ScaleBucketPercent == _currentScaleBucket &&
        key.RotationDegrees == _currentRotation &&
        key.PageIndex >= _currentFirstVisible &&
        key.PageIndex <= _currentLastVisible;

    private List<byte[]>? EvictRawIfNeededLocked()
    {
        List<byte[]>? release = null;
        long budget = Volatile.Read(ref _rawCacheBudgetBytes);
        while (_rawCacheBytes > budget)
        {
            RawPageKey? victim = null;
            long oldestTick = long.MaxValue;
            foreach (var kv in _rawCache)
            {
                if (IsActiveRawKey(kv.Key)) continue;
                if (kv.Value.LastAccessTick < oldestTick)
                {
                    oldestTick = kv.Value.LastAccessTick;
                    victim = kv.Key;
                }
            }
            if (victim is null) break;
            release = RemoveRawLocked(victim.Value, release);
        }
        return release;
    }

    private List<byte[]>? RemoveRawLocked(RawPageKey key, List<byte[]>? release)
    {
        if (!_rawCache.Remove(key, out var entry)) return release;
        _rawCacheBytes -= entry.Raster.ByteLength;
        entry.RefCount--;
        if (entry.RefCount <= 0) (release ??= new List<byte[]>()).Add(entry.Raster.Pixels);
        return release;
    }

    private List<byte[]>? ClearRawCacheLocked()
    {
        List<byte[]>? release = null;
        foreach (var entry in _rawCache.Values)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0) (release ??= new List<byte[]>()).Add(entry.Raster.Pixels);
        }
        _rawCache.Clear();
        _rawCacheBytes = 0;
        return release;
    }

    private void ReleaseRawBuffers(List<byte[]>? buffers)
    {
        if (buffers is null) return;
        foreach (var buffer in buffers) _engine.ReleaseRawBuffer(buffer);
    }

    /// <summary>
    /// Converts WPF zoom + monitor DPI scale into the PDFium render scale relative to 72 DPI points,
    /// rounding UP to the nearest 5% bucket so pages are never undersampled and upscaled blurry.
    /// </summary>
    public static int ComputeRenderScaleBucket(double zoomScale, double dpiScale)
    {
        double pdfPointToPhysicalPx = zoomScale * dpiScale * DipPerPdfPoint;
        int raw = (int)Math.Ceiling(pdfPointToPhysicalPx * 100.0);
        int clamped = Math.Clamp(raw, 35, 1200);
        return ((clamped + 4) / 5) * 5;
    }

    private bool HasCached(PageCacheKey key)
    {
        lock (_cacheLock)
        {
            return key.Tier == RenderTier.Thumbnail
                ? _thumbCache.ContainsKey(key)
                : _pageCache.ContainsKey(key);
        }
    }

    private void Store(PageCacheKey key, BitmapSource bitmap, long estimatedBytes)
    {
        lock (_cacheLock)
        {
            var dict = key.Tier == RenderTier.Thumbnail ? _thumbCache : _pageCache;
            if (dict.TryGetValue(key, out var existing))
            {
                if (key.Tier == RenderTier.Thumbnail) _thumbCacheBytes -= existing.EstimatedBytes;
                else _pageCacheBytes -= existing.EstimatedBytes;
            }

            dict[key] = new CachedPageBitmap(key, bitmap, estimatedBytes, ++_accessTick);
            if (key.Tier == RenderTier.Thumbnail) _thumbCacheBytes += estimatedBytes;
            else _pageCacheBytes += estimatedBytes;

            EvictIfNeeded(key.Tier);
        }
        CacheStatsChanged?.Invoke();
    }

    private void EvictIfNeeded(RenderTier tier)
    {
        var dict = tier == RenderTier.Thumbnail ? _thumbCache : _pageCache;
        long budget = tier == RenderTier.Thumbnail ? MaxThumbnailCacheBytes : Volatile.Read(ref _maxPageCacheBytes);
        ref long currentBytes = ref (tier == RenderTier.Thumbnail ? ref _thumbCacheBytes : ref _pageCacheBytes);
        int visFirst = _currentFirstVisible;
        int visLast = _currentLastVisible;
        int activeScale = _currentScaleBucket;
        int activeRotation = _currentRotation;
        bool activeInvert = _currentInvertColors;
        int activeFilter = _currentFilterSignature;

        while (currentBytes > budget && dict.Count > 1)
        {
            PageCacheKey? victim = null;
            double worstScore = double.MinValue;

            foreach (var kv in dict)
            {
                var k = kv.Key;
                if (tier == RenderTier.Page)
                {
                    // Never evict a bitmap for a page/style the user is looking at right now.
                    // Under very tight budgets a single page can exceed the cap; prefetch
                    // renders must not push the visible page out and leave a blank viewport.
                    if (k.PageIndex >= visFirst && k.PageIndex <= visLast &&
                        k.ScaleBucketPercent == activeScale && k.RotationDegrees == activeRotation &&
                        k.InvertColors == activeInvert && k.FilterSignature == activeFilter)
                        continue;
                }
                else
                {
                    bool isCurrentlyVisible = k.PageIndex >= visFirst && k.PageIndex <= visLast;
                    if (isCurrentlyVisible && dict.Count > 4) continue;
                }

                long age = _accessTick - kv.Value.LastAccessTick;
                double dist = Math.Abs(k.PageIndex - (visFirst + visLast) * 0.5);
                double score = age + dist * 4.0;

                if (score > worstScore)
                {
                    worstScore = score;
                    victim = k;
                }
            }

            if (victim is null) break;

            currentBytes -= dict[victim.Value].EstimatedBytes;
            dict.Remove(victim.Value);
        }
    }

    private async Task WorkerLoopAsync()
    {
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _signal.WaitAsync(token).ConfigureAwait(false);

                while (!token.IsCancellationRequested)
                {
                    RenderRequest? next = DequeueBest();
                    if (next is null) break;

                    var req = next.Value;
                    if (req.Key.Tier == RenderTier.Page && req.Generation != Volatile.Read(ref _generation))
                    {
                        RemoveInFlight(req.Key);
                        continue;
                    }

                    if (HasCached(req.Key))
                    {
                        RemoveInFlight(req.Key);
                        continue;
                    }

                    long renderStart = Stopwatch.GetTimestamp();
                    (System.Windows.Media.Imaging.BitmapSource Bitmap, long EstimatedBytes)? rendered = null;
                    CachedRawPage? rawLease = null;
                    try
                    {
                        if (req.Key.InvertColors)
                        {
                            // Dark mode reuses the unfiltered page raster: a slider tick only pays
                            // for the pixel filter, not for another PDFium rasterization pass.
                            rawLease = AcquireRawPage(
                                req.Key.PageIndex,
                                req.Key.ScaleBucketPercent,
                                req.Key.RotationDegrees,
                                req.Generation);
                            if (rawLease is null) continue;

                            if (req.Key.Tier == RenderTier.Page && req.Generation != Volatile.Read(ref _generation))
                                continue;

                            rendered = _engine.FilterRawPage(rawLease.Raster, req.DarkFilter);
                        }
                        else if (req.Key.SoftPaperSignature != 0 && req.SoftPaper is { Enabled: true } softPaper)
                        {
                            // Soft Paper reuses the same raw raster cache as dark mode; slider
                            // ticks only re-run the pixel transform and never involve a GPU
                            // compositor effect that could tear or leave stale tiles mid-scroll.
                            rawLease = AcquireRawPage(
                                req.Key.PageIndex,
                                req.Key.ScaleBucketPercent,
                                req.Key.RotationDegrees,
                                req.Generation);
                            if (rawLease is null) continue;

                            if (req.Key.Tier == RenderTier.Page && req.Generation != Volatile.Read(ref _generation))
                                continue;

                            rendered = _engine.FilterRawPageSoftPaper(rawLease.Raster, softPaper);
                        }
                        else
                        {
                            rendered = _engine.RenderPage(
                                req.Key.PageIndex,
                                req.ScaleFactor,
                                req.Key.RotationDegrees,
                                invertColors: false,
                                req.DarkFilter);
                        }
                    }
                    finally
                    {
                        if (rawLease is not null) ReleaseRawLease(rawLease);
                        RemoveInFlight(req.Key);
                    }

                    if (rendered is not { } result) continue;
                    // Drop results whose document/style generation was superseded while rendering.
                    if (req.Generation != Volatile.Read(ref _generation)) continue;

                    if (req.Key.Tier == RenderTier.Page)
                    {
                        RecordPageRaster(Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds);
                    }
                    Store(req.Key, result.Bitmap, result.EstimatedBytes);
                    PageRendered?.Invoke(req.Key, result.Bitmap);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }
    }

    private void RecordPageRaster(double elapsedMs)
    {
        double previous = Volatile.Read(ref _averageRenderMs);
        double updated = previous <= 0 ? elapsedMs : previous * 0.8 + elapsedMs * 0.2;
        Volatile.Write(ref _averageRenderMs, updated);
        Volatile.Write(ref _lastRenderMs, elapsedMs);
        Interlocked.Increment(ref _completedRenders);
    }

    private RenderRequest? DequeueBest()
    {
        lock (_queueLock)
        {
            if (_pendingQueue.Count == 0) return null;

            int bestIdx = 0;
            double bestPriority = _pendingQueue[0].Priority;
            for (int i = 1; i < _pendingQueue.Count; i++)
            {
                if (_pendingQueue[i].Priority < bestPriority)
                {
                    bestPriority = _pendingQueue[i].Priority;
                    bestIdx = i;
                }
            }

            var req = _pendingQueue[bestIdx];
            _pendingQueue.RemoveAt(bestIdx);
            _inFlight.Add(req.Key);
            return req;
        }
    }

    private void RemoveInFlight(PageCacheKey key)
    {
        lock (_queueLock)
        {
            _inFlight.Remove(key);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _signal.Release();
        try { _workerTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        List<byte[]>? releaseRaw;
        lock (_cacheLock)
        {
            releaseRaw = ClearRawCacheLocked();
        }
        ReleaseRawBuffers(releaseRaw);
        _cts.Dispose();
        _signal.Dispose();
    }

    private readonly record struct RawPageKey(int PageIndex, int ScaleBucketPercent, int RotationDegrees);

    private sealed class CachedRawPage
    {
        public CachedRawPage(RawPageRaster raster, long tick, int initialRefCount = 1)
        {
            Raster = raster;
            LastAccessTick = tick;
            RefCount = initialRefCount;
        }

        public RawPageRaster Raster { get; }
        public long LastAccessTick { get; set; }
        public int RefCount { get; set; } // one cache reference plus one per active lease
    }

    private readonly record struct RenderRequest(
        PageCacheKey Key,
        double ScaleFactor,
        double Priority,
        int Generation,
        DarkFilterSettings DarkFilter,
        SoftPaperSettings? SoftPaper);
}
