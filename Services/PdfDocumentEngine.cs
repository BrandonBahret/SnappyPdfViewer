using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

public readonly record struct PageChar(char Char, Rect NormalizedRect);
public readonly record struct InternalPageLink(Rect NormalizedRect, int DestinationPageIndex, Point? DestinationPoint);

/// <summary>
/// Thread-safe direct PDFium wrapper (using pdfium.dll bundled by Docnet.Core).
/// Opens the document ONCE via FPDF_LoadMemDocument64 with an LRU cache of 8 open page handles,
/// eliminating all Docnet IDocReader teardown/recreation crashes on zoom.
/// PDFium is not thread-safe, so every native call is strictly serialized under Gate.
/// </summary>
public sealed class PdfDocumentEngine : IDisposable, IDocumentTextSource
{
    // Keep enough source pixels for deep zooms while bounding pathological page sizes.
    private const int MaxRenderDimensionPx = 8192;
    private const long MaxRenderPixels = 32L * 1024 * 1024;
    private const int MaxCachedOpenPages = 8;

    private static readonly object Gate = new();

    static PdfDocumentEngine()
    {
        lock (Gate)
        {
            FPDF_InitLibrary();
        }
    }

    private GCHandle _dataPin;
    private bool _dataPinned;
    private IntPtr _doc = IntPtr.Zero;
    private readonly List<(int Index, IntPtr Ptr)> _openPages = new();

    private string? _filePath;
    private int _pageCount;
    private List<PageMetrics> _metrics = new();
    private bool _disposed;

    // Cache of extracted page text & character boxes for search, hover and drag-select/copy.
    // Concurrent so cached reads never have to wait behind a long PDFium page rasterization.
    private readonly ConcurrentDictionary<int, string> _textCache = new();
    private readonly ConcurrentDictionary<int, IReadOnlyList<PageChar>> _charCache = new();
    private readonly ConcurrentDictionary<int, IReadOnlyList<InternalPageLink>> _linkCache = new();

    // Exact-size reusable pixel buffers. Page rasters are tens of megabytes; reusing the same
    // buffers keeps them out of the LOH and avoids repeated zero-fill/GC work on every page.
    private readonly ConcurrentDictionary<int, ConcurrentBag<byte[]>> _bufferPool = new();
    private long _pooledBufferBytes;
    private const long MaxPooledBufferBytes = 192L * 1024 * 1024;

    public string? FilePath => _filePath;
    public int PageCount => _pageCount;
    public IReadOnlyList<PageMetrics> PageMetrics => _metrics;
    public bool IsOpen => _doc != IntPtr.Zero && _pageCount > 0;

    /// <summary>
    /// Opens a PDF once and collects exact page sizes without rasterizing any pages.
    /// </summary>
    public void Open(string filePath)
    {
        ThrowIfDisposed();
        if (!File.Exists(filePath))
            throw new FileNotFoundException("PDF file not found.", filePath);

        string fullPath = Path.GetFullPath(filePath);
        byte[] bytes = File.ReadAllBytes(fullPath);

        lock (Gate)
        {
            DisposeReadersLocked();

            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            IntPtr docPtr = IntPtr.Zero;
            try
            {
                docPtr = FPDF_LoadMemDocument64(pin.AddrOfPinnedObject(), (nuint)bytes.Length, null);
                if (docPtr == IntPtr.Zero)
                    throw new IOException("Damaged or password-protected PDF.");

                int count = FPDF_GetPageCount(docPtr);
                var list = new List<PageMetrics>(count);
                for (int i = 0; i < count; i++)
                {
                    SizeF s = default;
                    bool ok = FPDF_GetPageSizeByIndexF(docPtr, i, out s) != 0 && s.W > 0 && s.H > 0;
                    list.Add(new PageMetrics
                    {
                        Index = i,
                        WidthPoints = ok ? s.W : 612,
                        HeightPoints = ok ? s.H : 792
                    });
                }

                _dataPin = pin;
                _dataPinned = true;
                _doc = docPtr;
                _filePath = fullPath;
                _pageCount = count;
                _metrics = list;
                _textCache.Clear();
                _charCache.Clear();
                _linkCache.Clear();
            }
            catch
            {
                if (docPtr != IntPtr.Zero) FPDF_CloseDocument(docPtr);
                pin.Free();
                throw;
            }
        }
    }

    public void Close()
    {
        lock (Gate)
        {
            DisposeReadersLocked();
            _filePath = null;
            _pageCount = 0;
            _metrics = new();
            _textCache.Clear();
            _charCache.Clear();
            _linkCache.Clear();
        }
    }

    private IntPtr GetPageLocked(int pageIndex)
    {
        int at = _openPages.FindIndex(p => p.Index == pageIndex);
        if (at >= 0)
        {
            var hit = _openPages[at];
            _openPages.RemoveAt(at);
            _openPages.Add(hit);
            return hit.Ptr;
        }

        IntPtr pagePtr = FPDF_LoadPage(_doc, pageIndex);
        if (pagePtr == IntPtr.Zero) return IntPtr.Zero;

        _openPages.Add((pageIndex, pagePtr));
        if (_openPages.Count > MaxCachedOpenPages)
        {
            FPDF_ClosePage(_openPages[0].Ptr);
            _openPages.RemoveAt(0);
        }
        return pagePtr;
    }

    /// <summary>
    /// Renders a single page at the requested scale factor relative to 72 DPI PDF points.
    /// Never destroys or recreates the document on zoom changes.
    /// </summary>
    public (BitmapSource Bitmap, long EstimatedBytes)? RenderPage(
        int pageIndex,
        double scaleFactor,
        int rotationDegrees,
        bool invertColors,
        DarkFilterSettings? darkFilter = null)
    {
        if (_disposed || pageIndex < 0 || pageIndex >= _pageCount)
            return null;

        var metric = _metrics[pageIndex];
        int normalizedRot = ((rotationDegrees % 360) + 360) % 360;
        int rotSteps = normalizedRot / 90; // 0, 1, 2, 3
        bool swapped = (rotSteps % 2) == 1;

        double baseW = swapped ? metric.HeightPoints : metric.WidthPoints;
        double baseH = swapped ? metric.WidthPoints : metric.HeightPoints;

        double clampedScale = Math.Clamp(scaleFactor, 0.1, 12.0);
        double maxSidePts = Math.Max(baseW, baseH);
        if (maxSidePts * clampedScale > MaxRenderDimensionPx)
        {
            clampedScale = MaxRenderDimensionPx / maxSidePts;
        }

        // BGRA buffers use four bytes per pixel. Bound total allocation as well as each side.
        double requestedPixels = baseW * baseH * clampedScale * clampedScale;
        if (requestedPixels > MaxRenderPixels)
        {
            clampedScale *= Math.Sqrt(MaxRenderPixels / requestedPixels);
        }

        int width = Math.Max(16, (int)Math.Ceiling(baseW * clampedScale));
        int height = Math.Max(16, (int)Math.Ceiling(baseH * clampedScale));
        int stride = width * 4;
        int byteLength = checked(stride * height);
        // Rent an exact-size pooled buffer: multi-megabyte page buffers otherwise land on the
        // LOH every page and trigger GC pauses while the user is scrolling.
        byte[] rawBgra = RentBuffer(byteLength);
        try
        {
            lock (Gate)
            {
                if (_disposed || _doc == IntPtr.Zero) return null;

                IntPtr page = GetPageLocked(pageIndex);
                if (page == IntPtr.Zero) return null;

                var pin = GCHandle.Alloc(rawBgra, GCHandleType.Pinned);
                IntPtr bmp = IntPtr.Zero;
                try
                {
                    bmp = FPDFBitmap_CreateEx(width, height, 4 /* BGRA */, pin.AddrOfPinnedObject(), stride);
                    if (bmp == IntPtr.Zero) return null;

                    FPDFBitmap_FillRect(bmp, 0, 0, width, height, 0xFFFFFFFF);
                    FPDF_RenderPageBitmap(bmp, page, 0, 0, width, height, rotSteps, 1 /* FPDF_ANNOT */);
                }
                finally
                {
                    if (bmp != IntPtr.Zero) FPDFBitmap_Destroy(bmp);
                    pin.Free();
                }
            }

            if (invertColors)
            {
                FlattenAndApplyDarkFilter(rawBgra, byteLength, darkFilter);
            }

            var bitmap = BitmapSource.Create(
                width,
                height,
                96,
                96,
                PixelFormats.Bgr32,
                palette: null,
                pixels: rawBgra,
                stride: stride);

            bitmap.Freeze();
            return (bitmap, (long)byteLength);
        }
        finally
        {
            ReturnBuffer(rawBgra);
        }
    }

    private byte[] RentBuffer(int length)
    {
        if (_bufferPool.TryGetValue(length, out var bag) && bag.TryTake(out var pooled))
        {
            Interlocked.Add(ref _pooledBufferBytes, -length);
            return pooled;
        }
        return new byte[length];
    }

    private void ReturnBuffer(byte[] buffer)
    {
        // Cap retained scratch memory; extra buffers are left for GC like before.
        if (Interlocked.Read(ref _pooledBufferBytes) + buffer.Length > MaxPooledBufferBytes) return;
        var bag = _bufferPool.GetOrAdd(buffer.Length, static _ => new ConcurrentBag<byte[]>());
        if (bag.Count >= 3) return;
        bag.Add(buffer);
        Interlocked.Add(ref _pooledBufferBytes, buffer.Length);
    }

    /// <summary>Returns cached text without waiting on the PDFium render lock.</summary>
    public bool TryGetCachedPageText(int pageIndex, out string text)
    {
        if (_disposed || _doc == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pageCount)
        {
            text = string.Empty;
            return false;
        }
        return _textCache.TryGetValue(pageIndex, out text!);
    }

    /// <summary>Returns cached character boxes without waiting on the PDFium render lock.</summary>
    public bool TryGetCachedPageCharacters(int pageIndex, out IReadOnlyList<PageChar> chars)
    {
        if (_disposed || _doc == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pageCount)
        {
            chars = Array.Empty<PageChar>();
            return false;
        }
        return _charCache.TryGetValue(pageIndex, out chars!);
    }

    /// <summary>Returns cached internal links without waiting on the PDFium render lock.</summary>
    public bool TryGetCachedInternalPageLinks(int pageIndex, out IReadOnlyList<InternalPageLink> links)
    {
        if (_disposed || _doc == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pageCount)
        {
            links = Array.Empty<InternalPageLink>();
            return false;
        }
        return _linkCache.TryGetValue(pageIndex, out links!);
    }

    public string GetPageText(int pageIndex)
    {
        if (_disposed || pageIndex < 0 || pageIndex >= _pageCount)
            return string.Empty;
        if (_doc != IntPtr.Zero && _textCache.TryGetValue(pageIndex, out var cachedText))
            return cachedText;

        lock (Gate)
        {
            if (_doc == IntPtr.Zero) return string.Empty;
            if (_textCache.TryGetValue(pageIndex, out cachedText))
                return cachedText;

            IntPtr page = GetPageLocked(pageIndex);
            if (page == IntPtr.Zero) return string.Empty;

            IntPtr textPage = FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero) return string.Empty;

            try
            {
                int n = Math.Max(0, FPDFText_CountChars(textPage));
                var sb = new StringBuilder(n);
                for (int i = 0; i < n; i++)
                {
                    uint u = FPDFText_GetUnicode(textPage, i);
                    if (u > 0 && u <= 0xFFFF) sb.Append((char)u);
                }
                string text = sb.ToString();
                _textCache[pageIndex] = text;
                return text;
            }
            finally
            {
                FPDFText_ClosePage(textPage);
            }
        }
    }

    /// <summary>
    /// Returns lazily cached character bounding boxes normalized to [0..1] unrotated page coordinates
    /// so hit-testing and highlight rendering stay exact across any zoom or rotation.
    /// </summary>
    public IReadOnlyList<PageChar> GetPageCharacters(int pageIndex)
    {
        if (_disposed || pageIndex < 0 || pageIndex >= _pageCount)
            return Array.Empty<PageChar>();
        if (_doc != IntPtr.Zero && _charCache.TryGetValue(pageIndex, out var cachedChars))
            return cachedChars;

        lock (Gate)
        {
            if (_doc == IntPtr.Zero) return Array.Empty<PageChar>();
            if (_charCache.TryGetValue(pageIndex, out cachedChars))
                return cachedChars;

            IntPtr page = GetPageLocked(pageIndex);
            if (page == IntPtr.Zero) return Array.Empty<PageChar>();

            IntPtr textPage = FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero) return Array.Empty<PageChar>();

            try
            {
                int n = Math.Max(0, FPDFText_CountChars(textPage));
                var list = new List<PageChar>(n);
                for (int i = 0; i < n; i++)
                {
                    uint u = FPDFText_GetUnicode(textPage, i);
                    if (u == 0 || u > 0xFFFF) continue;

                    if (FPDFText_GetLooseCharBox(textPage, i, out var b) == 0 || b.Right <= b.Left)
                    {
                        list.Add(new PageChar((char)u, Rect.Empty));
                        continue;
                    }

                    FPDF_PageToDevice(page, 0, 0, 10000, 10000, 0, b.Left, b.Top, out int x1, out int y1);
                    FPDF_PageToDevice(page, 0, 0, 10000, 10000, 0, b.Right, b.Bottom, out int x2, out int y2);

                    double l = Math.Clamp(Math.Min(x1, x2) / 10000.0, 0.0, 1.0);
                    double t = Math.Clamp(Math.Min(y1, y2) / 10000.0, 0.0, 1.0);
                    double r = Math.Clamp(Math.Max(x1, x2) / 10000.0, 0.0, 1.0);
                    double bt = Math.Clamp(Math.Max(y1, y2) / 10000.0, 0.0, 1.0);
                    list.Add(new PageChar((char)u, new Rect(l, t, Math.Max(0, r - l), Math.Max(0, bt - t))));
                }

                _charCache[pageIndex] = list;
                return list;
            }
            catch
            {
                return Array.Empty<PageChar>();
            }
            finally
            {
                FPDFText_ClosePage(textPage);
            }
        }
    }

    /// <summary>Returns internal PDF link annotations on a page, with rectangles normalized to top-left page coordinates.</summary>
    public IReadOnlyList<InternalPageLink> GetInternalPageLinks(int pageIndex)
    {
        if (_disposed || pageIndex < 0 || pageIndex >= _pageCount)
            return Array.Empty<InternalPageLink>();
        if (_doc != IntPtr.Zero && _linkCache.TryGetValue(pageIndex, out var cachedLinks))
            return cachedLinks;

        lock (Gate)
        {
            if (_doc == IntPtr.Zero || pageIndex < 0 || pageIndex >= _pageCount) return Array.Empty<InternalPageLink>();
            if (_linkCache.TryGetValue(pageIndex, out cachedLinks)) return cachedLinks;
            IntPtr page = GetPageLocked(pageIndex);
            if (page == IntPtr.Zero) return Array.Empty<InternalPageLink>();
            var metrics = _metrics[pageIndex];
            var links = new List<InternalPageLink>();
            int position = 0;
            while (FPDFLink_Enumerate(page, ref position, out IntPtr link) != 0)
            {
                if (link == IntPtr.Zero || FPDFLink_GetAnnotRect(link, out RectF rect) == 0) continue;
                IntPtr dest = FPDFLink_GetDest(_doc, link);
                if (dest == IntPtr.Zero) continue;
                int target = FPDFDest_GetDestPageIndex(_doc, dest);
                if (target < 0 || target >= _pageCount) continue;
                Point? destinationPoint = null;
                if (FPDFDest_GetLocationInPage(dest, out int hasX, out int hasY, out _, out float destX, out float destY, out _) != 0 && hasY != 0)
                {
                    double normalizedX = hasX != 0 ? destX / metrics.WidthPoints : 0.5;
                    double normalizedY = 1.0 - destY / metrics.HeightPoints;
                    destinationPoint = new Point(Math.Clamp(normalizedX, 0, 1), Math.Clamp(normalizedY, 0, 1));
                }
                double left = rect.Left / metrics.WidthPoints;
                double right = rect.Right / metrics.WidthPoints;
                double top = 1.0 - rect.Top / metrics.HeightPoints;
                double bottom = 1.0 - rect.Bottom / metrics.HeightPoints;
                if (right > left && bottom > top)
                    links.Add(new InternalPageLink(new Rect(left, top, right - left, bottom - top), target, destinationPoint));
            }
            _linkCache[pageIndex] = links;
            return links;
        }
    }

    public async Task<List<SearchHit>> SearchAsync(
        string query,
        CancellationToken cancellationToken,
        IProgress<int>? progressPages = null)
    {
        var results = new List<SearchHit>();
        if (string.IsNullOrWhiteSpace(query) || !IsOpen) return results;

        string needle = query.Trim();
        int totalPages = _pageCount;

        await Task.Run(() =>
        {
            for (int i = 0; i < totalPages; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string text = GetPageText(i);
                if (!string.IsNullOrEmpty(text))
                {
                    int searchStart = 0;
                    int matchCount = 0;
                    while (true)
                    {
                        int idx = text.IndexOf(needle, searchStart, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0) break;

                        int snippetStart = Math.Max(0, idx - 28);
                        int snippetEnd = Math.Min(text.Length, idx + needle.Length + 36);
                        string snippet = text[snippetStart..snippetEnd]
                            .Replace('\r', ' ')
                            .Replace('\n', ' ')
                            .Trim();

                        results.Add(new SearchHit(i, matchCount++, snippet, idx, needle.Length));
                        searchStart = idx + needle.Length;
                    }
                }

                if ((i & 7) == 0 || i == totalPages - 1)
                {
                    progressPages?.Report(i + 1);
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        return results;
    }

    private void DisposeReadersLocked()
    {
        foreach (var p in _openPages)
        {
            if (p.Ptr != IntPtr.Zero) FPDF_ClosePage(p.Ptr);
        }
        _openPages.Clear();

        if (_doc != IntPtr.Zero)
        {
            FPDF_CloseDocument(_doc);
            _doc = IntPtr.Zero;
        }

        if (_dataPinned)
        {
            _dataPin.Free();
            _dataPinned = false;
        }
    }

    private static void FlattenAndApplyDarkFilter(
        byte[] bgra,
        int byteLength,
        DarkFilterSettings? settings)
    {
        var filter = settings ?? DarkFilterSettings.PresetGraphite();
        int minOut = Math.Clamp(filter.BackgroundLevel, 0, 80);
        int maxOut = Math.Clamp(filter.TextLevel, Math.Max(minOut + 40, 150), 255);
        double range = maxOut - minOut;
        double contrast = Math.Clamp(filter.Contrast, 0.6, 1.6);
        double warmth = Math.Clamp(filter.Warmth, 0.0, 1.0);
        bool grayscale = filter.Grayscale;

        // Luminance mapping table, shared by neutral and chromatic pixels.
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            double inv = (255 - v) / 255.0;
            double contrasted = ((inv - 0.5) * contrast) + 0.5;
            if (contrasted < 0) contrasted = 0;
            else if (contrasted > 1) contrasted = 1;
            lut[v] = (byte)Math.Round(minOut + contrasted * range);
        }

        // Integer fixed-point warmth multipliers avoid floating point in the pixel loop.
        bool applyWarmth = warmth > 0.001;
        int rMul = (int)Math.Round((1.0 + warmth * 0.12) * 256.0);
        int gMul = (int)Math.Round((1.0 - warmth * 0.02) * 256.0);
        int bMul = (int)Math.Round((1.0 - warmth * 0.30) * 256.0);

        // For chromatic pixels, the original HSL-style transform simplifies exactly to:
        //   out = lut[L] + (2*c - sum) * f(L) / (2 * (255 - |sum - 255|)),  sum = max + min
        // Precompute a fixed-point multiplier per possible sum (0..510) so the pixel loop
        // needs no divisions, only a multiply and shift.
        var chromaScale = new int[511];
        for (int sum = 0; sum <= 510; sum++)
        {
            int l = sum >> 1;
            int m = lut[l];
            int f = 255 - Math.Abs(2 * m - 255);
            int den = 255 - Math.Abs(sum - 255);
            chromaScale[sum] = den > 0 ? (f << 16) / (2 * den) : 0;
        }

        int limit = Math.Min(byteLength, bgra.Length);
        for (int i = 0; i < limit; i += 4)
        {
            int b = bgra[i];
            int g = bgra[i + 1];
            int r = bgra[i + 2];

            if (grayscale || (r == g && g == b))
            {
                int luma = grayscale ? ((r * 77 + g * 150 + b * 29) >> 8) : r;
                int mapped = lut[luma];
                r = mapped;
                g = mapped;
                b = mapped;
            }
            else
            {
                int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                int sum = maxC + minC;
                int delta = maxC - minC;
                int l = sum >> 1;

                if (delta <= 6)
                {
                    int mapped = lut[l];
                    r = mapped;
                    g = mapped;
                    b = mapped;
                }
                else
                {
                    int target = lut[l];
                    int sc = chromaScale[sum];
                    const int Half = 1 << 15;
                    int rn = (2 * r - sum) * sc;
                    int gn = (2 * g - sum) * sc;
                    int bn = (2 * b - sum) * sc;
                    r = target + ((rn + Half) >> 16);
                    g = target + ((gn + Half) >> 16);
                    b = target + ((bn + Half) >> 16);
                }
            }

            if (applyWarmth)
            {
                r = (r * rMul) >> 8;
                g = (g * gMul) >> 8;
                b = (b * bMul) >> 8;
            }

            bgra[i] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
            bgra[i + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
            bgra[i + 2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
            bgra[i + 3] = 255;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PdfDocumentEngine));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }

    #region Native PDFium Imports

    private const string LibName = "pdfium";

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeF { public float W, H; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF { public float Left, Top, Right, Bottom; }

    [DllImport(LibName)] private static extern void FPDF_InitLibrary();
    [DllImport(LibName)] private static extern IntPtr FPDF_LoadMemDocument64(IntPtr buf, nuint size, string? password);
    [DllImport(LibName)] private static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport(LibName)] private static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport(LibName)] private static extern int FPDF_GetPageSizeByIndexF(IntPtr doc, int i, out SizeF size);
    [DllImport(LibName)] private static extern IntPtr FPDF_LoadPage(IntPtr doc, int i);
    [DllImport(LibName)] private static extern void FPDF_ClosePage(IntPtr page);
    [DllImport(LibName)] private static extern IntPtr FPDFBitmap_CreateEx(int w, int h, int format, IntPtr scan, int stride);
    [DllImport(LibName)] private static extern void FPDFBitmap_FillRect(IntPtr bmp, int x, int y, int w, int h, uint color);
    [DllImport(LibName)] private static extern void FPDFBitmap_Destroy(IntPtr bmp);
    [DllImport(LibName)] private static extern void FPDF_RenderPageBitmap(IntPtr bmp, IntPtr page, int x, int y, int w, int h, int rot, int flags);
    [DllImport(LibName)] private static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(LibName)] private static extern void FPDFText_ClosePage(IntPtr text);
    [DllImport(LibName)] private static extern int FPDFText_CountChars(IntPtr text);
    [DllImport(LibName)] private static extern uint FPDFText_GetUnicode(IntPtr text, int i);
    [DllImport(LibName)] private static extern int FPDFText_GetLooseCharBox(IntPtr text, int i, out RectF box);
    [DllImport(LibName)] private static extern int FPDF_PageToDevice(IntPtr page, int x, int y, int w, int h, int rot, double px, double py, out int dx, out int dy);
    [DllImport(LibName)] private static extern int FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr linkAnnot);
    [DllImport(LibName)] private static extern int FPDFLink_GetAnnotRect(IntPtr linkAnnot, out RectF rect);
    [DllImport(LibName)] private static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr linkAnnot);
    [DllImport(LibName)] private static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr destination);
    [DllImport(LibName)] private static extern int FPDFDest_GetLocationInPage(IntPtr destination, out int hasX, out int hasY, out int hasZoom, out float x, out float y, out float zoom);

    #endregion
}
