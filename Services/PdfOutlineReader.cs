using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Outline;

namespace SnappyPdfViewer.Services;

public sealed class OutlineEntry : INotifyPropertyChanged
{
    public int OutlineIndex { get; init; }
    public string Title { get; init; } = string.Empty;
    public int PageIndex { get; init; } // 0-based (for PDFs)
    public int Level { get; init; }
    public string? AnchorId { get; init; }    // Used for Markdown heading jumps
    public string? CustomLabel { get; init; } // Optional right-side label (e.g., "H2")
    private bool _hasChildren;
    public bool HasChildren { get => _hasChildren; set { if (_hasChildren == value) return; _hasChildren = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandGlyph))); } }
    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set { if (_isExpanded == value) return; _isExpanded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded))); PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandGlyph))); } }
    public string ExpandGlyph => !HasChildren ? string.Empty : IsExpanded ? "▾" : "▸";
    public event PropertyChangedEventHandler? PropertyChanged;
    public string PageLabel => CustomLabel ?? (PageIndex + 1).ToString();
    public Thickness IndentMargin => new(Level * 14, 0, 0, 0);
}

/// <summary>
/// Extracts hierarchical PDF Outlines / Bookmarks (including compressed PDF 1.5+ object streams)
/// using PdfPig without interfering with the PDFium rendering pipeline.
/// </summary>
public static class PdfOutlineReader
{
    private const int MaxDepth = 6;
    private const int MaxEntries = 2000;

    public static List<OutlineEntry> ReadOutline(string filePath)
    {
        var entries = new List<OutlineEntry>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return entries;

        try
        {
            // Read bytes so we never hold a conflicting file handle alongside PDFium.
            byte[] bytes = File.ReadAllBytes(filePath);
            using var doc = PdfDocument.Open(bytes);
            if (!doc.TryGetBookmarks(out var bookmarks) || bookmarks.Roots.Count == 0)
                return entries;

            var visited = new HashSet<BookmarkNode>(ReferenceEqualityComparer.Instance);
            Flatten(bookmarks.Roots, 0, entries, visited);
        }
        catch
        {
            // Non-fatal: PDFs without valid bookmarks simply display an empty outline state.
        }
        return entries;
    }

    private static void Flatten(
        IReadOnlyList<BookmarkNode> nodes,
        int level,
        List<OutlineEntry> output,
        HashSet<BookmarkNode> visited)
    {
        if (level > MaxDepth || output.Count >= MaxEntries) return;

        foreach (var node in nodes)
        {
            if (node is null || !visited.Add(node) || output.Count >= MaxEntries) continue;

            int pageIndex = 0;
            bool hasDestination = false;

            if (node is DocumentBookmarkNode docNode && docNode.PageNumber > 0)
            {
                pageIndex = docNode.PageNumber - 1;
                hasDestination = true;
            }

            if (hasDestination || (node.Children is not null && node.Children.Count > 0))
            {
                output.Add(new OutlineEntry
                {
                    OutlineIndex = output.Count,
                    Title = string.IsNullOrWhiteSpace(node.Title) ? "(Untitled)" : node.Title.Trim(),
                    PageIndex = Math.Max(0, pageIndex),
                    Level = Math.Min(level, MaxDepth)
                });
            }

            if (node.Children is not null && node.Children.Count > 0)
            {
                Flatten(node.Children, level + 1, output, visited);
            }
        }
    }
}
