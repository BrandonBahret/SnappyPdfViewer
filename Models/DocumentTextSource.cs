namespace SnappyPdfViewer.Models;

/// <summary>
/// Minimal text source consumed by the embedding indexer. PDFs expose one text page per PDF
/// page; Markdown exposes its plain text as a single virtual page.
/// </summary>
public interface IDocumentTextSource
{
    string? FilePath { get; }
    int PageCount { get; }
    string GetPageText(int pageIndex);

    /// <summary>Absolute page index of the source's first page (non-zero for scoped sources).</summary>
    int FirstPageIndex => 0;

    /// <summary>Identifies a restricted view of the document (for example a single outline section) so caches stay separate.</summary>
    string ScopeKey => string.Empty;
}
