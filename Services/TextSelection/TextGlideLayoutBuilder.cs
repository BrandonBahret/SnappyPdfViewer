using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Port of textglide's XY-Cut layout analysis. Builds visual blocks, lines and paragraphs
/// from PDFium glyph boxes in unrotated normalized logical page coordinates, so selection
/// follows visual reading order (including multi-column pages) rather than raw PDF streams.
/// </summary>
public static class TextGlideLayoutBuilder
{
    private static int _versionCounter = 1;

    private sealed class InternalRun
    {
        public int ItemIndex;
        public int SourceOffset;
        public string Text = string.Empty;
        public bool HasEOL;
        public Rect Rect;
        public double Angle;
        public bool Vertical;
        public bool Rotated;
        public bool IsBackground;
        public bool Rtl;
        public bool Hanging;
        public Rect[] GlyphRects = Array.Empty<Rect>();
    }

    private static readonly Regex SingleMathDelimRe = new(@"^[\s()[\]{}|⟨⟩∫∑∏√⌈⌉⌊⌋]+$", RegexOptions.Compiled);
    private static readonly Regex UpperStartRe = new(@"^\s*\p{Lu}", RegexOptions.Compiled);
    private static readonly Regex LetterRe = new(@"\p{L}", RegexOptions.Compiled);

    private static readonly HashSet<char> SentenceEndSet = new() { '.', '!', '?', ':', '"', '\'', ')', ']' };
    private static readonly HashSet<char> BreakPunctSet = new() { ',', ';', ':', '!', '?', ')', ']', '}' };

    public static PageLayout Build(int page, IReadOnlyList<PageChar> chars, double pageWidthPoints, double pageHeightPoints)
    {
        int version = Interlocked.Increment(ref _versionCounter);
        List<InternalRun> runs = ExtractRuns(chars);
        if (runs.Count == 0)
        {
            return new PageLayout
            {
                Page = page,
                LogicalWidthPx = Math.Max(1, pageWidthPoints),
                LogicalHeightPx = Math.Max(1, pageHeightPoints),
                MedianEm = 0.016,
                Version = version,
            };
        }

        var rawHeights = new List<double>(runs.Count);
        foreach (var run in runs)
        {
            if (!run.Rotated && !run.Vertical && !run.Hanging && run.Rect.Height > 0)
                rawHeights.Add(run.Rect.Height);
        }
        double medianEm = Median(rawHeights, 0.016);
        ClassifyBackgroundRuns(runs, medianEm);

        var horizontal = runs.Where(r => !r.Vertical && !r.IsBackground).ToList();
        var verticalRuns = runs.Where(r => r.Vertical && !r.IsBackground).ToList();
        var background = runs.Where(r => r.IsBackground).ToList();
        var orderedBlocks = new List<(List<InternalRun> Runs, bool Vertical)>();
        foreach (var part in XyCutPartition(horizontal, medianEm))
        {
            if (part.Count > 0) orderedBlocks.Add((part, false));
        }
        if (verticalRuns.Count > 0) orderedBlocks.Add((verticalRuns, true));
        if (background.Count > 0) orderedBlocks.Add((background, false));

        var finalRuns = new List<LayoutRun>();
        var lines = new List<LogicalLine>();
        var paragraphs = new List<LayoutParagraph>();
        var blocks = new List<LayoutBlock>();

        foreach (var block in orderedBlocks)
        {
            int blockId = blocks.Count;
            var lineGroups = ClusterBlockLines(block.Runs, medianEm, block.Vertical);
            var blockLineIds = new List<int>();
            var blockParagraphIds = new List<int>();
            var blockRunIndices = new List<int>();
            double blockLeft = block.Runs.Count > 0 ? block.Runs.Min(r => r.Rect.X) : 0;

            var curParaLineIds = new List<int>();
            var curParaRunIndices = new List<int>();
            Rect? prevLineRect = null;
            string prevLineText = string.Empty;
            bool prevLineTall = false;

            void FlushParagraph()
            {
                if (curParaLineIds.Count == 0) return;
                int paragraphId = paragraphs.Count;
                foreach (int lid in curParaLineIds) lines[lid].ParagraphId = paragraphId;
                foreach (int ridx in curParaRunIndices) finalRuns[ridx].ParagraphId = paragraphId;
                paragraphs.Add(new LayoutParagraph
                {
                    ParagraphId = paragraphId,
                    BlockId = blockId,
                    Rect = TextGlideGeometry.UnionRects(curParaRunIndices.Select(idx => finalRuns[idx].Rect).ToList()),
                    LineIds = curParaLineIds.ToArray(),
                    RunIndices = curParaRunIndices.ToArray(),
                });
                blockParagraphIds.Add(paragraphId);
                curParaLineIds.Clear();
                curParaRunIndices.Clear();
            }

            foreach (var lineRuns in lineGroups)
            {
                int lineId = lines.Count;
                var runIndices = new List<int>(lineRuns.Count);
                var runStarts = new int[lineRuns.Count];
                var stitched = new StringBuilder();
                Rect? prevRunRect = null;
                bool rtlLine = lineRuns.Count(r => r.Rtl) > lineRuns.Count / 2.0;

                for (int k = 0; k < lineRuns.Count; k++)
                {
                    var r = lineRuns[k];
                    int runIndex = finalRuns.Count;
                    double em = block.Vertical ? r.Rect.Width : r.Rect.Height;

                    double gap = 0;
                    if (prevRunRect is Rect prev)
                    {
                        if (block.Vertical)
                        {
                            bool is270 = (int)Math.Round(r.Angle / 90.0) % 4 == 3;
                            gap = is270
                                ? prev.Y - TextGlideGeometry.Bottom(r.Rect)
                                : r.Rect.Y - TextGlideGeometry.Bottom(prev);
                        }
                        else
                        {
                            gap = rtlLine
                                ? prev.X - TextGlideGeometry.Right(r.Rect)
                                : r.Rect.X - TextGlideGeometry.Right(prev);
                        }
                    }

                    char lastChar = stitched.Length > 0 ? stitched[stitched.Length - 1] : '\0';
                    char firstChar = r.Text.Length > 0 ? r.Text[0] : '\0';
                    bool prevEndsWs = lastChar == ' ' || lastChar == '\t' || lastChar == '\u00A0';
                    bool nextStartsWs = firstChar == ' ' || firstChar == '\t' || firstChar == '\u00A0';

                    bool isNumericComma =
                        lastChar == ',' && stitched.Length >= 2 &&
                        char.IsDigit(stitched[stitched.Length - 2]) && char.IsDigit(firstChar);

                    bool prevEndsBreakPunct = !isNumericComma && BreakPunctSet.Contains(lastChar);
                    bool spaceBefore =
                        stitched.Length > 0 &&
                        !prevEndsWs &&
                        !nextStartsWs &&
                        (gap > Math.Max(medianEm * 0.1, em * 0.11) ||
                         (prevEndsBreakPunct && firstChar != '\0' && LetterRe.IsMatch(firstChar.ToString())));

                    if (spaceBefore) stitched.Append(' ');
                    runStarts[k] = stitched.Length;
                    stitched.Append(r.Text);

                    var placed = new LayoutRun
                    {
                        RunIndex = runIndex,
                        ItemIndex = r.ItemIndex,
                        LineId = lineId,
                        BlockId = blockId,
                        ParagraphId = 0,
                        Text = r.Text,
                        Rect = r.Rect,
                        GlyphRects = r.GlyphRects,
                        Angle = r.Angle,
                        Vertical = r.Vertical,
                        Rotated = r.Rotated,
                        IsBackground = r.IsBackground,
                        Rtl = r.Rtl,
                        Hanging = r.Hanging,
                        HasEOL = r.HasEOL,
                        SpaceBefore = spaceBefore,
                    };
                    finalRuns.Add(placed);
                    runIndices.Add(runIndex);
                    blockRunIndices.Add(runIndex);
                    prevRunRect = r.Rect;
                }

                var lineRect = TextGlideGeometry.UnionRects(runIndices.Select(idx => finalRuns[idx].Rect).ToList());
                bool lineTall = lineRuns.Any(r => r.Hanging);
                string stitchedText = stitched.ToString();

                if (prevLineRect is Rect prevRect)
                {
                    bool tallLine = prevLineTall || lineTall;
                    double lineHeight = Math.Max(Math.Max(medianEm, tallLine ? 0 : prevRect.Height),
                                                 Math.Max(tallLine ? 0 : lineRect.Height, 0.006));
                    double verticalGap = block.Vertical
                        ? lineRect.X - TextGlideGeometry.Right(prevRect)
                        : lineRect.Y - TextGlideGeometry.Bottom(prevRect);
                    string trimmedPrev = prevLineText.TrimEnd();
                    bool indentStart =
                        !block.Vertical &&
                        lineRect.X - blockLeft >= medianEm * 0.95 &&
                        prevRect.X - blockLeft < medianEm * 0.5 &&
                        trimmedPrev.Length > 0 &&
                        SentenceEndSet.Contains(trimmedPrev[trimmedPrev.Length - 1]);

                    bool afterDisplay =
                        !block.Vertical &&
                        prevLineTall &&
                        !lineTall &&
                        prevRect.X - blockLeft > medianEm * 3 &&
                        lineRect.X - blockLeft < medianEm * 0.5 &&
                        UpperStartRe.IsMatch(stitchedText);

                    if (verticalGap > lineHeight * 0.78 || indentStart || afterDisplay)
                        FlushParagraph();
                }

                lines.Add(new LogicalLine
                {
                    LineId = lineId,
                    BlockId = blockId,
                    ParagraphId = 0,
                    Vertical = block.Vertical,
                    Rect = lineRect,
                    RunIndices = runIndices.ToArray(),
                    StitchedText = stitchedText,
                    RunStarts = runStarts,
                });
                blockLineIds.Add(lineId);
                curParaLineIds.Add(lineId);
                curParaRunIndices.AddRange(runIndices);
                prevLineRect = lineRect;
                prevLineText = stitchedText;
                prevLineTall = lineTall;
            }

            FlushParagraph();

            blocks.Add(new LayoutBlock
            {
                BlockId = blockId,
                Rect = TextGlideGeometry.UnionRects(blockRunIndices.Select(idx => finalRuns[idx].Rect).ToList()),
                LineIds = blockLineIds.ToArray(),
                ParagraphIds = blockParagraphIds.ToArray(),
                RunIndices = blockRunIndices.ToArray(),
            });
        }

        return new PageLayout
        {
            Page = page,
            LogicalWidthPx = Math.Max(1, pageWidthPoints),
            LogicalHeightPx = Math.Max(1, pageHeightPoints),
            Runs = finalRuns.ToArray(),
            Lines = lines.ToArray(),
            Paragraphs = paragraphs.ToArray(),
            Blocks = blocks.ToArray(),
            MedianEm = medianEm,
            Version = version,
        };
    }

    /// <summary>
    /// Splits PDFium glyph boxes into stream-ordered visual runs. Consecutive glyphs on the same
    /// baseline with letter-size gaps stay in one run; word-size gaps and whitespace start new runs
    /// so line stitching can reconstruct spaces and word selection can cross span boundaries.
    /// </summary>
    private readonly record struct Glyph(char Ch, Rect Rect, double Angle, bool Vertical, bool Rotated);

    private static double AngleDifference(double a, double b)
    {
        double diff = Math.Abs(a - b) % 360.0;
        return diff > 180.0 ? 360.0 - diff : diff;
    }

    private static bool CanAppendToRun(InternalRun current, in Glyph glyph, double medianHeight)
    {
        var cur = current.Rect;
        var r = glyph.Rect;
        if (current.Vertical != glyph.Vertical) return false;
        if (AngleDifference(current.Angle, glyph.Angle) > 12.0) return false;
        if (current.Rotated != glyph.Rotated && current.Rotated && !glyph.Rotated) return false;

        double maxH = Math.Max(cur.Height, r.Height);
        double minH = Math.Min(cur.Height, r.Height);
        double maxW = Math.Max(cur.Width, r.Width);
        double minW = Math.Min(cur.Width, r.Width);
        if (minH <= 0 || minW <= 0) return false;

        if (current.Vertical)
        {
            // Vertical / rotated text advances along a column; keep glyphs stacked in reading direction.
            double overlapX = TextGlideGeometry.OverlapLen(cur.X, cur.Width, r.X, r.Width);
            double curCx = cur.X + cur.Width * 0.5;
            double gCx = r.X + r.Width * 0.5;
            bool aligned = overlapX >= minW * 0.4 || Math.Abs(curCx - gCx) <= maxW * 0.35;
            bool upward = AngleDifference(current.Angle, 270.0) < 45.0;
            double gap = upward ? cur.Y - TextGlideGeometry.Bottom(r) : r.Y - TextGlideGeometry.Bottom(cur);
            double gapLimit = Math.Max(medianHeight * 0.14, maxH * 0.14);
            bool close = gap >= -maxW * 0.35 && gap <= gapLimit;
            bool similarHeight = maxH / minH <= 1.8;
            return aligned && close && similarHeight;
        }

        double overlap = TextGlideGeometry.OverlapLen(cur.Y, cur.Height, r.Y, r.Height);
        double curCy = cur.Y + cur.Height * 0.5;
        double gCy = r.Y + r.Height * 0.5;
        bool sameLine = overlap >= minH * 0.5 || Math.Abs(curCy - gCy) <= maxH * 0.35;
        double xGap = r.X - TextGlideGeometry.Right(cur);
        double xGapLimit = Math.Max(medianHeight * 0.14, maxH * 0.14);
        bool closeEnough = xGap >= -maxH * 0.3 && xGap <= xGapLimit;
        bool similarSize = maxH / minH <= 1.8;
        bool forward = r.X >= cur.X - maxH * 0.1;
        return sameLine && closeEnough && similarSize && forward;
    }

    private static List<InternalRun> ExtractRuns(IReadOnlyList<PageChar> chars)
    {
        var glyphs = new List<Glyph>(chars.Count);
        var heights = new List<double>(chars.Count);
        for (int i = 0; i < chars.Count; i++)
        {
            char ch = chars[i].Char;
            if (ch == '\r' || ch == '\n' || char.IsWhiteSpace(ch)) continue;
            Rect r = chars[i].NormalizedRect;
            if (r.IsEmpty || !(r.Width > 0) || !(r.Height > 0)) continue;
            if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsNaN(r.Width) || double.IsNaN(r.Height)) continue;
            double angle = chars[i].AngleDegrees % 360.0;
            if (angle < 0) angle += 360.0;
            bool vertical = chars[i].Vertical;
            bool rotated = chars[i].Rotated && !vertical;
            glyphs.Add(new Glyph(ch, r, angle, vertical, rotated));
            if (!vertical && !rotated) heights.Add(r.Height);
        }
        if (glyphs.Count == 0) return new List<InternalRun>();

        double medianHeight = Median(heights, 0.016);
        var runs = new List<InternalRun>();
        InternalRun? current = null;
        var textBuilder = new StringBuilder();
        var rects = new List<Rect>();
        Rect currentRect = Rect.Empty;

        void Flush()
        {
            if (current is null || textBuilder.Length == 0) return;
            current.Text = textBuilder.ToString();
            current.Rtl = DetectRtl(current.Text);
            current.GlyphRects = rects.ToArray();
            current.Rect = currentRect;
            runs.Add(current);
            current = null;
            textBuilder.Clear();
            rects.Clear();
            currentRect = Rect.Empty;
        }

        foreach (var glyph in glyphs)
        {
            bool append = current is not null && CanAppendToRun(current, glyph, medianHeight);
            if (!append)
            {
                Flush();
                current = new InternalRun
                {
                    ItemIndex = runs.Count,
                    SourceOffset = 0,
                    Angle = glyph.Angle,
                    Vertical = glyph.Vertical,
                    Rotated = glyph.Rotated,
                    Rtl = false,
                    HasEOL = false,
                    Hanging = false,
                };
                currentRect = glyph.Rect;
                current.Rect = glyph.Rect;
            }
            else
            {
                currentRect = currentRect == Rect.Empty ? glyph.Rect : TextGlideGeometry.UnionRect(currentRect, glyph.Rect);
                current!.Rect = currentRect;
            }
            textBuilder.Append(glyph.Ch);
            rects.Add(glyph.Rect);
        }
        Flush();
        return runs;
    }

    /// <summary>
    /// PDFium does not report text direction; approximate PDF.js's bidi direction with the
    /// first strong directional character (Unicode paragraph rule P2/P3) using the same RTL
    /// ranges textglide recognizes.
    /// </summary>
    private static bool DetectRtl(string text)
    {
        foreach (char c in text)
        {
            if (!char.IsLetter(c)) continue;
            return (c >= '\u0590' && c <= '\u08FF') ||
                   (c >= '\uFB1D' && c <= '\uFDFF') ||
                   (c >= '\uFE70' && c <= '\uFEFC');
        }
        return false;
    }

    private static double Median(List<double> values, double fallback)
    {
        if (values.Count == 0) return fallback;
        var sorted = new List<double>(values);
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static void ClassifyBackgroundRuns(List<InternalRun> runs, double medianEm)
    {
        var normalHorizontal = runs.Where(r => !r.Vertical && !r.Rotated).ToList();
        var verticalNormal = runs.Where(r => r.Vertical && !r.Rotated).ToList();
        bool isVerticalBodyPage = verticalNormal.Count > normalHorizontal.Count * 1.5;
        Rect? bodyBox = normalHorizontal.Count > 0
            ? TextGlideGeometry.UnionRects(normalHorizontal.Select(r => r.Rect).ToList())
            : null;

        foreach (var run in runs)
        {
            if (SingleMathDelimRe.IsMatch(run.Text))
            {
                run.IsBackground = false;
                continue;
            }

            double maxDim = Math.Max(run.Rect.Width, run.Rect.Height);
            double em = run.Vertical ? run.Rect.Width : run.Rect.Height;

            if (run.Rotated && (maxDim > 0.34 || em > medianEm * 3.5))
            {
                int overlapsBodyCount = 0;
                foreach (var other in normalHorizontal)
                {
                    if (ReferenceEquals(other, run)) continue;
                    double ovX = TextGlideGeometry.Overlap1D(run.Rect.X, TextGlideGeometry.Right(run.Rect), other.Rect.X, TextGlideGeometry.Right(other.Rect));
                    double ovY = TextGlideGeometry.Overlap1D(run.Rect.Y, TextGlideGeometry.Bottom(run.Rect), other.Rect.Y, TextGlideGeometry.Bottom(other.Rect));
                    if (ovX > 0 && ovY > 0) overlapsBodyCount++;
                }
                if (maxDim > 0.42 || overlapsBodyCount >= 2)
                {
                    run.IsBackground = true;
                    continue;
                }
            }

            if (!run.Vertical && !run.Rotated && em > medianEm * 3.8 && run.Text.Trim().Length <= 24)
            {
                int overlapsBodyCount = 0;
                foreach (var other in normalHorizontal)
                {
                    if (ReferenceEquals(other, run) || other.Rect.Height > medianEm * 2) continue;
                    double ovX = TextGlideGeometry.Overlap1D(run.Rect.X, TextGlideGeometry.Right(run.Rect), other.Rect.X, TextGlideGeometry.Right(other.Rect));
                    double ovY = TextGlideGeometry.Overlap1D(run.Rect.Y, TextGlideGeometry.Bottom(run.Rect), other.Rect.Y, TextGlideGeometry.Bottom(other.Rect));
                    if (ovX > other.Rect.Width * 0.2 && ovY > other.Rect.Height * 0.3) overlapsBodyCount++;
                }
                if (overlapsBodyCount >= 2)
                {
                    run.IsBackground = true;
                    continue;
                }
            }

            if (!isVerticalBodyPage && run.Vertical && bodyBox is Rect box &&
                (TextGlideGeometry.Right(run.Rect) < box.X - medianEm * 0.5 ||
                 run.Rect.X > TextGlideGeometry.Right(box) + medianEm * 0.5))
            {
                run.IsBackground = true;
                continue;
            }

            run.IsBackground = false;
        }
    }

    private static double? FindHorizontalCut(IReadOnlyList<InternalRun> runs, double medianEm)
    {
        if (runs.Count < 2) return null;
        var intervals = runs.Select(r => (Start: r.Rect.Y, End: TextGlideGeometry.Bottom(r.Rect))).OrderBy(x => x.Start).ToList();
        var merged = new List<(double Start, double End)>();
        foreach (var (start, end) in intervals)
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, end));
            }
            else merged.Add((start, end));
        }
        if (merged.Count < 2) return null;

        double minGap = Math.Max(medianEm * 1.45, 0.014);
        double? bestCut = null;
        double bestGap = minGap;
        for (int i = 0; i < merged.Count - 1; i++)
        {
            double gap = merged[i + 1].Start - merged[i].End;
            if (gap > bestGap)
            {
                bestGap = gap;
                bestCut = (merged[i].End + merged[i + 1].Start) / 2;
            }
        }
        return bestCut;
    }

    private static double? FindColumnCut(IReadOnlyList<InternalRun> runs, double medianEm)
    {
        if (runs.Count < 6) return null;
        var bounds = TextGlideGeometry.UnionRects(runs.Select(r => r.Rect).ToList());
        if (bounds.Height < medianEm * 3.8 || bounds.Width < 0.42) return null;

        var intervals = runs.Select(r => (Start: r.Rect.X, End: TextGlideGeometry.Right(r.Rect))).OrderBy(x => x.Start).ToList();
        var merged = new List<(double Start, double End)>();
        foreach (var (start, end) in intervals)
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, end));
            }
            else merged.Add((start, end));
        }
        if (merged.Count < 2) return null;

        double minGutter = Math.Max(medianEm * 1.35, 0.016);
        double? bestCut = null;
        double bestScore = 0;

        for (int i = 0; i < merged.Count - 1; i++)
        {
            double gutterLeft = merged[i].End;
            double gutterRight = merged[i + 1].Start;
            double gap = gutterRight - gutterLeft;
            if (gap < minGutter) continue;

            double cutX = (gutterLeft + gutterRight) / 2;
            var leftRuns = runs.Where(r => TextGlideGeometry.Right(r.Rect) <= cutX).ToList();
            var rightRuns = runs.Where(r => r.Rect.X >= cutX).ToList();
            if (leftRuns.Count < 3 || rightRuns.Count < 3) continue;

            var leftBox = TextGlideGeometry.UnionRects(leftRuns.Select(r => r.Rect).ToList());
            var rightBox = TextGlideGeometry.UnionRects(rightRuns.Select(r => r.Rect).ToList());
            if (leftBox.Width < 0.16 || rightBox.Width < 0.16) continue;
            if (leftBox.Height < medianEm * 2.5 || rightBox.Height < medianEm * 2.5) continue;

            double yOverlap = TextGlideGeometry.Overlap1D(leftBox.Y, TextGlideGeometry.Bottom(leftBox), rightBox.Y, TextGlideGeometry.Bottom(rightBox));
            if (yOverlap < medianEm * 2.0) continue;

            double balance = Math.Min(leftBox.Width, rightBox.Width) / Math.Max(leftBox.Width, rightBox.Width);
            double score = gap * (0.5 + balance);
            if (score > bestScore)
            {
                bestScore = score;
                bestCut = cutX;
            }
        }
        return bestCut;
    }

    private static List<(Rect Box, List<InternalRun> Runs)> BuildProvisionalLines(IReadOnlyList<InternalRun> runs, double medianEm)
    {
        var sorted = runs.OrderBy(r => r.Rect.Y).ThenBy(r => r.Rect.X).ToList();
        var lines = new List<(double Y0, double Y1, List<InternalRun> Runs)>();

        foreach (var run in sorted)
        {
            double y0 = run.Rect.Y;
            double y1 = TextGlideGeometry.Bottom(run.Rect);
            double mid = (y0 + y1) / 2;
            int matched = -1;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                var l = lines[i];
                if (y0 > l.Y1 + medianEm * 0.5) break;
                double ov = TextGlideGeometry.Overlap1D(l.Y0, l.Y1, y0, y1);
                double minH = Math.Min(y1 - y0, l.Y1 - l.Y0);
                if (ov >= minH * 0.45 || Math.Abs(mid - (l.Y0 + l.Y1) / 2) <= medianEm * 0.35)
                {
                    matched = i;
                    break;
                }
            }
            if (matched >= 0)
            {
                var l = lines[matched];
                l.Runs.Add(run);
                if (y1 - y0 <= medianEm * 2)
                {
                    l.Y0 = Math.Min(l.Y0, y0);
                    l.Y1 = Math.Max(l.Y1, y1);
                }
                lines[matched] = l;
            }
            else
            {
                lines.Add((y0, y1, new List<InternalRun> { run }));
            }
        }

        return lines.Select(l => (TextGlideGeometry.UnionRects(l.Runs.Select(r => r.Rect).ToList()), l.Runs)).ToList();
    }

    private static bool LineSpansAcross(IReadOnlyList<InternalRun> lineRuns, double cutX, double medianEm)
    {
        if (lineRuns.Count == 0) return false;
        var sortedX = lineRuns.OrderBy(r => r.Rect.X).ToList();
        double maxIntraLineGap = Math.Max(medianEm * 1.4, 0.016);
        double curLeft = sortedX[0].Rect.X;
        double curRight = TextGlideGeometry.Right(sortedX[0].Rect);
        for (int i = 1; i < sortedX.Count; i++)
        {
            var r = sortedX[i].Rect;
            if (r.X - curRight <= maxIntraLineGap)
            {
                curRight = Math.Max(curRight, TextGlideGeometry.Right(r));
            }
            else
            {
                if (curLeft < cutX && curRight > cutX) return true;
                curLeft = r.X;
                curRight = TextGlideGeometry.Right(r);
            }
        }
        return curLeft < cutX && curRight > cutX;
    }

    private static List<List<InternalRun>> XyCutPartition(List<InternalRun> runs, double medianEm, int depth = 0)
    {
        if (runs.Count <= 1 || depth > 8) return runs.Count > 0 ? new List<List<InternalRun>> { runs } : new List<List<InternalRun>>();

        double? directColCut = FindColumnCut(runs, medianEm);
        if (directColCut is double colCut)
        {
            var left = runs.Where(r => TextGlideGeometry.Right(r.Rect) <= colCut).ToList();
            var rightSide = runs.Where(r => r.Rect.X >= colCut).ToList();
            if (left.Count > 0 && rightSide.Count > 0 && left.Count + rightSide.Count == runs.Count)
            {
                var result = XyCutPartition(left, medianEm, depth + 1);
                result.AddRange(XyCutPartition(rightSide, medianEm, depth + 1));
                return result;
            }
        }

        var regionBox = TextGlideGeometry.UnionRects(runs.Select(r => r.Rect).ToList());
        var provLines = BuildProvisionalLines(runs, medianEm);
        double approxCenter = regionBox.X + regionBox.Width / 2;

        var nonSpanningRuns = new List<InternalRun>();
        foreach (var pl in provLines)
        {
            if (!LineSpansAcross(pl.Runs, approxCenter, medianEm))
                nonSpanningRuns.AddRange(pl.Runs);
        }

        double? latentColCut = FindColumnCut(nonSpanningRuns, medianEm);
        if (latentColCut is double latentCut)
        {
            var spanningLines = provLines.Where(pl => LineSpansAcross(pl.Runs, latentCut, medianEm)).ToList();
            if (spanningLines.Count > 0 && spanningLines.Count < provLines.Count)
            {
                var spanBands = new List<(double Top, double Bottom)>();
                foreach (var sl in spanningLines.OrderBy(s => s.Box.Y))
                {
                    if (spanBands.Count > 0 && sl.Box.Y <= spanBands[^1].Bottom + medianEm * 0.9)
                    {
                        var last = spanBands[^1];
                        spanBands[^1] = (last.Top, Math.Max(last.Bottom, TextGlideGeometry.Bottom(sl.Box)));
                    }
                    else spanBands.Add((sl.Box.Y, TextGlideGeometry.Bottom(sl.Box)));
                }

                var zones = new List<List<InternalRun>>();
                double cursorY = double.NegativeInfinity;
                foreach (var (bandTop, bandBottom) in spanBands)
                {
                    var before = runs.Where(r =>
                    {
                        double cy = r.Rect.Y + r.Rect.Height / 2;
                        return cy >= cursorY && cy < bandTop;
                    }).ToList();
                    if (before.Count > 0) zones.Add(before);

                    var inside = runs.Where(r =>
                    {
                        double cy = r.Rect.Y + r.Rect.Height / 2;
                        return cy >= bandTop && cy <= bandBottom;
                    }).ToList();
                    if (inside.Count > 0) zones.Add(inside);
                    cursorY = bandBottom + 1e-6;
                }
                var after = runs.Where(r => r.Rect.Y + r.Rect.Height / 2 >= cursorY).ToList();
                if (after.Count > 0) zones.Add(after);

                if (zones.Count > 1)
                {
                    var result = new List<List<InternalRun>>();
                    foreach (var zone in zones) result.AddRange(XyCutPartition(zone, medianEm, depth + 1));
                    return result;
                }
            }
        }

        double? horizontalCut = FindHorizontalCut(runs, medianEm);
        if (horizontalCut is double hCut)
        {
            var top = runs.Where(r => r.Rect.Y + r.Rect.Height / 2 < hCut).ToList();
            var bottom = runs.Where(r => r.Rect.Y + r.Rect.Height / 2 >= hCut).ToList();
            if (top.Count > 0 && bottom.Count > 0)
            {
                bool topHasCol = FindColumnCut(top, medianEm) != null;
                bool bottomHasCol = FindColumnCut(bottom, medianEm) != null;
                if (topHasCol || bottomHasCol || depth < 2)
                {
                    var result = XyCutPartition(top, medianEm, depth + 1);
                    result.AddRange(XyCutPartition(bottom, medianEm, depth + 1));
                    return result;
                }
            }
        }

        return new List<List<InternalRun>> { runs };
    }

    private static List<List<InternalRun>> ClusterBlockLines(List<InternalRun> blockRuns, double medianEm, bool vertical)
    {
        var result = new List<List<InternalRun>>();
        if (blockRuns.Count == 0) return result;

        double CrossSize(InternalRun r) => vertical ? r.Rect.Width : r.Rect.Height;
        bool IsTall(InternalRun r) => r.Hanging || CrossSize(r) > medianEm * 2.1;
        var normalRuns = blockRuns.Where(r => !IsTall(r)).ToList();
        var tallRuns = blockRuns.Where(IsTall).ToList();

        var primary = normalRuns.Count > 0 ? normalRuns : blockRuns;
        var deferred = normalRuns.Count > 0 ? tallRuns : new List<InternalRun>();

        var sorted = primary
            .OrderBy(r => vertical ? r.Rect.X : r.Rect.Y)
            .ThenBy(r => vertical ? r.Rect.Y : r.Rect.X)
            .ToList();

        var clusters = new List<LineCluster>();

        foreach (var run in sorted)
        {
            double cStart = vertical ? run.Rect.X : run.Rect.Y;
            double cEnd = vertical ? TextGlideGeometry.Right(run.Rect) : TextGlideGeometry.Bottom(run.Rect);
            double cSize = Math.Max(1e-5, cEnd - cStart);
            double cMid = (cStart + cEnd) / 2;

            LineCluster? bestCluster = null;
            double bestOverlap = 0;

            for (int idx = clusters.Count - 1; idx >= 0; idx--)
            {
                var cluster = clusters[idx];
                if (cStart > cluster.CrossEnd + medianEm * 1.2) break;

                double ov = TextGlideGeometry.Overlap1D(cluster.CrossStart, cluster.CrossEnd, cStart, cEnd);
                double minSize = Math.Min(cSize, cluster.CrossEnd - cluster.CrossStart);
                double ratio = ov / Math.Max(1e-5, minSize);
                double clusterMid = (cluster.CrossStart + cluster.CrossEnd) / 2;
                double centerDelta = Math.Abs(cMid - clusterMid);

                bool sameLine = ratio >= 0.42 || centerDelta <= Math.Max(medianEm * 0.32, cluster.AnchorHeight * 0.35);

                bool isSmallScript =
                    cSize < medianEm * 0.85 && (vertical ? run.Rect.Height : run.Rect.Width) < medianEm * 4.5;
                bool isAttachedScript = false;
                if (!sameLine && isSmallScript && centerDelta <= Math.Max(medianEm * 0.85, cluster.AnchorHeight * 0.88))
                {
                    double inlineStart = vertical ? run.Rect.Y : run.Rect.X;
                    double inlineEnd = vertical ? TextGlideGeometry.Bottom(run.Rect) : TextGlideGeometry.Right(run.Rect);
                    isAttachedScript = cluster.Runs.Any(existing =>
                    {
                        double eStart = vertical ? existing.Rect.Y : existing.Rect.X;
                        double eEnd = vertical ? TextGlideGeometry.Bottom(existing.Rect) : TextGlideGeometry.Right(existing.Rect);
                        return Math.Max(Math.Max(eStart - inlineEnd, inlineStart - eEnd), 0) <= medianEm * 0.75;
                    });
                }

                if ((sameLine || isAttachedScript) && ov + (sameLine ? 1 : 0) > bestOverlap)
                {
                    bestOverlap = ov + (sameLine ? 1 : 0);
                    bestCluster = cluster;
                }
            }

            if (bestCluster is not null)
            {
                bestCluster.Runs.Add(run);
                if (cSize <= medianEm * 1.8)
                {
                    bestCluster.CrossStart = Math.Min(bestCluster.CrossStart, cStart);
                    bestCluster.CrossEnd = Math.Max(bestCluster.CrossEnd, cEnd);
                }
            }
            else
            {
                clusters.Add(new LineCluster
                {
                    Runs = new List<InternalRun> { run },
                    CrossStart = cStart,
                    CrossEnd = cEnd,
                    AnchorHeight = Math.Min(cSize, medianEm * 1.8),
                });
            }
        }

        var centerlines = deferred.Count > 0 ? new List<double>() : null;
        if (centerlines is not null)
        {
            foreach (var cluster in clusters)
            {
                var full = cluster.Runs.Where(r => CrossSize(r) >= medianEm * 0.85).ToList();
                var source = full.Count > 0 ? full : cluster.Runs;
                centerlines.Add(Median(source.Select(r => (vertical ? r.Rect.X : r.Rect.Y) + CrossSize(r) / 2).ToList(), 0));
            }
        }

        foreach (var tall in deferred)
        {
            double cStart = vertical ? tall.Rect.X : tall.Rect.Y;
            double cEnd = vertical ? TextGlideGeometry.Right(tall.Rect) : TextGlideGeometry.Bottom(tall.Rect);
            double cMid = (cStart + cEnd) / 2;
            LineCluster? best = null;
            double bestDist = double.PositiveInfinity;

            for (int i = 0; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                if (TextGlideGeometry.Overlap1D(cluster.CrossStart, cluster.CrossEnd, cStart, cEnd) <= 0) continue;
                double dist = Math.Abs(centerlines![i] - cMid);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = cluster;
                }
            }

            if (best is not null) best.Runs.Add(tall);
            else
            {
                clusters.Add(new LineCluster
                {
                    Runs = new List<InternalRun> { tall },
                    CrossStart = cStart,
                    CrossEnd = cEnd,
                    AnchorHeight = medianEm,
                });
                centerlines?.Add(cMid);
            }
        }

        clusters.Sort((a, b) => a.CrossStart.CompareTo(b.CrossStart));
        foreach (var cluster in clusters)
        {
            bool rtlMajority = cluster.Runs.Count(r => r.Rtl) > cluster.Runs.Count / 2.0;
            bool is270 = vertical && cluster.Runs.Count(r => (int)Math.Round(r.Angle / 90.0) % 4 == 3) > cluster.Runs.Count / 2.0;
            cluster.Runs.Sort((a, b) =>
            {
                if (vertical)
                {
                    int primaryCmp = is270 ? b.Rect.Y.CompareTo(a.Rect.Y) : a.Rect.Y.CompareTo(b.Rect.Y);
                    return primaryCmp != 0 ? primaryCmp : a.Rect.X.CompareTo(b.Rect.X);
                }
                int mainCmp = rtlMajority ? b.Rect.X.CompareTo(a.Rect.X) : a.Rect.X.CompareTo(b.Rect.X);
                return mainCmp != 0 ? mainCmp : a.Rect.Y.CompareTo(b.Rect.Y);
            });
            result.Add(cluster.Runs);
        }
        return result;
    }

    private sealed class LineCluster
    {
        public List<InternalRun> Runs = new();
        public double CrossStart;
        public double CrossEnd;
        public double AnchorHeight;
    }
}
