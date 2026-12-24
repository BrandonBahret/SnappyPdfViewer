using System.Text.RegularExpressions;
using System.Windows;

namespace SnappyPdfViewer.Services;

public readonly record struct HighlightBoxInput(Rect Rect, bool MathLike, int BlockId);

public sealed record PageHighlightGeometry(IReadOnlyList<Rect> Rects, IReadOnlyList<Rect> Obstacles)
{
    public static readonly PageHighlightGeometry Empty =
        new(Array.Empty<Rect>(), Array.Empty<Rect>());
}

/// <summary>
/// Port of textglide's obstacle-safe highlight geometry. Selected glyph boxes are grouped into
/// clean paragraph/line bands while never growing across unselected glyphs, keeping multi-column
/// layouts, formulas and partial line starts from bleeding into neighboring text.
/// </summary>
public static class TextGlideHighlight
{
    private static readonly Regex MathSymbolRe = new(
        "[=+\u00D7\u00F7\u2211\u222B\u221A\u2264\u2265\u2260\u221E\u27E8\u27E9\u2202\u2207\u03BB\u03BC\u03C3\u03C0\u03C6\u03C9\u0393\u0394]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly record struct Region(Rect Box, bool IsNarrowDelimiter, bool MathLike, int BlockId);

    public static IReadOnlyList<Rect> GroupHighlightRects(
        IReadOnlyList<HighlightBoxInput> selected,
        double pageWidth,
        double pageHeight,
        IReadOnlyList<Rect> unselected,
        bool vertical = false,
        double? referenceEmPx = null)
    {
        if (vertical)
        {
            var transposedSelected = selected
                .Select(s => new HighlightBoxInput(Transpose(s.Rect), s.MathLike, s.BlockId))
                .ToList();
            var transposedUnselected = unselected.Select(Transpose).ToList();
            var grouped = GroupHighlightRects(
                transposedSelected, pageHeight, pageWidth, transposedUnselected, false, referenceEmPx);
            return grouped.Select(Transpose).ToList();
        }

        if (!(pageWidth > 0 && pageHeight > 0)) return Array.Empty<Rect>();

        var boxes = selected
            .Where(s => IsValidRect(s.Rect))
            .Select(s => new Region(
                new Rect(
                    s.Rect.X * pageWidth,
                    s.Rect.Y * pageHeight,
                    s.Rect.Width * pageWidth,
                    s.Rect.Height * pageHeight),
                false, s.MathLike, s.BlockId))
            .OrderBy(s => s.Box.Y)
            .ThenBy(s => s.Box.X)
            .ToList();
        if (boxes.Count == 0) return Array.Empty<Rect>();

        var obstacleBoxes = unselected
            .Where(IsValidRect)
            .Select(r => new Rect(r.X * pageWidth, r.Y * pageHeight, r.Width * pageWidth, r.Height * pageHeight))
            .ToList();

        double em;
        if (referenceEmPx is double refEm && double.IsFinite(refEm) && refEm > 0)
        {
            em = Math.Max(4, refEm);
        }
        else
        {
            var proseHeights = boxes
                .Where(b => b.Box.Width >= b.Box.Height)
                .Select(b => b.Box.Height)
                .OrderBy(h => h)
                .ToList();
            List<double> samples;
            if (proseHeights.Count > 0)
            {
                samples = proseHeights;
            }
            else
            {
                samples = boxes
                    .Select(b => Math.Min(b.Box.Width, b.Box.Height))
                    .OrderBy(h => h)
                    .ToList();
            }
            em = Math.Max(4, samples[samples.Count / 2]);
        }

        double tol = Math.Max(0.25, em * 0.08);
        double maxStackGap = em * 1.25;
        var obstacleGrid = new ObstacleGrid(obstacleBoxes, em * 2);

        Region? TryMerge(Region candidate, Region next, bool allowStacks)
        {
            if (candidate.BlockId >= 0 && next.BlockId >= 0 && candidate.BlockId != next.BlockId)
                return null;

            var a = candidate.Box;
            var b = next.Box;
            double gapX = Math.Max(Math.Max(a.X - TextGlideGeometry.Right(b), b.X - TextGlideGeometry.Right(a)), 0);
            double gapY = Math.Max(Math.Max(a.Y - TextGlideGeometry.Bottom(b), b.Y - TextGlideGeometry.Bottom(a)), 0);
            double xOverlap = TextGlideGeometry.OverlapLen(a.X, a.Width, b.X, b.Width);
            double yOverlap = TextGlideGeometry.OverlapLen(a.Y, a.Height, b.Y, b.Height);
            double minWidth = Math.Min(a.Width, b.Width);
            double maxWidth = Math.Max(a.Width, b.Width);

            // 1. Adjacent on the same visual line (allow wider math gaps within the same block).
            bool sameBlockKnown = candidate.BlockId >= 0 && candidate.BlockId == next.BlockId;
            double maxGapX = em * (candidate.IsNarrowDelimiter || next.IsNarrowDelimiter ? 2.6 : sameBlockKnown ? 3.2 : 1.3);
            bool adjacent = yOverlap > tol && gapX <= maxGapX;
            if (!adjacent && !allowStacks) return null;

            // 2. Stacked math components (fractions, scripts, narrow delimiters) - never prose lines.
            bool narrowMathStack =
                candidate.IsNarrowDelimiter ||
                next.IsNarrowDelimiter ||
                (candidate.MathLike && next.MathLike && maxWidth <= em * 3.2 && gapY <= em * 0.65);

            double centerOffset = Math.Abs(a.X + a.Width / 2 - (b.X + b.Width / 2));
            bool bothNarrowerThanColumn = maxWidth < pageWidth * 0.34;
            bool leftAlignedProse = Math.Abs(a.X - b.X) < em * 0.35 &&
                                    Math.Abs(TextGlideGeometry.Right(a) - TextGlideGeometry.Right(b)) > em * 1.2;

            bool wideFractionStack =
                !leftAlignedProse &&
                bothNarrowerThanColumn &&
                xOverlap >= minWidth * 0.55 &&
                gapY > 0 &&
                gapY <= em * 0.9 &&
                centerOffset <= Math.Max(em * 0.85, maxWidth * 0.14) &&
                ((candidate.MathLike && next.MathLike) ||
                 (a.Height <= em * 1.2 && b.Height <= em * 1.2 && gapY <= em * 0.65 &&
                  Math.Abs(a.X - b.X) > em * 0.2));

            bool stacked = (narrowMathStack || wideFractionStack) && xOverlap > tol && gapY <= maxStackGap;
            if (!adjacent && !stacked) return null;

            var merged = TextGlideGeometry.UnionRect(a, b);
            if (!obstacleGrid.IsClear(merged, tol)) return null;
            return new Region(
                merged,
                (candidate.IsNarrowDelimiter || next.IsNarrowDelimiter) && merged.Width <= em * 2.2,
                (candidate.MathLike && next.MathLike) || wideFractionStack,
                candidate.BlockId >= 0 ? candidate.BlockId : next.BlockId);
        }

        List<Region> MergeRegions(IReadOnlyList<Region> input, bool allowStacks)
        {
            double reach = allowStacks ? maxStackGap : 0;
            var done = new List<Region>();
            var active = new List<Region>();
            int sinceRetire = 0;

            foreach (var original in input)
            {
                var next = original;
                // Input is sorted by top edge, so regions ending above this one's reach are finished.
                if (++sinceRetire >= 32)
                {
                    sinceRetire = 0;
                    double top = next.Box.Y - reach;
                    for (int i = active.Count - 1; i >= 0; i--)
                    {
                        if (TextGlideGeometry.Bottom(active[i].Box) < top)
                        {
                            done.Add(active[i]);
                            active.RemoveAt(i);
                        }
                    }
                }

                int idx = 0;
                while (idx < active.Count)
                {
                    var merged = TryMerge(active[idx], next, allowStacks);
                    if (merged.HasValue)
                    {
                        next = merged.Value;
                        active.RemoveAt(idx);
                        idx = 0;
                    }
                    else
                    {
                        idx++;
                    }
                }
                active.Add(next);
            }

            return done.Concat(active)
                .OrderBy(r => r.Box.Y)
                .ThenBy(r => r.Box.X)
                .ToList();
        }

        var singles = boxes.Select(box =>
        {
            bool isNarrowDelimiter = box.Box.Height > em * 1.55 && box.Box.Width < em * 1.6;
            bool isScriptSize = box.Box.Height < em * 0.82 && box.Box.Width <= em * 3.0;
            return new Region(
                box.Box,
                isNarrowDelimiter,
                box.MathLike || isNarrowDelimiter || isScriptSize,
                box.BlockId);
        }).ToList();

        // Whole lines first: half of a prose line can look like the denominator of a short line above it.
        var regions = MergeRegions(MergeRegions(singles, false), true);

        return regions.Select(r => new Rect(
            r.Box.X / pageWidth,
            r.Box.Y / pageHeight,
            r.Box.Width / pageWidth,
            r.Box.Height / pageHeight)).ToList();
    }

    public static PageHighlightGeometry ComputePageHighlightGeometry(
        PageLayout layout,
        int startRunIndex,
        int startOffset,
        int endRunIndex,
        int endOffset)
    {
        if (startRunIndex > endRunIndex || (startRunIndex == endRunIndex && startOffset >= endOffset))
            return PageHighlightGeometry.Empty;

        double pageWidth = Math.Max(1, layout.LogicalWidthPx);
        double pageHeight = Math.Max(1, layout.LogicalHeightPx);

        var horizontal = new List<HighlightBoxInput>();
        var vertical = new List<HighlightBoxInput>();
        var unselectedLogical = new List<Rect>();
        var selectedSet = new HashSet<int>();

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;

        void TrackEnvelope(IReadOnlyList<Rect> rects)
        {
            for (int i = 0; i < rects.Count; i++)
            {
                var r = rects[i];
                if (r.X < minX) minX = r.X;
                if (r.Y < minY) minY = r.Y;
                double rx = TextGlideGeometry.Right(r);
                double by = TextGlideGeometry.Bottom(r);
                if (rx > maxX) maxX = rx;
                if (by > maxY) maxY = by;
            }
        }

        TextGlideText.ForEachRunSlice(
            layout,
            startRunIndex,
            startOffset,
            endRunIndex,
            endOffset,
            (run, from, to) =>
            {
                selectedSet.Add(run.RunIndex);
                var selRects = TextGlideCaret.RunSliceRects(run, from, to);
                TrackEnvelope(selRects);

                bool isNarrowMath =
                    run.Rect.Height < layout.MedianEm * 0.84 ||
                    (run.Rect.Width < 0.25 && MathSymbolRe.IsMatch(run.Text));

                for (int i = 0; i < selRects.Length; i++)
                {
                    var box = new HighlightBoxInput(selRects[i], isNarrowMath, run.BlockId);
                    if (run.Vertical) vertical.Add(box);
                    else horizontal.Add(box);
                }

                // The space beside a cut belongs to nobody, so the highlight's padding may use it.
                int before = Math.Clamp(from, 0, run.Text.Length);
                while (before > 0 && char.IsWhiteSpace(run.Text[before - 1])) before--;
                int after = Math.Clamp(to, 0, run.Text.Length);
                while (after < run.Text.Length && char.IsWhiteSpace(run.Text[after])) after++;

                unselectedLogical.AddRange(TextGlideCaret.RunSliceRects(run, 0, before));
                unselectedLogical.AddRange(TextGlideCaret.RunSliceRects(run, after, run.Text.Length));
            },
            includeBackground: startRunIndex == endRunIndex);

        if (horizontal.Count == 0 && vertical.Count == 0)
            return PageHighlightGeometry.Empty;

        double pad = Math.Max(layout.MedianEm * 2.0, 0.018);
        for (int i = 0; i < layout.Runs.Length; i++)
        {
            var run = layout.Runs[i];
            if (selectedSet.Contains(run.RunIndex) || run.IsBackground) continue;
            var r = run.Rect;
            if (TextGlideGeometry.Right(r) < minX - pad || r.X > maxX + pad ||
                TextGlideGeometry.Bottom(r) < minY - pad || r.Y > maxY + pad)
                continue;
            unselectedLogical.Add(r);
        }

        double? referenceEmPx = layout.MedianEm > 0 ? layout.MedianEm * pageHeight : null;
        var grouped = new List<Rect>();
        grouped.AddRange(GroupHighlightRects(horizontal, pageWidth, pageHeight, unselectedLogical, false, referenceEmPx));
        grouped.AddRange(GroupHighlightRects(vertical, pageWidth, pageHeight, unselectedLogical, true, referenceEmPx));

        return new PageHighlightGeometry(grouped, unselectedLogical);
    }

    private static Rect Transpose(Rect r) => new(r.Y, r.X, r.Height, r.Width);
    private static bool IsValidRect(Rect r) => TextGlideGeometry.IsValidRect(r);
}
