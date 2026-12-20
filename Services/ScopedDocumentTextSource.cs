using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// Restricts an existing document text source to a contiguous absolute page range while keeping
/// the original page indices (so citations and source chips still jump to the right PDF page).
/// </summary>
public sealed class ScopedDocumentTextSource : IDocumentTextSource
{
    private readonly IDocumentTextSource _inner;
    private readonly int _startPage;
    private readonly int _pageCount;

    public ScopedDocumentTextSource(IDocumentTextSource inner, int startPageIndex, int endPageIndex)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        int lastPage = Math.Max(0, inner.FirstPageIndex + inner.PageCount - 1);
        _startPage = Math.Clamp(startPageIndex, inner.FirstPageIndex, lastPage);
        int clampedEnd = Math.Clamp(endPageIndex, _startPage, lastPage);
        _pageCount = clampedEnd - _startPage + 1;
    }

    public string? FilePath => _inner.FilePath;
    public int PageCount => _pageCount;
    public int FirstPageIndex => _startPage;
    public string ScopeKey => $"pages:{_startPage}-{_startPage + _pageCount - 1}";

    public string GetPageText(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= _pageCount) return string.Empty;
        return _inner.GetPageText(_startPage + pageIndex);
    }
}
