using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using SnappyPdfViewer.Models;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using WpfTable = System.Windows.Documents.Table;
using WpfTableRow = System.Windows.Documents.TableRow;
using WpfTableCell = System.Windows.Documents.TableCell;
using WpfList = System.Windows.Documents.List;
using WpfListItem = System.Windows.Documents.ListItem;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;
using MdBlock = Markdig.Syntax.Block;
using MdInline = Markdig.Syntax.Inlines.Inline;

namespace SnappyPdfViewer.Services;

public sealed record MarkdownRenderResult(
    FlowDocument Document,
    List<OutlineEntry> Outline,
    Dictionary<string, WpfBlock> Anchors);

/// <summary>
/// Converts CommonMark / GFM Markdown into a crisp, native WPF FlowDocument using Markdig,
/// extracting heading outlines for sidebar navigation and applying custom CSS-derived themes.
/// </summary>
public static class MarkdownDocumentBuilder
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public static MarkdownRenderResult Build(
        string markdownText,
        MarkdownTheme theme,
        MarkdownSettings settings)
    {
        double baseFontSize = Math.Clamp(settings.FontSize, 11, 26);
        double maxWidth = Math.Clamp(settings.MaxContentWidth, 560, 1400);
        double lineMult = Math.Clamp(theme.CssLineHeightMultiplier ?? settings.LineHeightMultiplier, 1.2, 2.2);

        var bodyFont = TryCreateFontFamily(theme.FontFamily, "Segoe UI");
        var codeFont = TryCreateFontFamily(theme.CodeFontFamily, "Consolas");

        var bgBrush = MakeBrush(theme.PageBackground);
        var textBrush = MakeBrush(theme.Text);
        var headingBrush = MakeBrush(theme.Heading);
        var linkBrush = MakeBrush(theme.Link);
        var mutedBrush = MakeBrush(theme.MutedText);
        var codeBgBrush = MakeBrush(theme.CodeBackground);
        var codeTextBrush = MakeBrush(theme.CodeText);
        var quoteBorderBrush = MakeBrush(theme.BlockquoteBorder);
        var quoteBgBrush = MakeBrush(theme.BlockquoteBackground);
        var quoteTextBrush = MakeBrush(theme.BlockquoteText);
        var borderBrush = MakeBrush(theme.Border);
        var thBgBrush = MakeBrush(theme.TableHeaderBackground);
        var altRowBgBrush = MakeBrush(theme.TableAltRowBackground);

        var doc = new FlowDocument
        {
            Background = bgBrush,
            Foreground = textBrush,
            FontFamily = bodyFont,
            FontSize = baseFontSize,
            LineHeight = Math.Round(baseFontSize * lineMult, 1),
            PagePadding = new Thickness(40, 34, 40, 56),
            ColumnWidth = double.PositiveInfinity,
            TextAlignment = TextAlignment.Left
        };

        var ctx = new RenderContext
        {
            Theme = theme,
            BaseFontSize = baseFontSize,
            LineMult = lineMult,
            BodyFont = bodyFont,
            CodeFont = codeFont,
            TextBrush = textBrush,
            HeadingBrush = headingBrush,
            LinkBrush = linkBrush,
            MutedBrush = mutedBrush,
            CodeBgBrush = codeBgBrush,
            CodeTextBrush = codeTextBrush,
            QuoteBorderBrush = quoteBorderBrush,
            QuoteBgBrush = quoteBgBrush,
            QuoteTextBrush = quoteTextBrush,
            BorderBrush = borderBrush,
            TableHeaderBgBrush = thBgBrush,
            TableAltRowBgBrush = altRowBgBrush
        };

        var parsed = Markdown.Parse(markdownText ?? string.Empty, Pipeline);
        foreach (var block in parsed)
        {
            var wpfBlock = ConvertBlock(block, ctx);
            if (wpfBlock is not null)
                doc.Blocks.Add(wpfBlock);
        }

        return new MarkdownRenderResult(doc, ctx.Outline, ctx.Anchors);
    }

    private static WpfBlock? ConvertBlock(MdBlock block, RenderContext ctx)
    {
        switch (block)
        {
            case HeadingBlock heading:
                return ConvertHeading(heading, ctx);

            case ParagraphBlock paragraph:
                return ConvertParagraph(paragraph, ctx);

            case FencedCodeBlock fenced:
                return ConvertCodeBlock(fenced, ctx);

            case CodeBlock code:
                return ConvertCodeBlock(code, ctx);

            case QuoteBlock quote:
                return ConvertQuote(quote, ctx);

            case ListBlock list:
                return ConvertList(list, ctx);

            case MdTable table:
                return ConvertTable(table, ctx);

            case ThematicBreakBlock:
                return new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = ctx.BorderBrush,
                    Margin = new Thickness(0, 18, 0, 18)
                });

            case HtmlBlock:
                return null;

            default:
                return null;
        }
    }

    private static Paragraph ConvertHeading(HeadingBlock heading, RenderContext ctx)
    {
        int level = Math.Clamp(heading.Level, 1, 6);
        double scale = level switch
        {
            1 => ctx.Theme.H1Scale,
            2 => ctx.Theme.H2Scale,
            3 => ctx.Theme.H3Scale,
            4 => 1.10,
            5 => 1.00,
            _ => 0.92
        };

        double topMargin = level switch
        {
            1 => 26,
            2 => 22,
            3 => 16,
            _ => 12
        };

        var para = new Paragraph
        {
            FontSize = Math.Round(ctx.BaseFontSize * scale, 1),
            FontWeight = FontWeights.SemiBold,
            Foreground = level == 6 ? ctx.MutedBrush : ctx.HeadingBrush,
            Margin = new Thickness(0, topMargin, 0, level <= 2 ? 10 : 6),
            LineHeight = Math.Round(ctx.BaseFontSize * scale * 1.25, 1)
        };

        if (level <= 2)
        {
            para.BorderBrush = ctx.BorderBrush;
            para.BorderThickness = new Thickness(0, 0, 0, 1);
            para.Padding = new Thickness(0, 0, 0, 6);
        }

        AppendInlines(para.Inlines, heading.Inline, ctx);

        string title = ExtractPlainText(heading.Inline).Trim();
        if (string.IsNullOrEmpty(title)) title = "(Heading)";

        string anchorId = $"md-h-{ctx.Outline.Count}";
        ctx.Outline.Add(new OutlineEntry
        {
            Title = title,
            PageIndex = 0,
            Level = Math.Max(0, level - 1),
            AnchorId = anchorId,
            CustomLabel = $"H{level}"
        });
        ctx.Anchors[anchorId] = para;

        return para;
    }

    private static Paragraph ConvertParagraph(ParagraphBlock paragraph, RenderContext ctx, bool compact = false)
    {
        var para = new Paragraph
        {
            Margin = compact ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 0, 10),
            LineHeight = Math.Round(ctx.BaseFontSize * ctx.LineMult, 1)
        };
        AppendInlines(para.Inlines, paragraph.Inline, ctx);
        return para;
    }

    private static BlockUIContainer ConvertCodeBlock(LeafBlock codeBlock, RenderContext ctx)
    {
        var sb = new StringBuilder();
        var lines = codeBlock.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            sb.Append(lines.Lines[i].Slice.ToString());
            if (i < lines.Count - 1) sb.AppendLine();
        }

        var textBlock = new TextBlock
        {
            Text = sb.ToString(),
            FontFamily = ctx.CodeFont,
            FontSize = Math.Max(11, Math.Round(ctx.BaseFontSize * 0.88, 1)),
            Foreground = ctx.CodeTextBrush,
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(14, 12, 14, 12)
        };

        var scroller = new ScrollViewer
        {
            Content = textBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var border = new Border
        {
            Background = ctx.CodeBgBrush,
            BorderBrush = ctx.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 6, 0, 12),
            Child = scroller
        };

        return new BlockUIContainer(border);
    }

    private static Section ConvertQuote(QuoteBlock quote, RenderContext ctx)
    {
        var section = new Section
        {
            BorderBrush = ctx.QuoteBorderBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Background = ctx.QuoteBgBrush,
            Foreground = ctx.QuoteTextBrush,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 6, 0, 12)
        };

        foreach (var child in quote)
        {
            var converted = ConvertBlock(child, ctx);
            if (converted is not null)
                section.Blocks.Add(converted);
        }

        return section;
    }

    private static WpfList ConvertList(ListBlock listBlock, RenderContext ctx)
    {
        var wpfList = new WpfList
        {
            MarkerStyle = listBlock.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 4, 0, 10),
            Padding = new Thickness(24, 0, 0, 0)
        };

        foreach (var itemObj in listBlock)
        {
            if (itemObj is not ListItemBlock itemBlock) continue;
            var wpfItem = new WpfListItem();

            foreach (var child in itemBlock)
            {
                if (child is ParagraphBlock pb)
                    wpfItem.Blocks.Add(ConvertParagraph(pb, ctx, compact: true));
                else
                {
                    var b = ConvertBlock(child, ctx);
                    if (b is not null) wpfItem.Blocks.Add(b);
                }
            }

            wpfList.ListItems.Add(wpfItem);
        }

        return wpfList;
    }

    private static WpfTable ConvertTable(MdTable mdTable, RenderContext ctx)
    {
        var wpfTable = new WpfTable
        {
            CellSpacing = 0,
            BorderBrush = ctx.BorderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 8, 0, 14)
        };

        int colCount = mdTable.ColumnDefinitions.Count;
        for (int i = 0; i < colCount; i++)
            wpfTable.Columns.Add(new TableColumn());

        var rowGroup = new TableRowGroup();
        int bodyRowIndex = 0;

        foreach (var rowObj in mdTable)
        {
            if (rowObj is not MdTableRow mdRow) continue;
            var wpfRow = new WpfTableRow
            {
                Background = mdRow.IsHeader
                    ? ctx.TableHeaderBgBrush
                    : (bodyRowIndex % 2 == 1 ? ctx.TableAltRowBgBrush : Brushes.Transparent)
            };

            int cellIdx = 0;
            foreach (var cellObj in mdRow)
            {
                if (cellObj is not MdTableCell mdCell) continue;
                var wpfCell = new WpfTableCell
                {
                    BorderBrush = ctx.BorderBrush,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(10, 7, 10, 7)
                };

                if (cellIdx < mdTable.ColumnDefinitions.Count)
                {
                    wpfCell.TextAlignment = mdTable.ColumnDefinitions[cellIdx].Alignment switch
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
                        var p = ConvertParagraph(pb, ctx, compact: true);
                        p.Margin = new Thickness(0);
                        if (mdRow.IsHeader) p.FontWeight = FontWeights.SemiBold;
                        wpfCell.Blocks.Add(p);
                    }
                    else
                    {
                        var b = ConvertBlock(child, ctx);
                        if (b is not null) wpfCell.Blocks.Add(b);
                    }
                }

                wpfRow.Cells.Add(wpfCell);
                cellIdx++;
            }

            if (!mdRow.IsHeader) bodyRowIndex++;
            rowGroup.Rows.Add(wpfRow);
        }

        wpfTable.RowGroups.Add(rowGroup);
        return wpfTable;
    }

    private static void AppendInlines(InlineCollection target, ContainerInline? container, RenderContext ctx)
    {
        if (container is null) return;

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    target.Add(new Run(lit.Content.ToString()));
                    break;

                case CodeInline code:
                    target.Add(new Run($" {code.Content} ")
                    {
                        FontFamily = ctx.CodeFont,
                        FontSize = Math.Max(11, Math.Round(ctx.BaseFontSize * 0.88, 1)),
                        Background = ctx.CodeBgBrush,
                        Foreground = ctx.CodeTextBrush
                    });
                    break;

                case EmphasisInline em:
                    if (em.DelimiterChar == '~')
                    {
                        var strike = new Span { TextDecorations = TextDecorations.Strikethrough };
                        AppendInlines(strike.Inlines, em, ctx);
                        target.Add(strike);
                    }
                    else if (em.DelimiterCount >= 2)
                    {
                        var bold = new Bold();
                        AppendInlines(bold.Inlines, em, ctx);
                        target.Add(bold);
                    }
                    else
                    {
                        var italic = new Italic();
                        AppendInlines(italic.Inlines, em, ctx);
                        target.Add(italic);
                    }
                    break;

                case LinkInline link:
                    if (link.IsImage)
                    {
                        string alt = ExtractPlainText(link).Trim();
                        target.Add(new Run(string.IsNullOrEmpty(alt) ? "[Image]" : $"[Image: {alt}]")
                        {
                            Foreground = ctx.MutedBrush,
                            FontStyle = FontStyles.Italic
                        });
                    }
                    else
                    {
                        var hyper = new Hyperlink
                        {
                            Foreground = ctx.LinkBrush,
                            TextDecorations = null
                        };
                        string? url = link.Url;
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            hyper.ToolTip = url;
                            hyper.RequestNavigate += (_, _) => TryOpenExternalUrl(url);
                            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
                            {
                                hyper.NavigateUri = uri;
                            }
                        }
                        AppendInlines(hyper.Inlines, link, ctx);
                        if (hyper.Inlines.Count == 0 && !string.IsNullOrEmpty(url))
                            hyper.Inlines.Add(new Run(url));
                        target.Add(hyper);
                    }
                    break;

                case AutolinkInline auto:
                    var autoLink = new Hyperlink(new Run(auto.Url))
                    {
                        Foreground = ctx.LinkBrush,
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
                        Foreground = task.Checked ? ctx.LinkBrush : ctx.MutedBrush
                    });
                    break;

                case LineBreakInline lb:
                    if (lb.IsHard)
                        target.Add(new LineBreak());
                    else
                        target.Add(new Run(" "));
                    break;

                case ContainerInline nested:
                    AppendInlines(target, nested, ctx);
                    break;
            }
        }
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

    private static FontFamily TryCreateFontFamily(string familySpec, string fallback)
    {
        try
        {
            return new FontFamily(string.IsNullOrWhiteSpace(familySpec) ? fallback : $"{familySpec}, {fallback}");
        }
        catch
        {
            return new FontFamily(fallback);
        }
    }

    private static SolidColorBrush MakeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private sealed class RenderContext
    {
        public required MarkdownTheme Theme { get; init; }
        public double BaseFontSize { get; init; }
        public double LineMult { get; init; }
        public required FontFamily BodyFont { get; init; }
        public required FontFamily CodeFont { get; init; }
        public required Brush TextBrush { get; init; }
        public required Brush HeadingBrush { get; init; }
        public required Brush LinkBrush { get; init; }
        public required Brush MutedBrush { get; init; }
        public required Brush CodeBgBrush { get; init; }
        public required Brush CodeTextBrush { get; init; }
        public required Brush QuoteBorderBrush { get; init; }
        public required Brush QuoteBgBrush { get; init; }
        public required Brush QuoteTextBrush { get; init; }
        public required Brush BorderBrush { get; init; }
        public required Brush TableHeaderBgBrush { get; init; }
        public required Brush TableAltRowBgBrush { get; init; }
        public List<OutlineEntry> Outline { get; } = new();
        public Dictionary<string, WpfBlock> Anchors { get; } = new();
    }
}
