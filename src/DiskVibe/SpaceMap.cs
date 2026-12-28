using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DiskVibe.Core;

namespace DiskVibe;

public sealed record MapTile(string Name, long Bytes, Brush Color, FolderEntry? Folder)
{
    /// <summary>Tiles drawn inside this tile. Their bytes partition this tile's bytes.</summary>
    public IReadOnlyList<MapTile> Children { get; init; } = [];

    /// <summary>Folders combined into this tile because they are too small to draw on their own.</summary>
    public IReadOnlyList<FolderEntry> Grouped { get; init; } = [];
    public bool HasSingleHugeFile { get; init; }
}

/// <summary>Treemap with at most three folder levels, with each group containing its largest subfolders.</summary>
public sealed class SpaceMap : FrameworkElement
{
    public static readonly string[] Colors = ["#78B8A0", "#8E9DDF", "#D5B06D", "#A68AC9", "#6BAABB", "#C5878E", "#9CAD73", "#7594B8"];
    private const double HeaderHeight = 22;
    private static readonly Brush TileText = Frozen(new SolidColorBrush(Color.FromRgb(18, 30, 34)));
    private IReadOnlyList<MapTile> _tiles = [];
    private readonly List<HitTarget> _hitTargets = [];
    private readonly List<(MapTile Tile, Rect Cell)> _cells = [];
    private readonly DrawingVisual _highlight = new();
    private readonly DrawingVisual _overlay = new();
    private HitTarget? _hovered;
    private FolderEntry? _highlighted;
    public event Action<FolderEntry>? FolderClicked;

    private sealed record HitTarget(Rect Bounds, MapTile Tile, FolderEntry? Folder, string Label);

    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(nameof(LabelBrush), typeof(Brush),
        typeof(SpaceMap), new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Text color for group headers, which sit on translucent frames over the themed background.</summary>
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }

    public static readonly DependencyProperty HaloBrushProperty = DependencyProperty.Register(nameof(HaloBrush), typeof(Brush),
        typeof(SpaceMap), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Drawn around the selection outline so that it stands out against every tile color in both themes.</summary>
    public Brush HaloBrush { get => (Brush)GetValue(HaloBrushProperty); set => SetValue(HaloBrushProperty, value); }

    internal IReadOnlyList<MapTile> Tiles => _tiles;

    /// <summary>The folder outlined on the map: the row selected in the table. A folder without its own tile outlines the group that holds it.</summary>
    internal FolderEntry? Highlighted
    {
        get => _highlighted;
        set
        {
            if (ReferenceEquals(_highlighted, value)) return;
            _highlighted = value;
            DrawHighlight();
        }
    }

    public SpaceMap()
    {
        AddVisualChild(_highlight);
        AddVisualChild(_overlay);
        MouseLeftButtonUp += (_, e) =>
        {
            if (FolderAt(e.GetPosition(this)) is { } folder) FolderClicked?.Invoke(folder);
        };
        MouseMove += (_, e) => SetHover(TargetAt(e.GetPosition(this)));
        MouseLeave += (_, _) => SetHover(null);
    }

    protected override int VisualChildrenCount => 2;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _highlight,
        1 => _overlay,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    public void SetTiles(IReadOnlyList<MapTile> tiles)
    {
        _tiles = tiles.Where(t => t.Bytes > 0).ToArray();
        _cells.Clear();
        InvalidateVisual();
    }

    /// <summary>Returns the folder a click at this point opens: the subfolder under the pointer, otherwise its group's folder.</summary>
    internal FolderEntry? FolderAt(Point point) => TargetAt(point)?.Folder;

    private HitTarget? TargetAt(Point point)
    {
        for (int i = _hitTargets.Count - 1; i >= 0; i--)
            if (_hitTargets[i].Bounds.Contains(point)) return _hitTargets[i];
        return null;
    }

    private void SetHover(HitTarget? target)
    {
        if (ReferenceEquals(target, _hovered)) return;
        _hovered = target;
        Cursor = target?.Folder is null ? Cursors.Arrow : Cursors.Hand;
        ToolTip = target is null ? null
            : $"{target.Label}\n{ByteSize.Format(target.Tile.Bytes)} (logical bytes)"
                + (target.Tile.HasSingleHugeFile ? "\n" + FolderRow.HugeFileHint : "")
                + (target.Tile.Folder?.Git is { } git ? "\n" + git.Description : "")
                + (target.Folder is null ? "" : "\nClick to open");
        using var dc = _overlay.RenderOpen();
        if (target is not null)
        {
            var bounds = target.Bounds;
            bounds.Inflate(-1, -1);
            if (bounds.Width > 0 && bounds.Height > 0) dc.DrawRoundedRectangle(null, new Pen(LabelBrush, 2), bounds, 5, 5);
        }
    }

    private void DrawHighlight()
    {
        using var dc = _highlight.RenderOpen();
        if (_highlighted is not { } folder) return;
        foreach (var (tile, cell) in _cells)
        {
            if (!ReferenceEquals(tile.Folder, folder) && !tile.Grouped.Contains(folder)) continue;
            var area = new Rect(3, 3, Math.Max(0, ActualWidth - 6), Math.Max(0, ActualHeight - 6));
            // Folders too small to draw still get an outline that can be seen.
            var bounds = Deflate(cell, 2);
            double width = Math.Min(area.Width, Math.Max(bounds.Width, 12)), height = Math.Min(area.Height, Math.Max(bounds.Height, 12));
            bounds = new(Math.Clamp(bounds.X, area.Left, area.Right - width), Math.Clamp(bounds.Y, area.Top, area.Bottom - height), width, height);
            dc.DrawRoundedRectangle(null, new Pen(HaloBrush, 6), bounds, 6, 6);
            dc.DrawRoundedRectangle(null, new Pen(LabelBrush, 3), bounds, 6, 6);
            return;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        DrawTiles(dc);
        DrawHighlight();
    }

    private void DrawTiles(DrawingContext dc)
    {
        _hitTargets.Clear();
        _cells.Clear();
        _hovered = null;
        using (_overlay.RenderOpen()) { }
        if (ActualWidth < 1 || ActualHeight < 1 || _tiles.Count == 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var (tile, cell) in Layout(_tiles, new Rect(0, 0, ActualWidth, ActualHeight)))
            DrawCell(dc, tile, cell, 1, null, "", dpi);
    }

    private void DrawCell(DrawingContext dc, MapTile tile, Rect cell, int level, FolderEntry? parent, string parentName, double dpi)
    {
        _cells.Add((tile, cell));
        var rect = Deflate(cell, level == 1 ? 2 : 1);
        if (rect.Width < 1 || rect.Height < 1) return;
        string label = tile.Folder?.Path ?? (level == 1 ? tile.Name : $"{tile.Name} in {parentName}");
        var target = tile.Folder ?? parent;
        var children = level < 3 ? tile.Children.Where(c => c.Bytes > 0).ToArray() : [];
        if (children.Length == 0 || rect.Width < 72 || rect.Height < 60)
        {
            DrawTile(dc, tile, rect, level == 1 ? 6 : 3, target, label, level == 1 ? 13 : 11.5, dpi);
            return;
        }
        var color = tile.Color is SolidColorBrush solid ? solid.Color : System.Windows.Media.Colors.SlateGray;
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(105, color.R, color.G, color.B)), null, rect, 6, 6);
        _hitTargets.Add(new(rect, tile, target, label));
        double badgeWidth = DrawGitBadge(dc, tile.Folder?.Git, rect, dpi);
        var header = Text($"{tile.Name}  {ByteSize.Format(tile.Bytes)}", 12, LabelBrush, rect.Width - 16 - badgeWidth, dpi);
        header.SetFontWeight(FontWeights.SemiBold, 0, tile.Name.Length);
        dc.PushClip(new RectangleGeometry(rect));
        dc.DrawText(header, new Point(rect.X + 8, rect.Y + (HeaderHeight - header.Height) / 2 + 1));
        dc.Pop();
        var inner = new Rect(rect.X + 3, rect.Y + HeaderHeight, rect.Width - 6, rect.Height - HeaderHeight - 3);
        foreach (var (child, childCell) in Layout(children, inner))
            DrawCell(dc, child, childCell, level + 1, target, tile.Name, dpi);
    }

    private void DrawTile(DrawingContext dc, MapTile tile, Rect rect, double radius, FolderEntry? target, string label, double fontSize, double dpi)
    {
        if (rect.Width < 1 || rect.Height < 1) return;
        dc.DrawRoundedRectangle(tile.Color, null, rect, radius, radius);
        _hitTargets.Add(new(rect, tile, target, label));
        if (rect.Width < 44 || rect.Height < 22) return;
        dc.PushClip(new RectangleGeometry(rect));
        double badgeWidth = DrawGitBadge(dc, tile.Folder?.Git, rect, dpi);
        var name = Text(tile.Name, fontSize, TileText, rect.Width - 14 - badgeWidth, dpi);
        name.SetFontWeight(FontWeights.SemiBold);
        dc.DrawText(name, new Point(rect.X + 7, rect.Y + 5));
        if (rect.Height >= fontSize * 3.3)
        {
            var detail = Text(tile.HasSingleHugeFile ? FolderRow.HugeFileLabel : ByteSize.Format(tile.Bytes),
                fontSize - 1, TileText, rect.Width - 14, dpi);
            dc.DrawText(detail, new Point(rect.X + 7, rect.Y + 7 + name.Height));
            if (tile.HasSingleHugeFile && rect.Height >= fontSize * 4.8)
                dc.DrawText(Text(ByteSize.Format(tile.Bytes), fontSize - 1, TileText, rect.Width - 14, dpi),
                    new Point(rect.X + 7, rect.Y + 9 + name.Height + detail.Height));
        }
        dc.Pop();
    }

    private static double DrawGitBadge(DrawingContext dc, GitRepositoryInfo? git, Rect rect, double dpi)
    {
        if (git is null) return 0;
        var label = Text(git.Label, 10, GitBadge.Foreground(git.RemoteStatus), 100, dpi);
        double width = label.Width + 10;
        if (rect.Width < width + 65 || rect.Height < 22) return 0;
        var badge = new Rect(rect.Right - width - 5, rect.Top + 3, width, 16);
        dc.DrawRoundedRectangle(GitBadge.Background(git.RemoteStatus), null, badge, 4, 4);
        dc.DrawText(label, new Point(badge.X + 5, badge.Y + 1));
        return width + 6;
    }

    /// <summary>Balanced binary split: halves the list by bytes and divides the longer side, keeping tiles near square.</summary>
    private static List<(MapTile Tile, Rect Cell)> Layout(IReadOnlyList<MapTile> tiles, Rect bounds)
    {
        var result = new List<(MapTile, Rect)>(tiles.Count);
        Split(tiles, 0, tiles.Count, bounds, result);
        return result;
    }


    private static void Split(IReadOnlyList<MapTile> tiles, int start, int count, Rect bounds, List<(MapTile, Rect)> result)
    {
        if (count == 0 || bounds.Width <= 0 || bounds.Height <= 0) return;
        if (count == 1) { result.Add((tiles[start], bounds)); return; }
        double total = 0, sum = 0;
        for (int i = start; i < start + count; i++) total += tiles[i].Bytes;
        int split = 0;
        while (split < count - 1 && sum < total / 2) sum += tiles[start + split++].Bytes;
        double ratio = total > 0 ? sum / total : 0.5;
        bool horizontal = bounds.Width >= bounds.Height;
        var first = horizontal ? new Rect(bounds.X, bounds.Y, bounds.Width * ratio, bounds.Height)
            : new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height * ratio);
        var second = horizontal ? new Rect(first.Right, bounds.Y, bounds.Width - first.Width, bounds.Height)
            : new Rect(bounds.X, first.Bottom, bounds.Width, bounds.Height - first.Height);
        Split(tiles, start, split, first, result);
        Split(tiles, start + split, count - split, second, result);
    }

    private static Rect Deflate(Rect rect, double amount)
        => new(rect.X + amount, rect.Y + amount, Math.Max(0, rect.Width - 2 * amount), Math.Max(0, rect.Height - 2 * amount));

    private static FormattedText Text(string text, double size, Brush brush, double maxWidth, double dpi)
        => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush, dpi)
        { MaxTextWidth = Math.Max(1, maxWidth), MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
