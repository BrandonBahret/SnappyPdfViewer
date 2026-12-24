using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

public readonly record struct PageChar(char Char, Rect NormalizedRect)
{
    /// <summary>Screen-space glyph baseline direction in degrees (0 = left-to-right, 270 = upward).</summary>
    public double AngleDegrees { get; init; }
    public bool Vertical { get; init; }
    public bool Rotated { get; init; }
    public double FontSizePoints { get; init; }
}
public readonly record struct InternalPageLink(Rect NormalizedRect, int DestinationPageIndex, Point? DestinationPoint);

/// <summary>An unfiltered BGRA32 page raster owned by the caller until released back to the engine pool.</summary>
internal readonly record struct RawPageRaster(byte[] Pixels, int Width, int Height, int Stride, int ByteLength);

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
        var raw = RenderRawPage(pageIndex, scaleFactor, rotationDegrees);
        if (raw is not { } raster) return null;
        try
        {
            if (invertColors)
            {
                DarkFilterProcessor.Apply(raster.Pixels, raster.Pixels, raster.ByteLength, darkFilter);
            }

            var bitmap = CreateBitmap(raster.Pixels, raster.Width, raster.Height, raster.Stride);
            return (bitmap, (long)raster.ByteLength);
        }
        finally
        {
            ReturnBuffer(raster.Pixels);
        }
    }

    /// <summary>
    /// Rasterizes an unfiltered BGRA32 page through PDFium. The returned pixel buffer comes from
    /// the engine's pool and must be returned with <see cref="ReleaseRawBuffer"/> when no longer needed.
    /// </summary>
    internal RawPageRaster? RenderRawPage(int pageIndex, double scaleFactor, int rotationDegrees)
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
        // LOH every page and trigger GC pauses while the user is scrolling or dragging sliders.
        byte[] rawBgra = RentBuffer(byteLength);
        bool rendered = false;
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

            rendered = true;
            return new RawPageRaster(rawBgra, width, height, stride, byteLength);
        }
        finally
        {
            if (!rendered) ReturnBuffer(rawBgra);
        }
    }

    /// <summary>
    /// Applies the dark filter to an already rasterized raw page. This avoids re-running PDFium
    /// for every dark-mode slider tick: only the cheap pixel transform runs per filter change.
    /// </summary>
    internal (BitmapSource Bitmap, long EstimatedBytes)? FilterRawPage(RawPageRaster raw, DarkFilterSettings? darkFilter)
    {
        byte[] filtered = RentBuffer(raw.ByteLength);
        try
        {
            DarkFilterProcessor.Apply(raw.Pixels, filtered, raw.ByteLength, darkFilter);
            var bitmap = CreateBitmap(filtered, raw.Width, raw.Height, raw.Stride);
            return (bitmap, (long)raw.ByteLength);
        }
        finally
        {
            ReturnBuffer(filtered);
        }
    }

    /// <summary>
    /// Applies the Soft Paper light-mode transform to an already rasterized raw page.
    /// Filtered bitmaps are cached by SoftPaperSignature so slider ticks reuse the raw raster.
    /// </summary>
    internal (BitmapSource Bitmap, long EstimatedBytes)? FilterRawPageSoftPaper(RawPageRaster raw, SoftPaperSettings softPaper)
    {
        byte[] filtered = RentBuffer(raw.ByteLength);
        try
        {
            SoftPaperProcessor.Apply(raw.Pixels, filtered, raw.Width, raw.Height, raw.Stride, softPaper);
            var bitmap = CreateBitmap(filtered, raw.Width, raw.Height, raw.Stride);
            return (bitmap, (long)raw.ByteLength);
        }
        finally
        {
            ReturnBuffer(filtered);
        }
    }

    internal void ReleaseRawBuffer(byte[] buffer) => ReturnBuffer(buffer);

    private static BitmapSource CreateBitmap(byte[] pixels, int width, int height, int stride)
    {
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgr32,
            palette: null,
            pixels: pixels,
            stride: stride);
        bitmap.Freeze();
        return bitmap;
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
                byte[]? fontNameBuffer = null;
                for (int i = 0; i < n; i++)
                {
                    uint u = FPDFText_GetUnicode(textPage, i);
                    if (u == 0 || u > 0xFFFF) continue;
                    // PDFium reports a line-final hyphenation glyph as the control marker U+0002
                    // (U+FFFE in text extraction arrays); restore the printed hyphen.
                    char ch = u is 0x0002 or 0xFFFE ? '-' : (char)u;
                    if (ch is >= 'P' and <= 'S')
                        ch = MapLegacyMathGlyph(textPage, i, ch, ref fontNameBuffer);
                    sb.Append(ch);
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
                byte[]? fontNameBuffer = null;
                for (int i = 0; i < n; i++)
                {
                    uint u = FPDFText_GetUnicode(textPage, i);
                    if (u == 0 || u > 0xFFFF) continue;
                    // PDFium reports a line-final hyphenation glyph as the control marker U+0002
                    // (U+FFFE in text extraction arrays); restore the printed hyphen.
                    char ch = u is 0x0002 or 0xFFFE ? '-' : (char)u;
                    if (ch is >= 'P' and <= 'S')
                        ch = MapLegacyMathGlyph(textPage, i, ch, ref fontNameBuffer);

                    double angleDegrees = 0;
                    if (FPDFText_GetMatrix(textPage, i, out MatrixF matrix) != 0 &&
                        (matrix.A != 0 || matrix.B != 0))
                    {
                        double angle = Math.Atan2(-matrix.B, matrix.A) * (180.0 / Math.PI);
                        if (angle < 0) angle += 360.0;
                        if (angle >= 359.5) angle = 0;
                        angleDegrees = angle;
                    }
                    int quadrant = ((int)Math.Round(angleDegrees / 90.0) % 4 + 4) % 4;
                    bool vertical = quadrant == 1 || quadrant == 3;
                    double deviation = Math.Abs(angleDegrees - quadrant * 90.0);
                    if (deviation > 180) deviation = 360 - deviation;
                    bool rotated = deviation > 3.0;

                    double normalizedX = 0, normalizedY = 0, normalizedW = 0, normalizedH = 0;
                    if (FPDFText_GetLooseCharBox(textPage, i, out var b) != 0 && b.Right > b.Left)
                    {
                        FPDF_PageToDevice(page, 0, 0, 10000, 10000, 0, b.Left, b.Top, out int x1, out int y1);
                        FPDF_PageToDevice(page, 0, 0, 10000, 10000, 0, b.Right, b.Bottom, out int x2, out int y2);

                        double l = Math.Clamp(Math.Min(x1, x2) / 10000.0, 0.0, 1.0);
                        double t = Math.Clamp(Math.Min(y1, y2) / 10000.0, 0.0, 1.0);
                        double r = Math.Clamp(Math.Max(x1, x2) / 10000.0, 0.0, 1.0);
                        double bt = Math.Clamp(Math.Max(y1, y2) / 10000.0, 0.0, 1.0);
                        normalizedX = l;
                        normalizedY = t;
                        normalizedW = Math.Max(0, r - l);
                        normalizedH = Math.Max(0, bt - t);
                    }

                    list.Add(new PageChar(ch, new Rect(normalizedX, normalizedY, normalizedW, normalizedH))
                    {
                        AngleDegrees = angleDegrees,
                        Vertical = vertical,
                        Rotated = rotated,
                        FontSizePoints = ch == '\r' || ch == '\n' ? 0 : FPDFText_GetFontSize(textPage, i),
                    });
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

    /// <summary>
    /// Some TeX-produced PDFs embed CMEX math-extension glyphs without a ToUnicode map, so PDFium
    /// falls back to the raw font code ("P", "Q", "R", "S") for large operators. Remap those back
    /// to the symbols the glyphs actually draw so copied/selected formulas stay recognizable.
    /// </summary>
    private static char MapLegacyMathGlyph(IntPtr textPage, int index, char ch, ref byte[]? buffer)
    {
        try
        {
            buffer ??= new byte[128];
            uint length = FPDFText_GetFontInfo(textPage, index, buffer, (uint)buffer.Length, out _);
            if (length == 0) return ch;

            int count = (int)Math.Min(length, (uint)buffer.Length);
            int end = Array.IndexOf(buffer, (byte)0, 0, count);
            if (end < 0) end = count;
            string fontName = Encoding.ASCII.GetString(buffer, 0, end);
            if (!fontName.Contains("CMEX", StringComparison.OrdinalIgnoreCase)) return ch;

            return ch switch
            {
                'P' => '\u2211', // summation
                'Q' => '\u220F', // product
                'R' => '\u222B', // integral
                'S' => '\u2210', // coproduct
                _ => ch
            };
        }
        catch
        {
            return ch;
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct MatrixF { public float A, B, C, D, E, F; }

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
    [DllImport(LibName)] private static extern uint FPDFText_GetFontInfo(IntPtr text, int i, byte[]? buffer, uint buflen, out int flags);
    [DllImport(LibName)] private static extern int FPDFText_GetLooseCharBox(IntPtr text, int i, out RectF box);
    [DllImport(LibName)] private static extern int FPDFText_GetMatrix(IntPtr text, int i, out MatrixF matrix);
    [DllImport(LibName)] private static extern double FPDFText_GetFontSize(IntPtr text, int i);
    [DllImport(LibName)] private static extern int FPDF_PageToDevice(IntPtr page, int x, int y, int w, int h, int rot, double px, double py, out int dx, out int dy);
    [DllImport(LibName)] private static extern int FPDFLink_Enumerate(IntPtr page, ref int startPos, out IntPtr linkAnnot);
    [DllImport(LibName)] private static extern int FPDFLink_GetAnnotRect(IntPtr linkAnnot, out RectF rect);
    [DllImport(LibName)] private static extern IntPtr FPDFLink_GetDest(IntPtr document, IntPtr linkAnnot);
    [DllImport(LibName)] private static extern int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr destination);
    [DllImport(LibName)] private static extern int FPDFDest_GetLocationInPage(IntPtr destination, out int hasX, out int hasY, out int hasZoom, out float x, out float y, out float zoom);

    #endregion
}
