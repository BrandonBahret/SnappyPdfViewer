using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Input;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Selectable, chrome-free chat bubble content that renders Markdown, tables, code, and math.
/// Streaming updates are throttled so a fast token stream does not rebuild the document per token.
/// </summary>
public sealed class ChatMessageView : RichTextBox
{
    private const double StreamRenderIntervalMs = 70;

    public static readonly DependencyProperty MarkdownTextProperty = DependencyProperty.Register(
        nameof(MarkdownText), typeof(string), typeof(ChatMessageView),
        new PropertyMetadata(string.Empty, OnContentChanged));

    public static readonly DependencyProperty IsStreamingProperty = DependencyProperty.Register(
        nameof(IsStreaming), typeof(bool), typeof(ChatMessageView),
        new PropertyMetadata(false, OnStreamingChanged));

    public static readonly DependencyProperty IsErrorProperty = DependencyProperty.Register(
        nameof(IsError), typeof(bool), typeof(ChatMessageView),
        new PropertyMetadata(false, OnContentChanged));

    private readonly DispatcherTimer _renderTimer;
    private string _lastRenderedText = "\0";
    private bool _lastRenderedError;
    private bool _loaded;

    public ChatMessageView()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        IsDocumentEnabled = true;
        IsUndoEnabled = false;
        IsTabStop = false;
        FocusVisualStyle = null;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(0);
        Margin = new Thickness(0);
        Background = Brushes.Transparent;
        Foreground = new SolidColorBrush(Color.FromRgb(232, 234, 238));
        Cursor = Cursors.IBeam;
        SelectionBrush = new SolidColorBrush(Color.FromRgb(91, 130, 179));
        SelectionOpacity = 0.6;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        AcceptsReturn = false;
        AcceptsTab = false;

        _renderTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(StreamRenderIntervalMs)
        };
        _renderTimer.Tick += (_, _) =>
        {
            _renderTimer.Stop();
            if (IsStreaming) RenderNow();
        };

        Loaded += (_, _) =>
        {
            _loaded = true;
            RenderNow(force: true);
        };
        Unloaded += (_, _) => _renderTimer.Stop();
    }

    public string MarkdownText
    {
        get => (string)GetValue(MarkdownTextProperty);
        set => SetValue(MarkdownTextProperty, value);
    }

    public bool IsStreaming
    {
        get => (bool)GetValue(IsStreamingProperty);
        set => SetValue(IsStreamingProperty, value);
    }

    public bool IsError
    {
        get => (bool)GetValue(IsErrorProperty);
        set => SetValue(IsErrorProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChatMessageView)d;
        if (!view._loaded) return;
        if (view.IsStreaming)
        {
            if (!view._renderTimer.IsEnabled) view._renderTimer.Start();
        }
        else
        {
            view._renderTimer.Stop();
            view.RenderNow();
        }
    }

    private static void OnStreamingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ChatMessageView)d;
        if (!view._loaded) return;
        if (!view.IsStreaming)
        {
            view._renderTimer.Stop();
            view.RenderNow();
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (!_loaded) return;
        if (e.Property == FontSizeProperty || e.Property == FontFamilyProperty || e.Property == ForegroundProperty)
        {
            if (IsStreaming)
            {
                if (!_renderTimer.IsEnabled) _renderTimer.Start();
            }
            else
            {
                RenderNow(force: true);
            }
        }
    }

    private void RenderNow(bool force = false)
    {
        string text = MarkdownText ?? string.Empty;
        if (!force && _lastRenderedText == text && _lastRenderedError == IsError) return;
        _lastRenderedText = text;
        _lastRenderedError = IsError;

        Brush foreground = TryFindResource("TextPrimaryBrush") as Brush
                           ?? new SolidColorBrush(Color.FromRgb(232, 234, 238));
        Brush muted = TryFindResource("TextMutedBrush") as Brush
                      ?? new SolidColorBrush(Color.FromRgb(154, 163, 178));
        Brush accent = TryFindResource("AccentBrush") as Brush
                       ?? new SolidColorBrush(Color.FromRgb(154, 180, 214));

        if (IsError)
        {
            var doc = new FlowDocument(new Paragraph(new Run(text)))
            {
                Background = Brushes.Transparent,
                Foreground = new SolidColorBrush(Color.FromRgb(234, 154, 154)),
                FontFamily = FontFamily,
                FontSize = FontSize,
                LineHeight = Math.Round(FontSize * 1.45, 1),
                PagePadding = new Thickness(0),
                ColumnWidth = double.PositiveInfinity
            };
            Document = doc;
            return;
        }

        double fontSize = FontSize > 0 ? FontSize : 13.5;
        var style = new ChatMarkdownStyle
        {
            FontFamily = FontFamily ?? new FontFamily("Segoe UI"),
            FontSize = fontSize,
            LineHeight = Math.Round(fontSize * 1.45, 1),
            Foreground = foreground,
            Muted = muted,
            Link = accent,
            CodeBackground = new SolidColorBrush(Color.FromRgb(27, 30, 35)),
            CodeForeground = new SolidColorBrush(Color.FromRgb(220, 225, 232)),
            Border = new SolidColorBrush(Color.FromRgb(51, 56, 65)),
            TableHeaderBackground = new SolidColorBrush(Color.FromRgb(42, 46, 54)),
            TableAltBackground = new SolidColorBrush(Color.FromRgb(36, 40, 47)),
            QuoteBackground = new SolidColorBrush(Color.FromRgb(34, 39, 47)),
            QuoteBorder = new SolidColorBrush(Color.FromRgb(86, 112, 148)),
            MathBackground = new SolidColorBrush(Color.FromRgb(27, 30, 35))
        };
        Document = ChatMarkdownRenderer.Build(text, style);
    }
}
