using System.Text;
using System.Windows;

namespace SnappyPdfViewer.Services;

public enum SelectionGranularity
{
    Char,
    Word,
    Line,
    Block
}

/// <summary>Document-level caret position that survives page virtualization and zoom.</summary>
public readonly record struct DocCaret(int Page, int RunIndex, int Offset)
{
    public static int Compare(DocCaret a, DocCaret b)
    {
        if (a.Page != b.Page) return a.Page.CompareTo(b.Page);
        if (a.RunIndex != b.RunIndex) return a.RunIndex.CompareTo(b.RunIndex);
        return a.Offset.CompareTo(b.Offset);
    }

    public static (DocCaret Start, DocCaret End) Order(DocCaret anchor, DocCaret focus) =>
        Compare(anchor, focus) <= 0 ? (anchor, focus) : (focus, anchor);
}

/// <summary>One positioned text run inside a page, in unrotated normalized logical page coordinates.</summary>
public sealed class LayoutRun
{
    public int RunIndex { get; init; }
    public int ItemIndex { get; init; }
    public int LineId { get; set; }
    public int BlockId { get; set; }
    public int ParagraphId { get; set; }
    public string Text { get; init; } = string.Empty;
    public Rect Rect { get; init; }
    /// <summary>Normalized box for every UTF-16 code unit in <see cref="Text"/>.</summary>
    public Rect[] GlyphRects { get; init; } = Array.Empty<Rect>();
    public double Angle { get; init; }
    public bool Vertical { get; init; }
    public bool Rotated { get; init; }
    public bool IsBackground { get; set; }
    public bool Rtl { get; init; }
    public bool Hanging { get; init; }
    public bool HasEOL { get; init; }
    public bool SpaceBefore { get; set; }

    internal int[]? GraphemeOffsets;
    internal Rect[]? GraphemeRects;
}

public sealed class LogicalLine
{
    public int LineId { get; init; }
    public int BlockId { get; init; }
    public int ParagraphId { get; set; }
    public bool Vertical { get; init; }
    public Rect Rect { get; init; }
    public int[] RunIndices { get; init; } = Array.Empty<int>();
    public string StitchedText { get; init; } = string.Empty;
    public int[] RunStarts { get; init; } = Array.Empty<int>();
}

public sealed class LayoutParagraph
{
    public int ParagraphId { get; init; }
    public int BlockId { get; init; }
    public Rect Rect { get; init; }
    public int[] LineIds { get; init; } = Array.Empty<int>();
    public int[] RunIndices { get; init; } = Array.Empty<int>();
}

public sealed class LayoutBlock
{
    public int BlockId { get; init; }
    public Rect Rect { get; init; }
    public int[] LineIds { get; init; } = Array.Empty<int>();
    public int[] ParagraphIds { get; init; } = Array.Empty<int>();
    public int[] RunIndices { get; init; } = Array.Empty<int>();
}

/// <summary>Pure, immutable page text layout in unrotated normalized logical coordinates.</summary>
public sealed class PageLayout
{
    public int Page { get; init; }
    public int MainRotation { get; init; }
    public double LogicalWidthPx { get; init; } = 612;
    public double LogicalHeightPx { get; init; } = 792;
    public LayoutRun[] Runs { get; init; } = Array.Empty<LayoutRun>();
    public LogicalLine[] Lines { get; init; } = Array.Empty<LogicalLine>();
    public LayoutParagraph[] Paragraphs { get; init; } = Array.Empty<LayoutParagraph>();
    public LayoutBlock[] Blocks { get; init; } = Array.Empty<LayoutBlock>();
    public double MedianEm { get; init; } = 0.016;
    public int Version { get; init; }

    public bool HasText => Runs.Length > 0;
}

public sealed class PageSelectionSlice
{
    private readonly Lazy<PageHighlightGeometry> _geometry;
    private readonly Lazy<(string Text, string RawText)> _text;

    public int Page { get; }
    public DocCaret Start { get; }
    public DocCaret End { get; }
    public IReadOnlyList<Rect> Rects => _geometry.Value.Rects;
    public IReadOnlyList<Rect> Obstacles => _geometry.Value.Obstacles;
    public string Text => _text.Value.Text;
    public string RawText => _text.Value.RawText;

    public PageSelectionSlice(
        int page,
        DocCaret start,
        DocCaret end,
        Func<PageHighlightGeometry> geometryFactory,
        Func<(string Text, string RawText)> textFactory)
    {
        Page = page;
        Start = start;
        End = end;
        _geometry = new Lazy<PageHighlightGeometry>(geometryFactory, LazyThreadSafetyMode.PublicationOnly);
        _text = new Lazy<(string Text, string RawText)>(textFactory, LazyThreadSafetyMode.PublicationOnly);
    }
}

public sealed class DocumentSelection
{
    private readonly Lazy<string> _text;
    private readonly Lazy<string> _rawText;

    public DocCaret Anchor { get; }
    public DocCaret Focus { get; }
    public DocCaret Start { get; }
    public DocCaret End { get; }
    public SelectionGranularity Granularity { get; }
    public IReadOnlyList<PageSelectionSlice> Pages { get; }
    public IReadOnlyList<int> IncompletePages { get; }
    public bool IsDragging { get; }
    public string Text => _text.Value;
    public string RawText => _rawText.Value;

    public DocumentSelection(
        DocCaret anchor,
        DocCaret focus,
        DocCaret start,
        DocCaret end,
        SelectionGranularity granularity,
        IReadOnlyList<PageSelectionSlice> pages,
        IReadOnlyList<int> incompletePages,
        bool isDragging)
    {
        Anchor = anchor;
        Focus = focus;
        Start = start;
        End = end;
        Granularity = granularity;
        Pages = pages;
        IncompletePages = incompletePages;
        IsDragging = isDragging;
        _text = new Lazy<string>(() => TextGlideText.JoinMultiPageText(pages.Select(p => p.Text), dehyphenate: true));
        _rawText = new Lazy<string>(() => string.Join("\n", pages.Select(p => p.RawText)));
    }
}

public static class TextGlideGeometry
{
    public static double Right(Rect r) => r.X + r.Width;
    public static double Bottom(Rect r) => r.Y + r.Height;

    public static double Clamp(double value, double min, double max) =>
        Math.Max(min, Math.Min(max, value));

    public static int Clamp(int value, int min, int max) =>
        Math.Max(min, Math.Min(max, value));

    public static double Overlap1D(double a0, double a1, double b0, double b1) =>
        Math.Max(0, Math.Min(a1, b1) - Math.Max(a0, b0));

    public static double OverlapLen(double a, double lenA, double b, double lenB) =>
        Math.Max(0, Math.Min(a + lenA, b + lenB) - Math.Max(a, b));

    public static bool IsValidRect(Rect r) =>
        !double.IsNaN(r.X) && !double.IsNaN(r.Y) && !double.IsNaN(r.Width) && !double.IsNaN(r.Height) &&
        !double.IsInfinity(r.X) && !double.IsInfinity(r.Y) && !double.IsInfinity(r.Width) && !double.IsInfinity(r.Height) &&
        r.Width > 0 && r.Height > 0;

    public static Rect UnionRect(Rect a, Rect b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        double right = Math.Max(Right(a), Right(b));
        double bottom = Math.Max(Bottom(a), Bottom(b));
        return new Rect(x, y, Math.Max(0, right - x), Math.Max(0, bottom - y));
    }

    public static Rect UnionRects(IReadOnlyList<Rect> rects)
    {
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            if (r.X < minX) minX = r.X;
            if (r.Y < minY) minY = r.Y;
            double rx = Right(r);
            double by = Bottom(r);
            if (rx > maxX) maxX = rx;
            if (by > maxY) maxY = by;
        }
        if (double.IsInfinity(minX)) return Rect.Empty;
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    public static (double Dx, double Dy) BoxAxisDelta(Rect rect, Point p) =>
        (Math.Max(Math.Max(rect.X - p.X, p.X - Right(rect)), 0),
         Math.Max(Math.Max(rect.Y - p.Y, p.Y - Bottom(rect)), 0));

    public static int NormalizeCardinalRotation(int degrees)
    {
        int norm = (((int)Math.Round(degrees / 90.0) * 90) % 360 + 360) % 360;
        return norm is 90 or 180 or 270 ? norm : 0;
    }

    public static Rect UnrotateRect(Rect r, int rotation) => rotation switch
    {
        90 => new Rect(r.Y, 1 - r.X - r.Width, r.Height, r.Width),
        180 => new Rect(1 - r.X - r.Width, 1 - r.Y - r.Height, r.Width, r.Height),
        270 => new Rect(1 - r.Y - r.Height, r.X, r.Height, r.Width),
        _ => r
    };

    public static Rect RotateRectToScreen(Rect r, int rotation) => rotation switch
    {
        90 => new Rect(1 - r.Y - r.Height, r.X, r.Height, r.Width),
        180 => new Rect(1 - r.X - r.Width, 1 - r.Y - r.Height, r.Width, r.Height),
        270 => new Rect(r.Y, 1 - r.X - r.Width, r.Height, r.Width),
        _ => r
    };

    public static Point UnrotatePoint(Point p, int rotation) => rotation switch
    {
        90 => new Point(p.Y, 1 - p.X),
        180 => new Point(1 - p.X, 1 - p.Y),
        270 => new Point(1 - p.Y, p.X),
        _ => p
    };
}

/// <summary>Spatial Y-bucket grid for O(local) obstacle checks while grouping highlight rects.</summary>
public sealed class ObstacleGrid
{
    private readonly Dictionary<int, List<Rect>> _buckets = new();
    private readonly double _bucketSize;

    public ObstacleGrid(IReadOnlyList<Rect> obstacles, double bucketSize)
    {
        _bucketSize = Math.Max(1e-4, bucketSize);
        for (int i = 0; i < obstacles.Count; i++)
        {
            var o = obstacles[i];
            if (!TextGlideGeometry.IsValidRect(o)) continue;
            int b0 = (int)Math.Floor(o.Y / _bucketSize);
            int b1 = (int)Math.Floor(TextGlideGeometry.Bottom(o) / _bucketSize);
            for (int b = b0; b <= b1; b++)
            {
                if (!_buckets.TryGetValue(b, out var list))
                {
                    list = new List<Rect>();
                    _buckets[b] = list;
                }
                list.Add(o);
            }
        }
    }

    public bool IsEmpty => _buckets.Count == 0;

    public bool IsClear(Rect r, double tol)
    {
        if (_buckets.Count == 0) return true;
        int b0 = (int)Math.Floor(r.Y / _bucketSize);
        int b1 = (int)Math.Floor(TextGlideGeometry.Bottom(r) / _bucketSize);
        for (int b = b0; b <= b1; b++)
        {
            if (!_buckets.TryGetValue(b, out var list)) continue;
            for (int i = 0; i < list.Count; i++)
            {
                var o = list[i];
                if (TextGlideGeometry.OverlapLen(r.X, r.Width, o.X, o.Width) > tol &&
                    TextGlideGeometry.OverlapLen(r.Y, r.Height, o.Y, o.Height) > tol)
                    return false;
            }
        }
        return true;
    }
}
