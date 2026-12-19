namespace SnappyPdfViewer.Models;

public readonly record struct PdfNavigationTarget(int PageIndex, System.Windows.Point? NormalizedPoint = null);

/// <summary>Back/forward history for explicit PDF page navigation.</summary>
public sealed class PdfNavigationHistory
{
    private readonly List<PdfNavigationTarget> _pages = new();
    private int _position = -1;

    public bool CanGoBack => _position > 0;
    public bool CanGoForward => _position >= 0 && _position < _pages.Count - 1;

    public void Reset(int initialPage)
    {
        _pages.Clear();
        _pages.Add(new PdfNavigationTarget(Math.Max(0, initialPage)));
        _position = 0;
    }

    public void Record(PdfNavigationTarget target)
    {
        target = target with { PageIndex = Math.Max(0, target.PageIndex) };
        if (_position < 0) Reset(target.PageIndex);
        if (_pages[_position] == target) return;
        if (CanGoForward) _pages.RemoveRange(_position + 1, _pages.Count - _position - 1);
        _pages.Add(target);
        _position = _pages.Count - 1;
    }

    public PdfNavigationTarget? GoBack()
    {
        if (!CanGoBack) return null;
        return _pages[--_position];
    }

    public PdfNavigationTarget? GoForward()
    {
        if (!CanGoForward) return null;
        return _pages[++_position];
    }
}
