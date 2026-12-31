using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using DiskVibe.Core;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableRow = Markdig.Extensions.Tables.TableRow;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;

namespace DiskVibe;

public sealed class MarkdownView : FlowDocumentScrollViewer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();
    private long _revision;

    /// <summary>Finds the scanned folder for a path in the answer. The answer is untrusted: return null for every path that is not in the scan.</summary>
    internal Func<string, FolderEntry?>? FindFolder { get; set; }

    internal event Action<FolderEntry>? ShowInMapRequested;
    internal event Action<FolderEntry>? OpenFolderRequested;

    /// <summary>Adds "Show in map" to scanned folders, once per list item or paragraph even when the text repeats the path.</summary>
    private sealed class FolderLinks(Func<string, FolderEntry?> find, Action<FolderEntry> show, Action<FolderEntry> open)
    {
        private readonly HashSet<FolderEntry> _linked = [];
        private readonly List<(WpfInline Path, FolderEntry Folder)> _pending = [];

        public void StartItem() => _linked.Clear();

        public WpfInline Path(Run path)
        {
            if (find(path.Text) is not { } folder) return path;
            var link = new Hyperlink(path)
            {
                ToolTip = $"Open {folder.Path} in the default folder app"
            };
            AutomationProperties.SetName(link, $"Open {folder.Path} in the default folder app");
            link.Click += (_, _) => open(folder);
            if (_linked.Add(folder)) _pending.Add((link, folder));
            return link;
        }

        /// <summary>One folder is linked after the whole line, so its size stays next to its path. Several are linked where they are named.</summary>
        public void Place(Paragraph paragraph)
        {
            foreach (var (path, folder) in _pending)
            {
                var link = new Span(new Run("  ")) { FontWeight = FontWeights.Normal, FontStyle = FontStyles.Normal };
                link.Inlines.Add(Link(folder));
                if (_pending.Count == 1) paragraph.Inlines.Add(link);
                else path.SiblingInlines.InsertAfter(path, link);
            }
            _pending.Clear();
        }

        private Hyperlink Link(FolderEntry folder)
        {
            var link = new Hyperlink(new Run("Show in map"))
            {
                FontSize = 12, ToolTip = "Select this folder in the map and table. Nothing is sent or changed."
            };
            link.SetResourceReference(TextElement.ForegroundProperty, "LinkBrush");
            AutomationProperties.SetName(link, $"Show {folder.Path} in map");
            link.Click += (_, _) => show(folder);
            return link;
        }
    }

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
        Document = CreateDocument(markdown, FindFolder is { } find
            ? new(find, folder => ShowInMapRequested?.Invoke(folder), folder => OpenFolderRequested?.Invoke(folder)) : null);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (revision != _revision) return;
            var current = FindScrollViewer(this);
            if (following) current?.ScrollToEnd();
            else current?.ScrollToVerticalOffset(previousOffset);
        });
    }

    internal static FlowDocument CreateDocument(string markdown) => CreateDocument(markdown, null);

    private static FlowDocument CreateDocument(string markdown, FolderLinks? links)
    {
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Segoe UI"), FontSize = 13.5, TextAlignment = TextAlignment.Left,
            PagePadding = new Thickness(0, 0, 12, 0), ColumnWidth = double.PositiveInfinity,
            IsHyphenationEnabled = false
        };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "ForegroundBrush");
        try
        {
            AppendBlocks(document.Blocks, Markdig.Markdown.Parse(markdown, Pipeline), links);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Markdig rejects pathologically nested input; show the response verbatim instead of failing.
            document.Blocks.Clear();
            document.Blocks.Add(new Paragraph(new Run(markdown)) { Margin = new Thickness(0), LineHeight = 19 });
        }
        return document;
    }

    private static void AppendBlocks(BlockCollection target, ContainerBlock source, FolderLinks? links, bool inList = false)
    {
        foreach (var block in source)
        {
            if (!inList) links?.StartItem();
            switch (block)
            {
                case HeadingBlock heading:
                    var title = Paragraph(heading.Inline, links);
                    title.FontSize = heading.Level switch { 1 => 19, 2 => 15.5, _ => 14 };
                    title.FontWeight = FontWeights.SemiBold;
                    title.LineHeight = title.FontSize * 1.3;
                    title.Margin = new Thickness(0, target.Count == 0 ? 0 : 12, 0, 3);
                    target.Add(title);
                    break;
                case ParagraphBlock paragraph:
                    target.Add(Paragraph(paragraph.Inline, links));
                    break;
                case ListBlock list:
                    var bullets = new System.Windows.Documents.List
                    {
                        MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                        Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(18, 0, 0, 0), MarkerOffset = 6
                    };
                    if (list.IsOrdered && int.TryParse(list.OrderedStart, out int start) && start > 0)
                        bullets.StartIndex = start;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var listItem = new ListItem { Margin = new Thickness(0, 0, 0, 3) };
                        if (!inList) links?.StartItem();
                        AppendBlocks(listItem.Blocks, item, links, inList: true);
                        // Tight lists: paragraphs inside items should not add their own spacing.
                        foreach (var inner in listItem.Blocks.OfType<Paragraph>()) inner.Margin = new Thickness(0);
                        bullets.ListItems.Add(listItem);
                    }
                    target.Add(bullets);
                    break;
                case CodeBlock code:
                    var codeParagraph = new Paragraph(new Run(code.Lines.ToString()))
                    {
                        FontFamily = new FontFamily("Consolas"), FontSize = 12,
                        Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6), LineHeight = 17
                    };
                    codeParagraph.SetResourceReference(TextElement.ForegroundProperty, "CodeTextBrush");
                    codeParagraph.SetResourceReference(TextElement.BackgroundProperty, "CodeBackgroundBrush");
                    target.Add(codeParagraph);
                    break;
                case MdTable table:
                    target.Add(RenderTable(table, links));
                    break;
                case QuoteBlock quote:
                    var section = new Section { Margin = new Thickness(10, 0, 0, 6) };
                    section.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
                    AppendBlocks(section.Blocks, quote, links, inList);
                    target.Add(section);
                    break;
                case ThematicBreakBlock:
                    var rule = new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 2, 0, 8) };
                    rule.SetResourceReference(WpfBlock.BorderBrushProperty, "BorderBrush");
                    target.Add(rule);
                    break;
                case HtmlBlock html:
                    // Treat all model output as text. Never interpret HTML or load its referenced assets.
                    target.Add(new Paragraph(new Run(html.Lines.ToString())) { Margin = new Thickness(0, 0, 0, 6), LineHeight = 19 });
                    break;
                case ContainerBlock container:
                    AppendBlocks(target, container, links, inList);
                    break;
            }
        }
    }

    private static Paragraph Paragraph(ContainerInline? source, FolderLinks? links)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 6), LineHeight = 19 };
        if (source is not null) AppendInlines(paragraph.Inlines, source, links);
        links?.Place(paragraph);
        return paragraph;
    }

    private static void AppendInlines(InlineCollection target, ContainerInline source, FolderLinks? links)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    var codeRun = new Run(code.Content) { FontFamily = new FontFamily("Consolas"), FontSize = 12 };
                    codeRun.SetResourceReference(TextElement.ForegroundProperty, "CodeTextBrush");
                    target.Add(links?.Path(codeRun) ?? codeRun);
                    break;
                case EmphasisInline emphasis:
                    var span = new Span();
                    if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeights.SemiBold;
                    if (emphasis.DelimiterCount is 1 or 3) span.FontStyle = FontStyles.Italic;
                    AppendInlines(span.Inlines, emphasis, links);
                    target.Add(span);
                    break;
                case LineBreakInline line:
                    target.Add(line.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case LinkInline link:
                    // Links and image alt text remain selectable text, never live URIs or images.
                    var label = new Span();
                    AppendInlines(label.Inlines, link, links);
                    target.Add(label);
                    break;
                case AutolinkInline link:
                    target.Add(new Run(link.Url));
                    break;
                case HtmlInline html:
                    target.Add(new Run(html.Tag));
                    break;
                case ContainerInline container:
                    AppendInlines(target, container, links);
                    break;
            }
        }
    }

    private static WpfBlock RenderTable(MdTable source, FolderLinks? links)
    {
        var table = new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 16), FontSize = 12 };
        var group = new TableRowGroup();
        foreach (var row in source.OfType<MdTableRow>())
        {
            var result = new System.Windows.Documents.TableRow();
            foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
            {
                var resultCell = new System.Windows.Documents.TableCell
                {
                    Padding = new Thickness(6), BorderThickness = new Thickness(0, 0, 0, 1)
                };
                resultCell.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "BorderBrush");
                if (row.IsHeader)
                {
                    resultCell.FontWeight = FontWeights.SemiBold;
                    resultCell.SetResourceReference(TextElement.BackgroundProperty, "CodeBackgroundBrush");
                }
                AppendBlocks(resultCell.Blocks, cell, links);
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
