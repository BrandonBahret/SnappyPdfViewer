using System.IO;
using Markdig;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Exposes a Markdown document as a single-page text source so the same chunking,
/// embedding cache, retrieval, and chat pipeline can be used for .md files.
/// </summary>
public sealed class MarkdownDocumentSource : IDocumentTextSource
{
    private readonly string _plainText;

    public MarkdownDocumentSource(string filePath, string markdownText)
    {
        FilePath = filePath;
        Title = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(Title)) Title = "Markdown document";
        _plainText = Markdown.ToPlainText(markdownText ?? string.Empty);
    }

    public string? FilePath { get; }
    public string Title { get; }
    public int PageCount => 1;

    public string GetPageText(int pageIndex) => pageIndex == 0 ? _plainText : string.Empty;
}
