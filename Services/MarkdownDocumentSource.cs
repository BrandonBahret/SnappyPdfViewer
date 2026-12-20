using System.IO;
using Markdig;
using Markdig.Syntax;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Exposes a Markdown document as a single-page text source so the same chunking,
/// embedding cache, retrieval, and chat pipeline can be used for .md files.
/// Fenced and indented code blocks are excluded so source listings are not indexed as prose.
/// </summary>
public sealed class MarkdownDocumentSource : IDocumentTextSource
{
    private static readonly MarkdownPipeline PlainTextPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private readonly string _plainText;

    public MarkdownDocumentSource(string filePath, string markdownText)
    {
        FilePath = filePath;
        Title = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(Title)) Title = "Markdown document";
        _plainText = Markdown.ToPlainText(StripCodeBlocks(markdownText ?? string.Empty), PlainTextPipeline);
    }

    public string? FilePath { get; }
    public string Title { get; }
    public int PageCount => 1;

    public string GetPageText(int pageIndex) => pageIndex == 0 ? _plainText : string.Empty;

    private static string StripCodeBlocks(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return markdown;

        var document = Markdown.Parse(markdown, PlainTextPipeline);
        var spans = new List<(int Start, int End)>();
        CollectCodeBlockSpans(document, spans);
        if (spans.Count == 0) return markdown;

        // Blank the block's characters in place (keeping line breaks) so the remaining
        // Markdown keeps its original paragraph structure when converted to plain text.
        var chars = markdown.ToCharArray();
        foreach (var (start, end) in spans)
        {
            int from = Math.Clamp(start, 0, chars.Length);
            int to = Math.Clamp(end, -1, chars.Length - 1);
            for (int i = from; i <= to; i++)
            {
                if (chars[i] != '\n' && chars[i] != '\r') chars[i] = ' ';
            }
        }
        return new string(chars);
    }

    private static void CollectCodeBlockSpans(ContainerBlock container, List<(int Start, int End)> spans)
    {
        foreach (var block in container)
        {
            // FencedCodeBlock derives from CodeBlock, so this catches both fenced and indented blocks.
            if (block is CodeBlock)
            {
                if (block.Span.Start >= 0 && block.Span.End >= block.Span.Start)
                    spans.Add((block.Span.Start, block.Span.End));
            }
            else if (block is ContainerBlock nested)
            {
                CollectCodeBlockSpans(nested, spans);
            }
        }
    }
}
