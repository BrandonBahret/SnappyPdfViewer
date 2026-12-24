using System.Windows;
using System.Windows.Input;

namespace SnappyPdfViewer.Services;

public enum ExtendKeyKind
{
    None,
    Caret,
    DocumentEdge
}

public readonly record struct ExtendKeyResult(
    ExtendKeyKind Kind,
    DocCaret Focus,
    double? GoalX,
    bool EdgeIsEnd)
{
    public static ExtendKeyResult None => new(ExtendKeyKind.None, default, null, false);
}

/// <summary>
/// Port of textglide's Shift+key caret extension: grapheme/word stepping, sticky-column line
/// stepping, Home/End line edges and Ctrl+Home/End document edges across pages.
/// </summary>
public static class TextGlideKeyboard
{
    public static ExtendKeyResult ResolveExtendKey(
        Key key,
        bool altKey,
        bool ctrlKey,
        bool metaKey,
        DocCaret focus,
        double? goalX,
        Func<int, PageLayout?> getLayout,
        int pageCount,
        bool isMac = false)
    {
        if (metaKey && !isMac) return ExtendKeyResult.None;

        ExtendKeyResult At(DocCaret? caret) =>
            caret is DocCaret c ? new ExtendKeyResult(ExtendKeyKind.Caret, c, null, false) : ExtendKeyResult.None;

        ExtendKeyResult LineEdge(bool end)
        {
            var layout = getLayout(focus.Page);
            if (layout is null) return ExtendKeyResult.None;
            var range = TextGlideCaret.ExpandCaretToLine(layout, focus);
            return At(end ? range.End : range.Start);
        }

        DocCaret? StepInline(int delta, bool byWord)
        {
            var layout = getLayout(focus.Page);
            if (layout is null) return null;
            var local = byWord
                ? TextGlideCaret.StepCaretByWord(layout, focus, delta)
                : TextGlideCaret.StepCaretByGrapheme(layout, focus, delta);
            if (local is not null) return local;

            var next = AdjacentPage(getLayout, pageCount, focus.Page, delta);
            if (next is null)
            {
                return delta > 0
                    ? TextGlideCaret.PageEndCaret(layout) ?? focus
                    : TextGlideCaret.PageStartCaret(layout) ?? focus;
            }
            var entry = delta > 0
                ? TextGlideCaret.PageStartCaret(next)
                : TextGlideCaret.PageEndCaret(next);
            if (entry is null) return null;
            return byWord ? TextGlideCaret.StepCaretByWord(next, entry.Value, delta) ?? entry : entry;
        }

        ExtendKeyResult StepLine(int delta)
        {
            var layout = getLayout(focus.Page);
            if (layout is null) return ExtendKeyResult.None;

            bool vertical = false;
            if (focus.RunIndex >= 0 && focus.RunIndex < layout.Runs.Length)
            {
                int lineId = layout.Runs[focus.RunIndex].LineId;
                if (lineId >= 0 && lineId < layout.Lines.Length)
                    vertical = layout.Lines[lineId].Vertical;
            }
            var box = TextGlideCaret.CaretRect(layout, focus);
            double goal = goalX ?? (box is Rect b ? (vertical ? b.Y : b.X) : 0);

            var local = TextGlideCaret.StepCaretByLine(layout, focus, delta, goal);
            if (local is not null)
                return new ExtendKeyResult(ExtendKeyKind.Caret, local.Value, goal, false);

            var next = AdjacentPage(getLayout, pageCount, focus.Page, delta);
            if (next is not null)
            {
                var line = TextGlideCaret.AdjacentLine(next, delta > 0 ? -1 : next.Lines.Length, delta);
                if (line is not null)
                {
                    return new ExtendKeyResult(
                        ExtendKeyKind.Caret,
                        TextGlideCaret.CaretOnLineAt(next, line, goal),
                        goal,
                        false);
                }
            }

            var edge = delta > 0
                ? TextGlideCaret.PageEndCaret(layout)
                : TextGlideCaret.PageStartCaret(layout);
            return new ExtendKeyResult(ExtendKeyKind.Caret, edge ?? focus, goal, false);
        }

        switch (key)
        {
            case Key.Left:
            case Key.Right:
            {
                int delta = key == Key.Right ? 1 : -1;
                if (metaKey) return LineEdge(delta > 0);
                return At(StepInline(delta, altKey || ctrlKey));
            }
            case Key.Up:
            case Key.Down:
            {
                int delta = key == Key.Down ? 1 : -1;
                if (metaKey) return new ExtendKeyResult(ExtendKeyKind.DocumentEdge, focus, null, delta > 0);
                return StepLine(delta);
            }
            case Key.Home:
            case Key.End:
            {
                bool end = key == Key.End;
                if (ctrlKey && !isMac)
                    return new ExtendKeyResult(ExtendKeyKind.DocumentEdge, focus, null, end);
                return LineEdge(end);
            }
            default:
                return ExtendKeyResult.None;
        }
    }

    private static PageLayout? AdjacentPage(
        Func<int, PageLayout?> getLayout,
        int pageCount,
        int page,
        int delta)
    {
        for (int p = page + delta; p >= 0 && p < pageCount; p += delta)
        {
            var layout = getLayout(p);
            if (layout is null) return null;
            bool hasForeground = false;
            for (int i = 0; i < layout.Runs.Length; i++)
            {
                if (!layout.Runs[i].IsBackground)
                {
                    hasForeground = true;
                    break;
                }
            }
            if (hasForeground) return layout;
        }
        return null;
    }
}
