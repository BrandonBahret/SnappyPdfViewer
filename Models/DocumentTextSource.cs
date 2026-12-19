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
}
