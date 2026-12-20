using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using WpfBlock = System.Windows.Documents.Block;

namespace DiskVibe;

public sealed class MarkdownView : FlowDocumentScrollViewer
{
    private long _revision;

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new FrameworkPropertyMetadata("", (view, e) => ((MarkdownView)view).Render((string?)e.NewValue ?? "")));

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public MarkdownView()
    {
        Background = Brushes.Transparent;
        SetResourceReference(ForegroundProperty, "ForegroundBrush");
        BorderThickness = new Thickness(0);
        IsToolBarVisible = false;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    private void Render(string markdown)
    {
        var scroll = FindScrollViewer(this);
        double previousOffset = scroll?.VerticalOffset ?? 0;
        bool following = previousOffset > 0 && scroll is not null && scroll.ScrollableHeight - previousOffset < 16;
        long revision = ++_revision;
        Document = CreateDocument(markdown);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (revision != _revision) return;
            var current = FindScrollViewer(this);
            if (following) current?.ScrollToEnd();
            else current?.ScrollToVerticalOffset(previousOffset);
        });
    }

    internal static FlowDocument CreateDocument(string markdown)
    {
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 13.5, TextAlignment = TextAlignment.Left,
            PagePadding = new Thickness(0, 0, 12, 0), ColumnWidth = double.PositiveInfinity,
            IsHyphenationEnabled = false
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "ForegroundBrush");
        AppendBlocks(document.Blocks, MarkdownParser.Parse(markdown));
        return document;
    }

    private static void AppendBlocks(BlockCollection target, IEnumerable<MdBlock> source)
    {
        foreach (var block in source)
        {
            switch (block)
            {
                case MdHeading heading:
                    var title = Paragraph(heading.Inlines);
                    title.FontSize = heading.Level switch { 1 => 19, 2 => 15.5, _ => 14 };
                    title.FontWeight = FontWeights.SemiBold;
                    title.LineHeight = title.FontSize * 1.3;
                    title.Margin = new Thickness(0, target.Count == 0 ? 0 : 12, 0, 3);
                    target.Add(title);
                    break;
                case MdParagraph paragraph:
                    target.Add(Paragraph(paragraph.Inlines));
                    break;
                case MdList list:
                    var bullets = new System.Windows.Documents.List
                    {
                        MarkerStyle = list.Ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(18, 0, 0, 0), MarkerOffset = 6
                    };
                    if (list.Ordered && list.Start > 0) bullets.StartIndex = list.Start;
                    foreach (var item in list.Items)
                    {
                        var listItem = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                        AppendBlocks(listItem.Blocks, item);
                        // Tight lists: paragraphs inside items should not add their own spacing.
                        foreach (var inner in listItem.Blocks.OfType<Paragraph>()) inner.Margin = new Thickness(0);
                        bullets.ListItems.Add(listItem);
                    }
                    target.Add(bullets);
                    break;
                case MdCode code:
                    var codeParagraph = new Paragraph(new Run(code.Text))
                    {
                        FontFamily = new FontFamily("Consolas"), FontSize = 12,
                        Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6), LineHeight = 17
                    };
                    codeParagraph.SetResourceReference(TextElement.ForegroundProperty, "CodeTextBrush");
                    codeParagraph.SetResourceReference(TextElement.BackgroundProperty, "CodeBackgroundBrush");
                    target.Add(codeParagraph);
                    break;
                case MdTable table:
                    target.Add(RenderTable(table));
                    break;
                case MdQuote quote:
                    var section = new Section { Margin = new Thickness(10, 0, 0, 6) };
                    section.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
                    AppendBlocks(section.Blocks, quote.Blocks);
                    target.Add(section);
                    break;
                case MdRule:
                    var rule = new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 2, 0, 8) };
                    rule.SetResourceReference(WpfBlock.BorderBrushProperty, "BorderBrush");
                    target.Add(rule);
                    break;
                case MdRawText raw:
                    // HTML and over-nested input stay verbatim text. Never interpret HTML or load its referenced assets.
                    target.Add(new Paragraph(new Run(raw.Text)) { Margin = new Thickness(0, 0, 0, 6), LineHeight = 19 });
                    break;
            }
        }
    }

    private static Paragraph Paragraph(IEnumerable<MdInline> source)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6), LineHeight = 19 };
        AppendInlines(paragraph.Inlines, source);
        return paragraph;
    }

    private static void AppendInlines(InlineCollection target, IEnumerable<MdInline> source)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case MdText text:
                    target.Add(new Run(text.Text));
                    break;
                case MdCodeSpan code:
                    var codeRun = new Run(code.Text) { FontFamily = new FontFamily("Consolas"), FontSize = 12 };
                    codeRun.SetResourceReference(TextElement.ForegroundProperty, "CodeTextBrush");
                    target.Add(codeRun);
                    break;
                case MdEmphasis emphasis:
                    var span = new Span();
                    if (emphasis.Strong) span.FontWeight = FontWeights.SemiBold;
                    else span.FontStyle = FontStyles.Italic;
                    AppendInlines(span.Inlines, emphasis.Children);
                    target.Add(span);
                    break;
                case MdBreak line:
                    target.Add(line.Hard ? new LineBreak() : new Run(" "));
                    break;
                case MdLabel label:
                    // Links and image alt text remain selectable text, never live URIs or images.
                    var labelSpan = new Span();
                    AppendInlines(labelSpan.Inlines, label.Children);
                    target.Add(labelSpan);
                    break;
            }
        }
    }

    private static WpfBlock RenderTable(MdTable source)
    {
        var table = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 16), FontSize = 12 };
        var group = new TableRowGroup();
        for (int r = 0; r < source.Rows.Count; r++)
        {
            var result = new System.Windows.Documents.TableRow();
            foreach (var cell in source.Rows[r])
            {
                var resultCell = new System.Windows.Documents.TableCell
                {
                    Padding = new Thickness(6), BorderThickness = new Thickness(0, 0, 0, 1)
                };
                resultCell.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "BorderBrush");
                if (r == 0)
                {
                    resultCell.FontWeight = FontWeights.SemiBold;
                    resultCell.SetResourceReference(TextElement.BackgroundProperty, "CodeBackgroundBrush");
                }
                resultCell.Blocks.Add(Paragraph(cell));
                result.Cells.Add(resultCell);
            }
            group.Rows.Add(result);
        }
        table.RowGroups.Add(group);
        return table;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer scroll) return scroll;
            if (FindScrollViewer(child) is { } nested) return nested;
        }
        return null;
    }

}
