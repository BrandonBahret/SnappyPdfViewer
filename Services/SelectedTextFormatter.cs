using System.Text;
using System.Windows;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Rebuilds selected PDF text in visual reading order. Beyond joining characters and detecting
/// word gaps, it recognizes superscript/subscript glyph runs from their size and vertical offset
/// relative to the line's body text and linearizes them as <c>^{...}</c> / <c>_{...}</c>. This keeps
/// mathematical expressions such as <c>∑_{i} i p_{i}</c> meaningful when copied or sent to the chat
/// model instead of flattening them into ambiguous strings like "P i i pi".
/// </summary>
public static class SelectedTextFormatter
{
    private const double ScriptHeightRatio = 0.82;
    private const double MinScriptHeightRatio = 0.28;
    private const double ScriptVerticalShiftRatio = 0.14;
    private const double WordGapRatio = 0.22;

    private enum ScriptKind
    {
        None,
        Superscript,
        Subscript
    }

    private readonly record struct TextLine(int FirstIndex, int LastIndex, Rect Bounds);
    private readonly record struct LineMetrics(double BodyHeight, double Baseline);

    public static string Format(IReadOnlyList<PageChar> chars, int start, int end)
    {
        if (chars.Count == 0) return string.Empty;
        start = Math.Clamp(start, 0, chars.Count - 1);
        end = Math.Clamp(end, 0, chars.Count - 1);
        if (start > end) return string.Empty;

        var lines = BuildTextLines(chars, start, end);
        var metrics = new LineMetrics[lines.Count];
        for (int i = 0; i < lines.Count; i++)
            metrics[i] = ComputeLineMetrics(chars, lines[i]);

        var sb = new StringBuilder(end - start + 16);
        int nextLine = 0;
        int currentLine = -1;
        bool pendingSpace = false;
        ScriptKind script = ScriptKind.None;
        Rect? previousInk = null;

        void TrimTrailingWhitespace()
        {
            while (sb.Length > 0 && (sb[^1] == ' ' || sb[^1] == '\t')) sb.Length--;
        }

        void CloseScript()
        {
            if (script == ScriptKind.None) return;
            sb.Append('}');
            script = ScriptKind.None;
        }

        void BreakLine()
        {
            CloseScript();
            pendingSpace = false;
            TrimTrailingWhitespace();
            if (sb.Length > 0 && sb[^1] != '\n') sb.Append('\n');
            previousInk = null;
        }

        for (int i = start; i <= end; i++)
        {
            var c = chars[i];

            // PDFium inserts generated CR/LF characters between spans within the same visual
            // line (common inside formulas, where a large operator, its script and the next
            // base glyph are separate text runs). Real line breaks are derived from glyph
            // geometry below, so these synthetic control characters must be ignored.
            if (c.Char == '\r' || c.Char == '\n') continue;

            // A visual line starts at its first inked glyph; PDFium's generated
            // spaces/newlines carry zero-area boxes and must not define line bounds.
            if (nextLine < lines.Count && i == lines[nextLine].FirstIndex)
            {
                if (currentLine >= 0) BreakLine();
                currentLine = nextLine;
                nextLine++;
            }

            Rect r = c.NormalizedRect;
            bool hasInk = !r.IsEmpty && r.Width > 0 && r.Height > 0;
            if (!hasInk)
            {
                if (char.IsWhiteSpace(c.Char) &&
                    sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\t' && sb[^1] != '\n')
                {
                    pendingSpace = true;
                }
                continue;
            }

            LineMetrics line = currentLine >= 0 ? metrics[currentLine] : default;
            ScriptKind kind = ClassifyScript(r, line);
            if (kind != ScriptKind.None)
            {
                if (pendingSpace)
                {
                    pendingSpace = false;
                    if (sb.Length > 0 && sb[^1] != '{' && sb[^1] != ' ' && sb[^1] != '\n')
                        sb.Append(' ');
                }
                if (script != kind)
                {
                    CloseScript();
                    sb.Append(kind == ScriptKind.Superscript ? '^' : '_');
                    sb.Append('{');
                    script = kind;
                }

                sb.Append(c.Char);
                previousInk = r;
                continue;
            }

            CloseScript();

            if (pendingSpace)
            {
                pendingSpace = false;
                if (!IsClosingOrAttachingPunctuation(c.Char) &&
                    sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                {
                    sb.Append(' ');
                }
            }

            if (previousInk is Rect prev)
            {
                double lineHeight = line.BodyHeight > 0
                    ? line.BodyHeight
                    : Math.Max(0.006, Math.Max(prev.Height, r.Height));
                double gap = r.Left - prev.Right;
                if (gap > lineHeight * WordGapRatio &&
                    c.Char != ' ' &&
                    !IsClosingOrAttachingPunctuation(c.Char) &&
                    sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                {
                    sb.Append(' ');
                }
            }

            sb.Append(c.Char);
            previousInk = r;
        }

        CloseScript();
        TrimTrailingWhitespace();
        while (sb.Length > 0 && sb[^1] == '\n') sb.Length--;
        return sb.ToString();
    }

    private static ScriptKind ClassifyScript(Rect r, LineMetrics line)
    {
        if (line.BodyHeight <= 0 || line.Baseline <= 0) return ScriptKind.None;
        double ratio = r.Height / line.BodyHeight;
        if (ratio >= ScriptHeightRatio || ratio < MinScriptHeightRatio) return ScriptKind.None;

        double center = r.Top + r.Height * 0.5;
        double bodyCenter = line.Baseline - line.BodyHeight * 0.5;
        double shift = (center - bodyCenter) / line.BodyHeight;
        if (shift <= -ScriptVerticalShiftRatio) return ScriptKind.Superscript;
        if (shift >= ScriptVerticalShiftRatio) return ScriptKind.Subscript;
        return ScriptKind.None;
    }

    private static LineMetrics ComputeLineMetrics(IReadOnlyList<PageChar> chars, TextLine line)
    {
        var heights = new List<double>();
        var bottoms = new List<(double Height, double Bottom)>();
        for (int i = line.FirstIndex; i <= line.LastIndex && i < chars.Count; i++)
        {
            var c = chars[i];
            if (c.Char == '\r' || c.Char == '\n') continue;
            Rect r = c.NormalizedRect;
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;
            heights.Add(r.Height);
            bottoms.Add((r.Height, r.Bottom));
        }

        if (heights.Count == 0) return default;

        // The upper 70th percentile approximates the body font size while ignoring small scripts.
        heights.Sort();
        double bodyHeight = heights[(int)Math.Floor((heights.Count - 1) * 0.70)];
        if (bodyHeight <= 0) return default;

        // Body glyphs share a baseline; scripts sit above or below it.
        var bodyBottoms = new List<double>(bottoms.Count);
        foreach (var (height, bottom) in bottoms)
        {
            if (height >= bodyHeight * ScriptHeightRatio)
                bodyBottoms.Add(bottom);
        }
        if (bodyBottoms.Count == 0)
        {
            foreach (var (_, bottom) in bottoms) bodyBottoms.Add(bottom);
        }
        bodyBottoms.Sort();
        double baseline = bodyBottoms[bodyBottoms.Count / 2];
        return new LineMetrics(bodyHeight, baseline);
    }

    private static bool IsClosingOrAttachingPunctuation(char c) =>
        c is ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '%';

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
            if (c.Char == '\r' || c.Char == '\n') continue;

            Rect r = c.NormalizedRect;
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
}
