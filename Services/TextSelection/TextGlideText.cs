using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Port of textglide's clean-text reconstruction: run-slice traversal, ligature/diacritic
/// normalization, dehyphenation and paragraph joining across pages.
/// </summary>
public static class TextGlideText
{
    private static readonly Dictionary<char, string> LigatureMap = new()
    {
        ['\uFB00'] = "ff",
        ['\uFB01'] = "fi",
        ['\uFB02'] = "fl",
        ['\uFB03'] = "ffi",
        ['\uFB04'] = "ffl",
        ['\uFB05'] = "st",
        ['\uFB06'] = "st",
    };

    private static readonly Dictionary<char, char> SpacingToCombining = new()
    {
        ['\u02C7'] = '\u030C',
        ['\u00B4'] = '\u0301',
        ['\u02DA'] = '\u030A',
        ['\u00A8'] = '\u0308',
        ['\u02C6'] = '\u0302',
        ['\u02DC'] = '\u0303',
        ['\u0060'] = '\u0300',
        ['\u00AF'] = '\u0304',
    };

    private static readonly Dictionary<char, char> DotlessBase = new()
    {
        ['\u0131'] = 'i',
        ['\u0237'] = 'j',
    };

    private static readonly HashSet<char> AcuteBases = new("AEIOUYaeiouyCcLlNnRrSsZz\u0131");

    private static readonly Regex EnglishApostropheRe = new(
        "([A-Za-z])\u00B4([stmd]|re|ve|ll)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SplitAccentBeforeRe = new(
        "([\u02C7\u00B4\u02DA\u00A8\u02C6\u02DC\u00AF])([A-Za-z\u0131\u0237])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SplitAccentAfterRe = new(
        "([A-Za-z\u0131\u0237])([\u02C7\u00B4\u02DA\u00A8\u02C6\u02DC\u00AF])(?![A-Za-z\u0131\u0237])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LowerLetterRe = new(@"\p{Ll}", RegexOptions.Compiled);
    private static readonly Regex LeadingSpaceTabRe = new(@"^[ \t]+", RegexOptions.Compiled);
    private static readonly Regex StartsWhitespaceRe = new(@"^\s", RegexOptions.Compiled);
    private static readonly Regex ClosingPunctStartRe = new(@"^[,.;:!?)\]}]", RegexOptions.Compiled);
    private static readonly Regex WordCharRe = new(@"[\p{L}\p{N}_]", RegexOptions.Compiled);
    private static readonly Regex WordRunRe = new(@"[\p{L}\p{N}_]+", RegexOptions.Compiled);
    private static readonly Regex MidLetterPunctRe = new(@"[\p{L}][,;:][\p{L}]", RegexOptions.Compiled);
    private static readonly Regex TrailingWsBeforeNewlineRe = new(@"[ \t]+\n", RegexOptions.Compiled);
    private static readonly Regex TripleNewlineRe = new(@"\n{3,}", RegexOptions.Compiled);

    private static readonly HashSet<char> HyphenChars = new() { '-', '\u00AD', '\u2010' };
    private static readonly HashSet<char> SentenceEndChars = new() { '.', '!', '?', ':', '"', '\'', ')', ']' };
    private static readonly HashSet<char> BreakPunctChars = new() { ',', ';', ':', '!', '?', ')', ']', '}' };

    public static bool IsBreakPunctuation(char c) => BreakPunctChars.Contains(c);
    public static bool IsSentenceEnd(char c) => SentenceEndChars.Contains(c);
    public static bool IsLowerLetter(char c) => LowerLetterRe.IsMatch(c.ToString());
    public static bool IsWordChar(char c) => WordCharRe.IsMatch(c.ToString());

    public static int[] GraphemeOffsets(string text)
    {
        if (string.IsNullOrEmpty(text)) return new[] { 0 };
        int[] starts = StringInfo.ParseCombiningCharacters(text);
        var offsets = new int[starts.Length + 1];
        Array.Copy(starts, offsets, starts.Length);
        offsets[starts.Length] = text.Length;
        return offsets;
    }

    public static string NormalizePdfText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (LigatureMap.TryGetValue(ch, out var replacement)) sb.Append(replacement);
            else sb.Append(ch);
        }
        string output = sb.ToString();

        output = EnglishApostropheRe.Replace(output, m => m.Groups[1].Value + "'" + m.Groups[2].Value);

        output = SplitAccentBeforeRe.Replace(output, m =>
        {
            char mark = m.Groups[1].Value[0];
            char baseChar = m.Groups[2].Value[0];
            if (mark == '\u00B4' && !AcuteBases.Contains(baseChar)) return m.Value;
            if (!SpacingToCombining.TryGetValue(mark, out char comb)) return m.Value;
            char cleanBase = DotlessBase.TryGetValue(baseChar, out char mapped) ? mapped : baseChar;
            return (cleanBase.ToString() + comb).Normalize(NormalizationForm.FormC);
        });

        output = SplitAccentAfterRe.Replace(output, m =>
        {
            char baseChar = m.Groups[1].Value[0];
            char mark = m.Groups[2].Value[0];
            if (mark == '\u00B4' && !AcuteBases.Contains(baseChar)) return m.Value;
            if (!SpacingToCombining.TryGetValue(mark, out char comb)) return m.Value;
            char cleanBase = DotlessBase.TryGetValue(baseChar, out char mapped) ? mapped : baseChar;
            return (cleanBase.ToString() + comb).Normalize(NormalizationForm.FormC);
        });

        return output.Normalize(NormalizationForm.FormC);
    }

    public static void ForEachRunSlice(
        PageLayout layout,
        int startRunIndex,
        int startOffset,
        int endRunIndex,
        int endOffset,
        Action<LayoutRun, int, int> fn,
        bool includeBackground = false)
    {
        if (startRunIndex > endRunIndex || (startRunIndex == endRunIndex && startOffset >= endOffset))
            return;

        for (int i = startRunIndex; i <= endRunIndex; i++)
        {
            if (i < 0 || i >= layout.Runs.Length) continue;
            var run = layout.Runs[i];
            if (run is null) continue;
            if (run.IsBackground && !includeBackground && i != startRunIndex && i != endRunIndex) continue;
            if (run.IsBackground && !includeBackground && startRunIndex != endRunIndex) continue;

            int from = i == startRunIndex ? TextGlideGeometry.Clamp(startOffset, 0, run.Text.Length) : 0;
            int to = i == endRunIndex ? TextGlideGeometry.Clamp(endOffset, from, run.Text.Length) : run.Text.Length;
            if (to <= from) continue;
            fn(run, from, to);
        }
    }

    public static (string Text, string RawText) ExtractSliceText(
        PageLayout layout,
        int startRunIndex,
        int startOffset,
        int endRunIndex,
        int endOffset,
        bool dehyphenate = true,
        bool normalizeUnicode = true)
    {
        if (startRunIndex > endRunIndex || (startRunIndex == endRunIndex && startOffset >= endOffset))
            return (string.Empty, string.Empty);

        var rawParts = new List<string>();
        string clean = string.Empty;
        LayoutRun? prevRun = null;

        ForEachRunSlice(layout, startRunIndex, startOffset, endRunIndex, endOffset, (run, from, to) =>
        {
            string part = run.Text.Substring(from, to - from);
            rawParts.Add(part);
            if (run.HasEOL && run.RunIndex < endRunIndex) rawParts.Add("\n");
            if (part.Length == 0) return;

            if (prevRun is not null)
            {
                bool sameBlock = prevRun.BlockId == run.BlockId;
                bool sameParagraph = prevRun.ParagraphId == run.ParagraphId;
                bool sameLine = prevRun.LineId == run.LineId;

                if (!sameBlock)
                {
                    var prevBlock = prevRun.BlockId >= 0 && prevRun.BlockId < layout.Blocks.Length ? layout.Blocks[prevRun.BlockId] : null;
                    var nextBlock = run.BlockId >= 0 && run.BlockId < layout.Blocks.Length ? layout.Blocks[run.BlockId] : null;
                    string trimmedPart = LeadingSpaceTabRe.Replace(part, string.Empty);
                    bool isColumnContinuation =
                        prevBlock is not null && nextBlock is not null &&
                        nextBlock.Rect.X > prevBlock.Rect.X + prevBlock.Rect.Width * 0.6 &&
                        Math.Min(TextGlideGeometry.Bottom(prevBlock.Rect), TextGlideGeometry.Bottom(nextBlock.Rect)) >
                        Math.Max(prevBlock.Rect.Y, nextBlock.Rect.Y);

                    var nextLine = run.LineId >= 0 && run.LineId < layout.Lines.Length ? layout.Lines[run.LineId] : null;
                    bool nextIndented = nextBlock is not null && nextLine is not null &&
                                        nextLine.Rect.X - nextBlock.Rect.X >= layout.MedianEm * 0.9;

                    if (isColumnContinuation && !nextIndented && !EndsWithSentencePunct(clean.TrimEnd()))
                    {
                        if (dehyphenate && EndsWithLowerHyphen(clean) && StartsWithLower(trimmedPart))
                        {
                            clean = clean.Substring(0, clean.Length - 1) + trimmedPart;
                        }
                        else
                        {
                            if (clean.Length > 0 && !EndsWithWhitespace(clean) && !StartsWhitespaceRe.IsMatch(trimmedPart))
                                clean += " ";
                            clean += trimmedPart;
                        }
                        prevRun = run;
                        return;
                    }

                    clean = clean.TrimEnd();
                    if (clean.Length > 0 && !clean.EndsWith("\n", StringComparison.Ordinal)) clean += "\n\n";
                    clean += trimmedPart;
                    prevRun = run;
                    return;
                }

                if (!sameParagraph)
                {
                    string trimmedPart = LeadingSpaceTabRe.Replace(part, string.Empty);
                    clean = clean.TrimEnd();
                    if (clean.Length > 0 && !clean.EndsWith("\n", StringComparison.Ordinal)) clean += "\n\n";
                    clean += trimmedPart;
                    prevRun = run;
                    return;
                }

                if (!sameLine)
                {
                    string trimmedPart = LeadingSpaceTabRe.Replace(part, string.Empty);
                    if (dehyphenate && EndsWithLowerHyphen(clean) && StartsWithLower(trimmedPart))
                    {
                        clean = clean.Substring(0, clean.Length - 1) + trimmedPart;
                    }
                    else
                    {
                        if (clean.Length > 0 && !EndsWithWhitespace(clean) && !StartsWhitespaceRe.IsMatch(trimmedPart))
                            clean += " ";
                        clean += trimmedPart;
                    }
                    prevRun = run;
                    return;
                }

                if (run.SpaceBefore &&
                    !EndsWithWhitespace(clean) &&
                    !StartsWhitespaceRe.IsMatch(part) &&
                    !ClosingPunctStartRe.IsMatch(part) &&
                    !(clean.Length > 0 && "([{".IndexOf(clean[clean.Length - 1]) >= 0))
                {
                    clean += " ";
                }
            }

            clean += part;
            prevRun = run;
        }, includeBackground: startRunIndex == endRunIndex);

        string normalized = normalizeUnicode ? NormalizePdfText(clean) : clean;
        string text = TrailingWsBeforeNewlineRe.Replace(normalized, "\n");
        text = TripleNewlineRe.Replace(text, "\n\n").Trim();
        return (text, string.Concat(rawParts));
    }

    public static string JoinMultiPageText(IEnumerable<string> pageTexts, bool dehyphenate = true)
    {
        string result = string.Empty;
        foreach (string raw in pageTexts)
        {
            string piece = raw.Trim();
            if (piece.Length == 0) continue;
            if (result.Length == 0)
            {
                result = piece;
                continue;
            }
            if (dehyphenate && EndsWithLowerHyphen(result) && StartsWithLower(piece))
            {
                result = result.Substring(0, result.Length - 1) + piece;
            }
            else if (EndsWithSentencePunct(result))
            {
                result += "\n\n" + piece;
            }
            else
            {
                result += " " + piece;
            }
        }
        return result;
    }

    internal static bool EndsWithLowerHyphen(string text)
    {
        if (text.Length < 2) return false;
        return HyphenChars.Contains(text[text.Length - 1]) && LowerLetterRe.IsMatch(text[text.Length - 2].ToString());
    }

    internal static bool StartsWithLower(string text) =>
        text.Length > 0 && LowerLetterRe.IsMatch(text[0].ToString());

    internal static bool EndsWithWhitespace(string text)
    {
        if (text.Length == 0) return false;
        char c = text[text.Length - 1];
        return c == 32 || c == 9 || c == 10 || c == 13 || c == 160;
    }

    internal static bool EndsWithSentencePunct(string text) =>
        text.Length > 0 && SentenceEndChars.Contains(text[text.Length - 1]);

    public static bool TryMatchWordAt(string text, int index, out int start, out int end)
    {
        start = index;
        end = index;
        if (index < 0 || index >= text.Length) return false;
        Match match = WordRunRe.Match(text, index);
        if (match.Success && match.Index == index)
        {
            start = match.Index;
            end = match.Index + match.Length;
            return true;
        }
        // Look for the word run starting before this index and covering it.
        foreach (Match m in WordRunRe.Matches(text))
        {
            if (index >= m.Index && index < m.Index + m.Length)
            {
                start = m.Index;
                end = m.Index + m.Length;
                return true;
            }
            if (m.Index > index) break;
        }
        return false;
    }

    public static bool ContainsMidLetterPunctuation(string text) => MidLetterPunctRe.IsMatch(text);
}
