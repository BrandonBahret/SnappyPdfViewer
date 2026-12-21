using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Mathematics;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using SnappyPdfViewer.Controls;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdBlock = Markdig.Syntax.Block;
using WpfTable = System.Windows.Documents.Table;
using WpfTableRow = System.Windows.Documents.TableRow;
using WpfTableCell = System.Windows.Documents.TableCell;
using WpfList = System.Windows.Documents.List;
using WpfListItem = System.Windows.Documents.ListItem;
using WpfBlock = System.Windows.Documents.Block;

namespace SnappyPdfViewer.Services;

/// <summary>Colors and typography used to render Markdown and math inside chat bubbles.</summary>
public sealed class ChatMarkdownStyle
{
    public FontFamily FontFamily { get; init; } = new("Segoe UI");
    public FontFamily CodeFont { get; init; } = new("Consolas, Cascadia Mono, Courier New");
    public double FontSize { get; init; } = 14;
    public double LineHeight { get; init; } = 20.3;
    public Brush Foreground { get; init; } = Brushes.Gainsboro;
    public Brush Muted { get; init; } = Brushes.Gray;
    public Brush Link { get; init; } = Brushes.LightSteelBlue;
    public Brush CodeBackground { get; init; } = new SolidColorBrush(Color.FromRgb(27, 30, 35));
    public Brush CodeForeground { get; init; } = new SolidColorBrush(Color.FromRgb(220, 225, 232));
    public Brush Border { get; init; } = new SolidColorBrush(Color.FromRgb(51, 56, 65));
    public Brush TableHeaderBackground { get; init; } = new SolidColorBrush(Color.FromRgb(42, 46, 54));
    public Brush TableAltBackground { get; init; } = new SolidColorBrush(Color.FromRgb(36, 40, 47));
    public Brush QuoteBackground { get; init; } = new SolidColorBrush(Color.FromRgb(34, 39, 47));
    public Brush QuoteBorder { get; init; } = new SolidColorBrush(Color.FromRgb(86, 112, 148));
    public Brush MathBackground { get; init; } = new SolidColorBrush(Color.FromRgb(27, 30, 35));
}

/// <summary>
/// Converts an assistant chat answer into a compact, selectable FlowDocument. It shares
/// Markdig with the Markdown reader, but is tuned for narrow chat bubbles and renders
/// <c>$...$</c> / <c>$$...$$</c> math with the native <see cref="MathView"/> control.
/// </summary>
public static class ChatMarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    public static FlowDocument Build(string? markdown, ChatMarkdownStyle style)
    {
        var doc = new FlowDocument
        {
            Background = Brushes.Transparent,
            Foreground = style.Foreground,
            FontFamily = style.FontFamily,
            FontSize = style.FontSize,
            LineHeight = style.LineHeight,
            PagePadding = new Thickness(0),
            ColumnWidth = double.PositiveInfinity,
            TextAlignment = TextAlignment.Left
        };

        string normalized = NormalizeMathDelimiters(markdown ?? string.Empty);
        var parsed = Markdown.Parse(normalized, Pipeline);
        foreach (var block in parsed)
        {
            var rendered = ConvertBlock(block, style);
            if (rendered is not null) doc.Blocks.Add(rendered);
        }

        if (doc.Blocks.Count == 0 && !string.IsNullOrWhiteSpace(markdown))
            doc.Blocks.Add(new Paragraph(new Run(markdown)));

        return doc;
    }

    /// <summary>Converts \(...\) / \[...\] delimiters (still common in model output) to dollar math.</summary>
    private static string NormalizeMathDelimiters(string text)
    {
        if (text.IndexOf("\\(", StringComparison.Ordinal) < 0 &&
            text.IndexOf("\\[", StringComparison.Ordinal) < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        bool inFence = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '`' && i + 2 < text.Length && text[i + 1] == '`' && text[i + 2] == '`')
            {
                inFence = !inFence;
                sb.Append("```");
                i += 2;
                continue;
            }
            if (!inFence && text[i] == '\\' && i + 1 < text.Length && (i == 0 || text[i - 1] != '\\'))
            {
                char next = text[i + 1];
                if (next == '(')
                {
                    sb.Append('$');
                    i++;
                    continue;
                }
                if (next == '[')
                {
                    sb.Append("$$");
                    i++;
                    continue;
                }
                if (next == ')' && i > 0)
                {
                    sb.Append('$');
                    i++;
                    continue;
                }
                if (next == ']' && i > 0)
                {
                    sb.Append("$$");
                    i++;
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    private static WpfBlock? ConvertBlock(MdBlock block, ChatMarkdownStyle style)
    {
        switch (block)
        {
            case HeadingBlock heading:
                return ConvertHeading(heading, style);
            case ParagraphBlock paragraph:
                if (TryGetDisplayMath(paragraph, out string displayMath))
                    return CreateDisplayMath(displayMath, style);
                return ConvertParagraph(paragraph, style);
            case MathBlock mathBlock:
                return CreateDisplayMath(ExtractLines(mathBlock), style);
            case FencedCodeBlock fenced:
                return ConvertCodeBlock(fenced, style);
            case CodeBlock code:
                return ConvertCodeBlock(code, style);
            case QuoteBlock quote:
                return ConvertQuote(quote, style);
            case ListBlock list:
                return ConvertList(list, style);
            case MdTable table:
                return ConvertTable(table, style);
            case ThematicBreakBlock:
                return new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = style.Border,
                    Margin = new Thickness(0, 8, 0, 10)
                });
            default:
                return null;
        }
    }

    private static Paragraph ConvertHeading(HeadingBlock heading, ChatMarkdownStyle style)
    {
        int level = Math.Clamp(heading.Level, 1, 6);
        double scale = level switch { 1 => 1.28, 2 => 1.18, 3 => 1.10, 4 => 1.04, _ => 1.0 };
        var para = new Paragraph
        {
            FontSize = Math.Round(style.FontSize * scale, 1),
            FontWeight = FontWeights.SemiBold,
            Foreground = style.Foreground,
            Margin = new Thickness(0, level <= 2 ? 10 : 7, 0, level <= 2 ? 5 : 3),
            LineHeight = Math.Round(style.FontSize * scale * 1.28, 1)
        };
        AppendInlines(para.Inlines, heading.Inline, style);
        return para;
    }

    private static Paragraph ConvertParagraph(ParagraphBlock paragraph, ChatMarkdownStyle style, bool compact = false)
    {
        var para = new Paragraph
        {
            Margin = compact ? new Thickness(0, 0, 0, 3) : new Thickness(0, 0, 0, 8),
            LineHeight = style.LineHeight
        };
        AppendInlines(para.Inlines, paragraph.Inline, style);
        return para;
    }

    private static bool TryGetDisplayMath(ParagraphBlock paragraph, out string math)
    {
        math = string.Empty;
        if (paragraph.Inline is null) return false;
        MathInline? found = null;
        foreach (var inline in paragraph.Inline)
        {
            if (inline is MathInline mi && mi.DelimiterCount >= 2)
            {
                if (found is not null) return false;
                found = mi;
            }
            else if (inline is LiteralInline lit && string.IsNullOrWhiteSpace(lit.Content.ToString()))
            {
                continue;
            }
            else if (inline is LineBreakInline)
            {
                continue;
            }
            else
            {
                return false;
            }
        }
        if (found is null) return false;
        math = found.Content.ToString();
        return true;
    }

    private static WpfBlock CreateDisplayMath(string latex, ChatMarkdownStyle style)
    {
        var math = new MathView(latex, display: true, style.FontSize, style.Foreground)
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var host = new Grid();
        host.Children.Add(math);
        var scroller = new ScrollViewer
        {
            Content = host,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false
        };
        scroller.SizeChanged += (_, e) =>
        {
            double width = scroller.ViewportWidth > 0 ? scroller.ViewportWidth : e.NewSize.Width;
            host.MinWidth = Math.Max(0, width);
        };
        var border = new Border
        {
            Background = style.MathBackground,
            BorderBrush = style.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 3, 0, 9),
            Child = scroller
        };
        return new BlockUIContainer(border) { Margin = new Thickness(0) };
    }

    private static WpfBlock ConvertCodeBlock(LeafBlock codeBlock, ChatMarkdownStyle style)
    {
        var textBlock = new TextBlock
        {
            Text = ExtractLines(codeBlock),
            FontFamily = style.CodeFont,
            FontSize = Math.Max(10.5, Math.Round(style.FontSize * 0.86, 1)),
            Foreground = style.CodeForeground,
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(10, 8, 10, 8)
        };
        var scroller = new ScrollViewer
        {
            Content = textBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var border = new Border
        {
            Background = style.CodeBackground,
            BorderBrush = style.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 4, 0, 9),
            Child = scroller
        };
        return new BlockUIContainer(border);
    }

    private static Section ConvertQuote(QuoteBlock quote, ChatMarkdownStyle style)
    {
        var section = new Section
        {
            BorderBrush = style.QuoteBorder,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Background = style.QuoteBackground,
            Foreground = style.Foreground,
            Padding = new Thickness(9, 5, 8, 5),
            Margin = new Thickness(0, 4, 0, 9)
        };
        foreach (var child in quote)
        {
            if (child is ParagraphBlock pb)
            {
                var p = ConvertParagraph(pb, style, compact: true);
                p.Margin = new Thickness(0);
                section.Blocks.Add(p);
            }
            else
            {
                var converted = ConvertBlock(child, style);
                if (converted is not null) section.Blocks.Add(converted);
            }
        }
        return section;
    }

    private static WpfList ConvertList(ListBlock listBlock, ChatMarkdownStyle style)
    {
        var wpfList = new WpfList
        {
            MarkerStyle = listBlock.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 2, 0, 7),
            Padding = new Thickness(19, 0, 0, 0)
        };
        foreach (var itemObj in listBlock)
        {
            if (itemObj is not ListItemBlock itemBlock) continue;
            var item = new WpfListItem { Margin = new Thickness(0, 0, 0, 2) };
            foreach (var child in itemBlock)
            {
                if (child is ParagraphBlock pb)
                {
                    var p = ConvertParagraph(pb, style, compact: true);
                    p.Margin = new Thickness(0);
                    item.Blocks.Add(p);
                }
                else
                {
                    var converted = ConvertBlock(child, style);
                    if (converted is not null) item.Blocks.Add(converted);
                }
            }
            wpfList.ListItems.Add(item);
        }
        return wpfList;
    }

    private static WpfTable ConvertTable(MdTable mdTable, ChatMarkdownStyle style)
    {
        var table = new WpfTable
        {
            CellSpacing = 0,
            BorderBrush = style.Border,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 4, 0, 10)
        };

        int colCount = Math.Max(1, mdTable.ColumnDefinitions.Count);
        for (int i = 0; i < colCount; i++)
            table.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });

        var rowGroup = new TableRowGroup();
        int bodyRowIndex = 0;
        foreach (var rowObj in mdTable)
        {
            if (rowObj is not MdTableRow mdRow) continue;
            var row = new WpfTableRow
            {
                Background = mdRow.IsHeader
                    ? style.TableHeaderBackground
                    : (bodyRowIndex % 2 == 1 ? style.TableAltBackground : Brushes.Transparent)
            };
            int cellIndex = 0;
            foreach (var cellObj in mdRow)
            {
                if (cellObj is not MdTableCell mdCell) continue;
                var cell = new WpfTableCell
                {
                    BorderBrush = style.Border,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(6, 4, 6, 4)
                };
                if (cellIndex < mdTable.ColumnDefinitions.Count)
                {
                    cell.TextAlignment = mdTable.ColumnDefinitions[cellIndex].Alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left
                    };
                }
                foreach (var child in mdCell)
                {
                    if (child is ParagraphBlock pb)
                    {
                        var p = ConvertParagraph(pb, style, compact: true);
                        p.Margin = new Thickness(0);
                        p.FontSize = Math.Max(11, Math.Round(style.FontSize * 0.92, 1));
                        if (mdRow.IsHeader) p.FontWeight = FontWeights.SemiBold;
                        cell.Blocks.Add(p);
                    }
                    else
                    {
                        var converted = ConvertBlock(child, style);
                        if (converted is not null) cell.Blocks.Add(converted);
                    }
                }
                row.Cells.Add(cell);
                cellIndex++;
            }
            if (!mdRow.IsHeader) bodyRowIndex++;
            rowGroup.Rows.Add(row);
        }
        table.RowGroups.Add(rowGroup);
        return table;
    }

    private static void AppendInlines(InlineCollection target, ContainerInline? container, ChatMarkdownStyle style)
    {
        if (container is null) return;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    target.Add(new Run(lit.Content.ToString()));
                    break;
                case MathInline math:
                    target.Add(CreateInlineMath(math.Content.ToString(), style));
                    break;
                case CodeInline code:
                    target.Add(new Run($" {code.Content} ")
                    {
                        FontFamily = style.CodeFont,
                        FontSize = Math.Max(10.5, Math.Round(style.FontSize * 0.86, 1)),
                        Background = style.CodeBackground,
                        Foreground = style.CodeForeground
                    });
                    break;
                case EmphasisInline em:
                    if (em.DelimiterChar == '~')
                    {
                        var strike = new Span { TextDecorations = TextDecorations.Strikethrough };
                        AppendInlines(strike.Inlines, em, style);
                        target.Add(strike);
                    }
                    else if (em.DelimiterCount >= 2)
                    {
                        var bold = new Bold();
                        AppendInlines(bold.Inlines, em, style);
                        target.Add(bold);
                    }
                    else
                    {
                        var italic = new Italic();
                        AppendInlines(italic.Inlines, em, style);
                        target.Add(italic);
                    }
                    break;
                case LinkInline link:
                    if (link.IsImage)
                    {
                        string alt = ExtractPlainText(link).Trim();
                        target.Add(new Run(string.IsNullOrEmpty(alt) ? "[Image]" : $"[Image: {alt}]")
                        {
                            Foreground = style.Muted,
                            FontStyle = FontStyles.Italic
                        });
                    }
                    else
                    {
                        var hyperlink = new Hyperlink
                        {
                            Foreground = style.Link,
                            TextDecorations = null
                        };
                        string? url = link.Url;
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            hyperlink.ToolTip = url;
                            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
                            {
                                hyperlink.NavigateUri = uri;
                                hyperlink.RequestNavigate += (_, _) => TryOpenExternalUrl(url);
                            }
                        }
                        AppendInlines(hyperlink.Inlines, link, style);
                        if (hyperlink.Inlines.Count == 0 && !string.IsNullOrEmpty(url))
                            hyperlink.Inlines.Add(new Run(url));
                        target.Add(hyperlink);
                    }
                    break;
                case AutolinkInline auto:
                    var autoLink = new Hyperlink(new Run(auto.Url))
                    {
                        Foreground = style.Link,
                        ToolTip = auto.Url
                    };
                    if (Uri.TryCreate(auto.Url, UriKind.Absolute, out var autoUri))
                    {
                        autoLink.NavigateUri = autoUri;
                        autoLink.RequestNavigate += (_, _) => TryOpenExternalUrl(auto.Url);
                    }
                    target.Add(autoLink);
                    break;
                case TaskList task:
                    target.Add(new Run(task.Checked ? "☑ " : "☐ ")
                    {
                        Foreground = task.Checked ? style.Link : style.Muted
                    });
                    break;
                case LineBreakInline lb:
                    if (lb.IsHard) target.Add(new LineBreak());
                    else target.Add(new Run(" "));
                    break;
                case ContainerInline nested:
                    AppendInlines(target, nested, style);
                    break;
            }
        }
    }

    private static System.Windows.Documents.Inline CreateInlineMath(string latex, ChatMarkdownStyle style)
    {
        var math = new MathView(latex, display: false, style.FontSize, style.Foreground);
        math.Margin = new Thickness(1, 0, 1, -math.Descent);
        var container = new InlineUIContainer
        {
            Child = math,
            BaselineAlignment = BaselineAlignment.Baseline
        };
        return container;

    }

    private static string ExtractLines(LeafBlock block)
    {
        var sb = new StringBuilder();
        var lines = block.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            sb.Append(lines.Lines[i].Slice.ToString());
            if (i < lines.Count - 1) sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string ExtractPlainText(ContainerInline? container)
    {
        if (container is null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    sb.Append(lit.Content.ToString());
                    break;
                case MathInline math:
                    sb.Append(math.Content.ToString());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
                case ContainerInline nested:
                    sb.Append(ExtractPlainText(nested));
                    break;
            }
        }
        return sb.ToString();
    }

    private static void TryOpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore malformed or blocked external URLs.
        }
    }
}
