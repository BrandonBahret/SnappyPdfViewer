using System.Text.RegularExpressions;
using System.Windows;

namespace SnappyPdfViewer.Services;

public sealed class ResolvedCaret
{
    public DocCaret Caret { get; init; }
    public double Distance { get; init; }
    public double Dx { get; init; }
    public double Dy { get; init; }
    public double Em { get; init; }
    public bool Vertical { get; init; }
    public bool DirectHit { get; init; }
    public int BlockId { get; init; }
}

/// <summary>
/// Port of textglide's geometric caret resolution, word/line/paragraph expansion and keyboard
/// stepping over a page layout.
/// </summary>
public static class TextGlideCaret
{
    private static readonly Regex UpperStartRegex = new(@"^\s*\p{Lu}", RegexOptions.Compiled);
    private static readonly Regex SentenceEndRegex = new(@"[.!?:""')]$", RegexOptions.Compiled);

    private static Rect UnionGlyphRects(LayoutRun run, int from, int to)
    {
        from = TextGlideGeometry.Clamp(from, 0, run.Text.Length);
        to = TextGlideGeometry.Clamp(to, from, run.Text.Length);
        if (to <= from) return Rect.Empty;

        if (run.GlyphRects.Length == run.Text.Length)
        {
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            for (int i = from; i < to; i++)
            {
                var r = run.GlyphRects[i];
                if (r.Width <= 0 || r.Height <= 0) continue;
                if (r.X < minX) minX = r.X;
                if (r.Y < minY) minY = r.Y;
                if (TextGlideGeometry.Right(r) > maxX) maxX = TextGlideGeometry.Right(r);
                if (TextGlideGeometry.Bottom(r) > maxY) maxY = TextGlideGeometry.Bottom(r);
            }
            if (!double.IsInfinity(minX))
                return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
        }

        if (from == 0 && to == run.Text.Length) return run.Rect;
        double len = Math.Max(1, run.Text.Length);
        double x = run.Rect.X + run.Rect.Width * (from / len);
        double w = run.Rect.Width * ((to - from) / len);
        return new Rect(x, run.Rect.Y, Math.Max(0, w), run.Rect.Height);
    }

    internal static (int[] Offsets, Rect[] Rects) EnsureGraphemeRects(LayoutRun run)
    {
        if (run.GraphemeOffsets is not null && run.GraphemeRects is not null)
            return (run.GraphemeOffsets, run.GraphemeRects);

        int[] offsets = TextGlideText.GraphemeOffsets(run.Text);
        var rects = new Rect[Math.Max(0, offsets.Length - 1)];
        for (int i = 0; i < rects.Length; i++)
            rects[i] = UnionGlyphRects(run, offsets[i], offsets[i + 1]);
        run.GraphemeOffsets = offsets;
        run.GraphemeRects = rects;
        return (offsets, rects);
    }

    public static Rect[] RunSliceRects(LayoutRun run, int from, int to)
    {
        if (to <= from) return Array.Empty<Rect>();
        int len = run.Text.Length;
        from = TextGlideGeometry.Clamp(from, 0, len);
        to = TextGlideGeometry.Clamp(to, from, len);
        if (to <= from) return Array.Empty<Rect>();
        if (run.Text.Substring(from, to - from).Trim().Length == 0) return Array.Empty<Rect>();
        if (from == 0 && to == len && !run.Rotated) return new[] { run.Rect };
        var merged = UnionGlyphRects(run, from, to);
        return merged.Width > 0 && merged.Height > 0 ? new[] { merged } : Array.Empty<Rect>();
    }

    public static DocCaret CaretInRun(PageLayout layout, LayoutRun run, Point local)
    {
        var (offsets, rects) = EnsureGraphemeRects(run);
        if (rects.Length == 0)
            return new DocCaret(layout.Page, run.RunIndex, 0);

        var first = rects[0];
        var last = rects[rects.Length - 1];
        double fcx = first.X + first.Width / 2;
        double fcy = first.Y + first.Height / 2;
        double lcx = last.X + last.Width / 2;
        double lcy = last.Y + last.Height / 2;
        double spanLen = Math.Sqrt((lcx - fcx) * (lcx - fcx) + (lcy - fcy) * (lcy - fcy));
        double rad = run.Angle * Math.PI / 180.0;
        double dir = run.Rtl ? -1 : 1;
        double axisX = spanLen > 1e-4 ? (lcx - fcx) / spanLen : Math.Cos(rad) * dir;
        double axisY = spanLen > 1e-4 ? (lcy - fcy) / spanLen : Math.Sin(rad) * dir;
        double target = local.X * axisX + local.Y * axisY;

        int bestIdx = 0;
        double bestDist = double.PositiveInfinity;
        int count = rects.Length;
        for (int b = 0; b <= count; b++)
        {
            double proj;
            if (b == 0)
            {
                var r = rects[0];
                double half = (Math.Abs(axisX) * r.Width + Math.Abs(axisY) * r.Height) / 2;
                proj = (r.X + r.Width / 2) * axisX + (r.Y + r.Height / 2) * axisY - half;
            }
            else if (b == count)
            {
                var r = rects[count - 1];
                double half = (Math.Abs(axisX) * r.Width + Math.Abs(axisY) * r.Height) / 2;
                proj = (r.X + r.Width / 2) * axisX + (r.Y + r.Height / 2) * axisY + half;
            }
            else
            {
                var prev = rects[b - 1];
                var next = rects[b];
                double pProj = (prev.X + prev.Width / 2) * axisX + (prev.Y + prev.Height / 2) * axisY;
                double nProj = (next.X + next.Width / 2) * axisX + (next.Y + next.Height / 2) * axisY;
                proj = (pProj + nProj) / 2;
            }
            double dist = Math.Abs(proj - target);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = b;
            }
        }

        return new DocCaret(layout.Page, run.RunIndex, offsets[bestIdx]);
    }

    private static double WeightedBoxDistance(Rect rect, Point p, double crossWeight, bool vertical)
    {
        var (dx, dy) = TextGlideGeometry.BoxAxisDelta(rect, p);
        double x = vertical ? dx * crossWeight : dx;
        double y = vertical ? dy : dy * crossWeight;
        return Math.Sqrt(x * x + y * y);
    }

    private static List<LayoutBlock> CandidateBlocksForPoint(PageLayout layout, Point local, int? preferredBlockId)
    {
        var foregroundBlocks = layout.Blocks.Where(b =>
        {
            if (b.RunIndices.Length == 0) return false;
            var firstRun = layout.Runs[b.RunIndices[0]];
            return firstRun is not null && !firstRun.IsBackground;
        }).ToList();
        if (foregroundBlocks.Count <= 1) return layout.Blocks.ToList();

        double yPad = layout.MedianEm * 2.2;
        bool InBand(LayoutBlock b) => local.Y >= b.Rect.Y - yPad && local.Y <= TextGlideGeometry.Bottom(b.Rect) + yPad;

        var candidates = foregroundBlocks;
        var focusBlock = preferredBlockId is int pid
            ? foregroundBlocks.FirstOrDefault(b => b.BlockId == pid)
            : null;
        if (focusBlock is not null)
        {
            var f = focusBlock.Rect;
            bool InFocusColumn(LayoutBlock b) =>
                TextGlideGeometry.OverlapLen(b.Rect.X, b.Rect.Width, f.X, f.Width) >= Math.Min(b.Rect.Width, f.Width) * 0.5;
            var others = foregroundBlocks.Where(b => !InFocusColumn(b)).ToList();
            var level = others.Where(InBand).ToList();
            var neighbours = level.Count > 0 ? level : others;
            bool reached = neighbours.Any(b =>
                b.Rect.X > f.X ? local.X >= b.Rect.X : local.X <= TextGlideGeometry.Right(b.Rect));
            if (neighbours.Count > 0 && !reached)
                candidates = foregroundBlocks.Where(InFocusColumn).ToList();
        }

        var bandBlocks = candidates.Where(InBand).ToList();
        if (bandBlocks.Count >= 2)
        {
            LayoutBlock? bestBlock = null;
            double bestScore = double.PositiveInfinity;
            foreach (var block in bandBlocks)
            {
                var (dx, dy) = TextGlideGeometry.BoxAxisDelta(block.Rect, local);
                double hysteresis = preferredBlockId == block.BlockId ? -layout.MedianEm * 0.25 : 0;
                double score = dx * 3.2 + dy + hysteresis;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestBlock = block;
                }
            }
            if (bestBlock is not null) return new List<LayoutBlock> { bestBlock };
        }
        return candidates;
    }

    private readonly record struct NearestRun(LayoutRun Run, double Distance);

    private static NearestRun? NearestRunInLine(PageLayout layout, LogicalLine line, Point local, bool allowBackground)
    {
        NearestRun? best = null;
        foreach (int runIndex in line.RunIndices)
        {
            if (runIndex < 0 || runIndex >= layout.Runs.Length) continue;
            var run = layout.Runs[runIndex];
            if (run is null || (run.IsBackground && !allowBackground)) continue;
            var (dx, dy) = TextGlideGeometry.BoxAxisDelta(run.Rect, local);
            double distance = dx + dy * 0.5;
            if (best is null || distance < best.Value.Distance) best = new NearestRun(run, distance);
        }
        return best;
    }

    private static bool HoldsTallMath(LogicalLine line) => false;

    public static ResolvedCaret? ResolveCaretOnPage(
        PageLayout layout,
        Point local,
        int? preferredBlockId = null,
        int? previousLineId = null,
        bool allowBackground = false)
    {
        if (layout.Runs.Length == 0) return null;

        // 1. Direct hit inside any foreground tight run box wins immediately (tightest box wins).
        LayoutRun? directRun = null;
        double directArea = double.PositiveInfinity;
        for (int i = 0; i < layout.Runs.Length; i++)
        {
            var run = layout.Runs[i];
            if (run.IsBackground) continue;
            var r = run.Rect;
            if (local.X >= r.X && local.X <= TextGlideGeometry.Right(r) &&
                local.Y >= r.Y && local.Y <= TextGlideGeometry.Bottom(r))
            {
                double area = r.Width * r.Height;
                if (area < directArea)
                {
                    directArea = area;
                    directRun = run;
                }
            }
        }
        if (directRun is not null)
        {
            return new ResolvedCaret
            {
                Caret = CaretInRun(layout, directRun, local),
                Distance = 0,
                Dx = 0,
                Dy = 0,
                Em = directRun.Vertical ? directRun.Rect.Width : directRun.Rect.Height,
                Vertical = directRun.Vertical,
                DirectHit = true,
                BlockId = directRun.BlockId,
            };
        }

        // 2. Column-aware geometric search for whitespace / margins / near-misses.
        var blocks = CandidateBlocksForPoint(layout, local, preferredBlockId);
        LayoutRun? bestRun = null;
        double bestScore = double.PositiveInfinity;

        LogicalLine? prevLine = previousLineId is int plid && plid >= 0 && plid < layout.Lines.Length
            ? layout.Lines[plid]
            : null;
        bool softLineRetain =
            prevLine is not null &&
            !prevLine.Vertical &&
            local.Y >= prevLine.Rect.Y - prevLine.Rect.Height * 0.15 &&
            local.Y <= TextGlideGeometry.Bottom(prevLine.Rect) + prevLine.Rect.Height * 0.15;

        double bandPad = layout.MedianEm * 0.25;
        var level = new List<LogicalLine>();
        foreach (var block in blocks)
        {
            foreach (int lineId in block.LineIds)
            {
                if (lineId < 0 || lineId >= layout.Lines.Length) continue;
                var line = layout.Lines[lineId];
                if (line.Vertical || line.RunIndices.Length == 0) continue;
                if (line.RunIndices[0] < layout.Runs.Length &&
                    layout.Runs[line.RunIndices[0]].IsBackground && !allowBackground) continue;
                if (local.Y >= line.Rect.Y - bandPad && local.Y <= TextGlideGeometry.Bottom(line.Rect) + bandPad)
                    level.Add(line);
            }
        }

        bool YieldsToEquation(LogicalLine line)
        {
            var own = TextGlideGeometry.BoxAxisDelta(line.Rect, local).Dx;
            if (own <= layout.MedianEm) return false;
            foreach (var tall in level)
            {
                if (tall.Rect.Height <= line.Rect.Height * 1.5) continue;
                if (tall.Rect.Y > line.Rect.Y) continue;
                if (TextGlideGeometry.Bottom(tall.Rect) < TextGlideGeometry.Bottom(line.Rect)) continue;
                if (!HoldsTallMath(tall)) continue;
                var nearest = NearestRunInLine(layout, tall, local, allowBackground);
                if (nearest is not null && nearest.Value.Distance < own) return true;
            }
            return false;
        }

        LogicalLine? bestBandLine = null;
        bool bestBandContains = false;
        double bestBandScore = double.PositiveInfinity;

        foreach (var line in level)
        {
            double lineBottom = TextGlideGeometry.Bottom(line.Rect);
            double dyToLine = Math.Max(Math.Max(line.Rect.Y - local.Y, local.Y - lineBottom), 0);
            bool contains = dyToLine == 0;
            if (bestBandContains && !contains) continue;

            double metric = contains
                ? Math.Abs(local.Y - (line.Rect.Y + line.Rect.Height / 2))
                : dyToLine;
            double affinity = softLineRetain && line.LineId == previousLineId ? 0.92 : 1;
            double score = metric * affinity;

            if (((contains && !bestBandContains) || score < bestBandScore) && !YieldsToEquation(line))
            {
                bestBandContains = contains;
                bestBandScore = score;
                bestBandLine = line;
            }
        }

        if (bestBandLine is not null)
            bestRun = NearestRunInLine(layout, bestBandLine, local, allowBackground)?.Run;

        // 2b. Fallback (inter-paragraph vertical gap or sparse layout).
        if (bestRun is null)
        {
            foreach (var block in blocks)
            {
                foreach (int runIndex in block.RunIndices)
                {
                    if (runIndex < 0 || runIndex >= layout.Runs.Length) continue;
                    var run = layout.Runs[runIndex];
                    if (run is null || (run.IsBackground && !allowBackground)) continue;
                    double score = WeightedBoxDistance(run.Rect, local, 3.8, run.Vertical);
                    if (softLineRetain && run.LineId == previousLineId) score *= 0.72;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestRun = run;
                    }
                }
            }
        }

        if (bestRun is null)
        {
            foreach (var run in layout.Runs)
            {
                if (run is null || (run.IsBackground && !allowBackground)) continue;
                double score = WeightedBoxDistance(run.Rect, local, 3.8, run.Vertical);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestRun = run;
                }
            }
        }

        if (bestRun is null) return null;

        var (dx, dy) = TextGlideGeometry.BoxAxisDelta(bestRun.Rect, local);
        return new ResolvedCaret
        {
            Caret = CaretInRun(layout, bestRun, local),
            Distance = Math.Sqrt(dx * dx + dy * dy),
            Dx = dx,
            Dy = dy,
            Em = bestRun.Vertical ? bestRun.Rect.Width : bestRun.Rect.Height,
            Vertical = bestRun.Vertical,
            DirectHit = false,
            BlockId = bestRun.BlockId,
        };
    }

    public static DocCaret? PageStartCaret(PageLayout layout)
    {
        foreach (var run in layout.Runs)
        {
            if (!run.IsBackground) return new DocCaret(layout.Page, run.RunIndex, 0);
        }
        if (layout.Runs.Length == 0) return null;
        var first = layout.Runs[0];
        return new DocCaret(layout.Page, first.RunIndex, 0);
    }

    public static DocCaret? PageEndCaret(PageLayout layout)
    {
        for (int i = layout.Runs.Length - 1; i >= 0; i--)
        {
            var run = layout.Runs[i];
            if (!run.IsBackground) return new DocCaret(layout.Page, run.RunIndex, run.Text.Length);
        }
        if (layout.Runs.Length == 0) return null;
        var last = layout.Runs[layout.Runs.Length - 1];
        return new DocCaret(layout.Page, last.RunIndex, last.Text.Length);
    }

    private static DocCaret StitchedIndexToCaret(PageLayout layout, LogicalLine line, int stitchedIdx, bool isEnd)
    {
        int count = line.RunIndices.Length;
        int clamped = TextGlideGeometry.Clamp(stitchedIdx, 0, line.StitchedText.Length);
        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = (int)Math.Ceiling((lo + hi) / 2.0);
            if (line.RunStarts[mid] <= clamped) lo = mid;
            else hi = mid - 1;
        }

        int k = lo;
        if (isEnd && k > 0 && clamped <= line.RunStarts[k])
        {
            k -= 1;
            var prevRun = layout.Runs[line.RunIndices[k]];
            return new DocCaret(layout.Page, prevRun.RunIndex, prevRun.Text.Length);
        }

        var run = layout.Runs[line.RunIndices[k]];
        return new DocCaret(layout.Page, run.RunIndex,
            TextGlideGeometry.Clamp(clamped - line.RunStarts[k], 0, run.Text.Length));
    }

    public static (DocCaret Start, DocCaret End) ExpandCaretToWord(PageLayout layout, DocCaret caret)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return (caret, caret);
        var run = layout.Runs[caret.RunIndex];
        if (run.LineId < 0 || run.LineId >= layout.Lines.Length) return (caret, caret);
        var line = layout.Lines[run.LineId];
        if (line.StitchedText.Length == 0 || line.RunIndices.Length == 0) return (caret, caret);

        int idxInLine = Array.IndexOf(line.RunIndices, caret.RunIndex);
        if (idxInLine < 0 || idxInLine >= line.RunStarts.Length) return (caret, caret);

        string text = line.StitchedText;
        int rawPos = TextGlideGeometry.Clamp(line.RunStarts[idxInLine] + caret.Offset, 0, text.Length);
        char charAt = rawPos < text.Length ? text[rawPos] : '\0';
        char charBefore = rawPos > 0 ? text[rawPos - 1] : '\0';
        int probePos = rawPos > 0 &&
                       !(charAt != '\0' && TextGlideText.IsWordChar(charAt)) &&
                       charBefore != '\0' && TextGlideText.IsWordChar(charBefore)
            ? rawPos - 1
            : rawPos;

        int s = probePos;
        int e = probePos;
        while (s > 0 && TextGlideText.IsWordChar(text[s - 1])) s--;
        while (e < text.Length && TextGlideText.IsWordChar(text[e])) e++;
        int matchedStart = s;
        int matchedEnd = Math.Max(e, Math.Min(text.Length, probePos + 1));

        string rawSeg = text.Substring(matchedStart, matchedEnd - matchedStart);
        if (TextGlideText.ContainsMidLetterPunctuation(rawSeg))
        {
            int rel = TextGlideGeometry.Clamp(probePos - matchedStart, 0, rawSeg.Length);
            int subStart = 0;
            int subEnd = rawSeg.Length;
            for (int i = rel - 1; i >= 0; i--)
            {
                if (rawSeg[i] is ',' or ';' or ':')
                {
                    subStart = i + 1;
                    break;
                }
            }
            for (int i = rel; i < rawSeg.Length; i++)
            {
                if (rawSeg[i] is ',' or ';' or ':')
                {
                    subEnd = i;
                    break;
                }
            }
            if (subEnd > subStart)
            {
                matchedEnd = matchedStart + subEnd;
                matchedStart = matchedStart + subStart;
            }
        }

        var start = StitchedIndexToCaret(layout, line, matchedStart, false);
        var end = StitchedIndexToCaret(layout, line, matchedEnd, true);
        return DocCaret.Compare(start, end) <= 0 ? (start, end) : (end, start);
    }

    public static (DocCaret Start, DocCaret End) ExpandCaretToLine(PageLayout layout, DocCaret caret)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return (caret, caret);
        var run = layout.Runs[caret.RunIndex];
        if (run.LineId < 0 || run.LineId >= layout.Lines.Length) return (caret, caret);
        var line = layout.Lines[run.LineId];
        if (line.RunIndices.Length == 0) return (caret, caret);
        var firstRun = layout.Runs[line.RunIndices[0]];
        var lastRun = layout.Runs[line.RunIndices[line.RunIndices.Length - 1]];
        return (new DocCaret(layout.Page, firstRun.RunIndex, 0),
                new DocCaret(layout.Page, lastRun.RunIndex, lastRun.Text.Length));
    }

    public static (DocCaret Start, DocCaret End) ExpandCaretToParagraph(PageLayout layout, DocCaret caret)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return (caret, caret);
        var run = layout.Runs[caret.RunIndex];
        if (run.ParagraphId < 0 || run.ParagraphId >= layout.Paragraphs.Length)
            return ExpandCaretToBlock(layout, caret);
        var para = layout.Paragraphs[run.ParagraphId];
        if (para.RunIndices.Length == 0) return ExpandCaretToBlock(layout, caret);
        var firstRun = layout.Runs[para.RunIndices[0]];
        var lastRun = layout.Runs[para.RunIndices[para.RunIndices.Length - 1]];
        return (new DocCaret(layout.Page, firstRun.RunIndex, 0),
                new DocCaret(layout.Page, lastRun.RunIndex, lastRun.Text.Length));
    }

    public static (DocCaret Start, DocCaret End) ExpandCaretToBlock(PageLayout layout, DocCaret caret)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return (caret, caret);
        var run = layout.Runs[caret.RunIndex];
        if (run.BlockId < 0 || run.BlockId >= layout.Blocks.Length) return (caret, caret);
        var block = layout.Blocks[run.BlockId];
        if (block.RunIndices.Length == 0) return (caret, caret);
        var firstRun = layout.Runs[block.RunIndices[0]];
        var lastRun = layout.Runs[block.RunIndices[block.RunIndices.Length - 1]];
        return (new DocCaret(layout.Page, firstRun.RunIndex, 0),
                new DocCaret(layout.Page, lastRun.RunIndex, lastRun.Text.Length));
    }

    public static DocCaret? StepCaretByGrapheme(PageLayout layout, DocCaret caret, int delta)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return null;
        var run = layout.Runs[caret.RunIndex];
        var (offsets, _) = EnsureGraphemeRects(run);
        int idx = Array.FindIndex(offsets, o => o >= caret.Offset);
        if (idx < 0) idx = offsets.Length - 1;

        int nextIdx = idx + delta;
        if (nextIdx >= 0 && nextIdx < offsets.Length)
            return new DocCaret(layout.Page, run.RunIndex, offsets[nextIdx]);

        int nextRunIdx = caret.RunIndex + delta;
        while (nextRunIdx >= 0 && nextRunIdx < layout.Runs.Length && layout.Runs[nextRunIdx].IsBackground)
            nextRunIdx += delta;
        if (nextRunIdx < 0 || nextRunIdx >= layout.Runs.Length) return null;
        var nextRun = layout.Runs[nextRunIdx];
        var (nextOffsets, _) = EnsureGraphemeRects(nextRun);
        int offset;
        if (delta > 0)
        {
            offset = nextRun.SpaceBefore
                ? 0
                : (nextOffsets.Length > 1 ? nextOffsets[1] : nextRun.Text.Length);
        }
        else
        {
            offset = run.SpaceBefore
                ? nextRun.Text.Length
                : nextOffsets[Math.Max(0, nextOffsets.Length - 2)];
        }
        return new DocCaret(layout.Page, nextRun.RunIndex, offset);
    }

    private static bool IsBackgroundLine(PageLayout layout, LogicalLine? line)
    {
        if (line is null || line.RunIndices.Length == 0) return true;
        int firstIdx = line.RunIndices[0];
        return firstIdx < 0 || firstIdx >= layout.Runs.Length || layout.Runs[firstIdx].IsBackground;
    }

    public static LogicalLine? AdjacentLine(PageLayout layout, int fromLineId, int delta)
    {
        for (int i = fromLineId + delta; i >= 0 && i < layout.Lines.Length; i += delta)
        {
            if (!IsBackgroundLine(layout, layout.Lines[i])) return layout.Lines[i];
        }
        return null;
    }

    private static List<(int Start, int End)> WordIntervals(string text)
    {
        var result = new List<(int, int)>();
        foreach (Match match in Regex.Matches(text, @"[\p{L}\p{N}_]+"))
            result.Add((match.Index, match.Index + match.Length));
        return result;
    }

    public static DocCaret? StepCaretByWord(PageLayout layout, DocCaret caret, int delta)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return null;
        var run = layout.Runs[caret.RunIndex];
        if (run.LineId < 0 || run.LineId >= layout.Lines.Length) return null;
        LogicalLine? line = layout.Lines[run.LineId];
        int idxInLine = Array.IndexOf(line.RunIndices, caret.RunIndex);
        if (idxInLine < 0 || idxInLine >= line.RunStarts.Length) return null;
        int pos = line.RunStarts[idxInLine] + caret.Offset;

        while (line is not null)
        {
            int target = -1;
            foreach (var (start, end) in WordIntervals(line.StitchedText))
            {
                if (delta > 0 && end > pos)
                {
                    target = end;
                    break;
                }
                if (delta < 0 && start < pos) target = start;
            }
            if (target >= 0) return StitchedIndexToCaret(layout, line, target, delta > 0);
            line = AdjacentLine(layout, line.LineId, delta);
            pos = delta > 0 ? 0 : (line?.StitchedText.Length ?? 0);
        }
        return null;
    }

    public static Rect? CaretRect(PageLayout layout, DocCaret caret)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return null;
        var run = layout.Runs[caret.RunIndex];
        var (offsets, rects) = EnsureGraphemeRects(run);
        if (rects.Length == 0) return run.Vertical
            ? new Rect(run.Rect.X, TextGlideGeometry.Bottom(run.Rect), run.Rect.Width, 0)
            : new Rect(TextGlideGeometry.Right(run.Rect), run.Rect.Y, 0, run.Rect.Height);

        int found = Array.FindIndex(offsets, o => o >= caret.Offset);
        int boundary = found < 0 ? offsets.Length - 1 : found;
        bool trailing = boundary >= rects.Length;
        var r = rects[trailing ? rects.Length - 1 : boundary];
        if (run.Vertical)
        {
            bool upward = ((int)Math.Round(run.Angle / 90.0) % 4 == 3) != run.Rtl;
            return new Rect(r.X, trailing != upward ? TextGlideGeometry.Bottom(r) : r.Y, r.Width, 0);
        }
        return new Rect(trailing != run.Rtl ? TextGlideGeometry.Right(r) : r.X, r.Y, 0, r.Height);
    }

    public static DocCaret CaretOnLineAt(PageLayout layout, LogicalLine line, double goal)
    {
        if (line.RunIndices.Length == 0)
            return new DocCaret(layout.Page, 0, 0);
        LayoutRun bestRun = layout.Runs[line.RunIndices[0]];
        double bestGap = double.PositiveInfinity;
        foreach (int rIdx in line.RunIndices)
        {
            if (rIdx < 0 || rIdx >= layout.Runs.Length) continue;
            var rect = layout.Runs[rIdx].Rect;
            double gap = line.Vertical
                ? Math.Max(Math.Max(rect.Y - goal, goal - TextGlideGeometry.Bottom(rect)), 0)
                : Math.Max(Math.Max(rect.X - goal, goal - TextGlideGeometry.Right(rect)), 0);
            if (gap < bestGap)
            {
                bestGap = gap;
                bestRun = layout.Runs[rIdx];
            }
        }
        var bestRect = bestRun.Rect;
        var target = line.Vertical
            ? new Point(bestRect.X + bestRect.Width / 2, goal)
            : new Point(goal, bestRect.Y + bestRect.Height / 2);
        return CaretInRun(layout, bestRun, target);
    }

    public static DocCaret? StepCaretByLine(PageLayout layout, DocCaret caret, int delta, double? goalX = null)
    {
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return null;
        var run = layout.Runs[caret.RunIndex];
        var target = AdjacentLine(layout, run.LineId, delta);
        if (target is null) return null;
        double? goal = goalX;
        if (goal is null)
        {
            var box = CaretRect(layout, caret) ?? run.Rect;
            goal = target.Vertical ? box.Y : box.X;
        }
        return CaretOnLineAt(layout, target, goal.Value);
    }

    public static double? LineStepGoal(PageLayout layout, DocCaret caret, int delta)
    {
        // Helper preserved for parity with textglide's sticky column; caller stores the goal.
        if (caret.RunIndex < 0 || caret.RunIndex >= layout.Runs.Length) return null;
        var run = layout.Runs[caret.RunIndex];
        var box = CaretRect(layout, caret) ?? run.Rect;
        return run.Vertical ? box.Y : box.X;
    }
}
