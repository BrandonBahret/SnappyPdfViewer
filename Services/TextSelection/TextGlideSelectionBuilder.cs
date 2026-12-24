namespace SnappyPdfViewer.Services;

/// <summary>
/// Materializes a multi-page textglide selection from document carets. Page slices are lazy so a
/// drag or Select All across hundreds of virtualized pages does not freeze the UI thread: only
/// pages that actually paint or get copied compute their grouped highlight geometry / clean text.
/// </summary>
public static class TextGlideSelectionBuilder
{
    public static DocumentSelection? Build(
        Func<int, PageLayout?> getLayout,
        int pageCount,
        DocCaret anchor,
        DocCaret focus,
        SelectionGranularity granularity,
        bool isDragging)
    {
        if (DocCaret.Compare(anchor, focus) == 0) return null;
        var (start, end) = DocCaret.Order(anchor, focus);
        var slices = new List<PageSelectionSlice>();
        var incompletePages = new List<int>();

        for (int page = start.Page; page <= end.Page; page++)
        {
            if (page < 0 || page >= pageCount) continue;
            var layout = getLayout(page);
            if (layout is null)
            {
                incompletePages.Add(page);
                continue;
            }
            if (layout.Runs.Length == 0) continue;

            var pageStart = page == start.Page ? start : TextGlideCaret.PageStartCaret(layout);
            var pageEnd = page == end.Page ? end : TextGlideCaret.PageEndCaret(layout);
            if (pageStart is null || pageEnd is null ||
                DocCaret.Compare(pageStart.Value, pageEnd.Value) >= 0)
                continue;

            var sliceStart = pageStart.Value;
            var sliceEnd = pageEnd.Value;
            var captured = layout;
            slices.Add(new PageSelectionSlice(
                page,
                sliceStart,
                sliceEnd,
                () => TextGlideHighlight.ComputePageHighlightGeometry(
                    captured,
                    sliceStart.RunIndex,
                    sliceStart.Offset,
                    sliceEnd.RunIndex,
                    sliceEnd.Offset),
                () => TextGlideText.ExtractSliceText(
                    captured,
                    sliceStart.RunIndex,
                    sliceStart.Offset,
                    sliceEnd.RunIndex,
                    sliceEnd.Offset)));
        }

        if (slices.Count == 0) return null;
        return new DocumentSelection(
            anchor,
            focus,
            start,
            end,
            granularity,
            slices,
            incompletePages,
            isDragging);
    }
}
