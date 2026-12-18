using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskVibe;

/// <summary>Lays out equally sized cards in as many columns as fit, so every group aligns to the same grid.</summary>
public sealed class CardPanel : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(nameof(MinItemWidth), typeof(double),
        typeof(CardPanel), new FrameworkPropertyMetadata(360d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(nameof(Spacing), typeof(double),
        typeof(CardPanel), new FrameworkPropertyMetadata(16d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(nameof(MaxColumns), typeof(int),
        typeof(CardPanel), new FrameworkPropertyMetadata(int.MaxValue, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public double Spacing { get => (double)GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }
    /// <summary>Caps the column count so a row is not left with empty slots when groups are small.</summary>
    public int MaxColumns { get => (int)GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }

    private (int Columns, double ItemWidth) ColumnsFor(double width)
    {
        int columns = Math.Clamp((int)((width + Spacing) / (MinItemWidth + Spacing)), 1, Math.Max(1, MaxColumns));
        return (columns, Math.Max(0, (width - Spacing * (columns - 1)) / columns));
    }

    protected override Size MeasureOverride(Size available)
    {
        double width = double.IsInfinity(available.Width) ? MinItemWidth : available.Width;
        var (columns, itemWidth) = ColumnsFor(width);
        double height = 0, row = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            InternalChildren[i].Measure(new Size(itemWidth, double.PositiveInfinity));
            row = Math.Max(row, InternalChildren[i].DesiredSize.Height);
            if ((i + 1) % columns != 0 && i != InternalChildren.Count - 1) continue;
            height += row + (i + 1 > columns ? Spacing : 0);
            row = 0;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columns, itemWidth) = ColumnsFor(finalSize.Width);
        double y = 0;
        for (int start = 0; start < InternalChildren.Count; start += columns)
        {
            int end = Math.Min(start + columns, InternalChildren.Count);
            double row = 0;
            for (int i = start; i < end; i++) row = Math.Max(row, InternalChildren[i].DesiredSize.Height);
            for (int i = start; i < end; i++)
                InternalChildren[i].Arrange(new Rect((i - start) * (itemWidth + Spacing), y, itemWidth, row));
            y += row + Spacing;
        }
        return finalSize;
    }
}

/// <summary>Capacity bar in the style of File Explorer: used space fills the track, a pill marks the free share.</summary>
public sealed class UsageBar : FrameworkElement
{
    private const double BarHeight = 8;
    public static readonly DependencyProperty UsedPercentProperty = Register<double>(nameof(UsedPercent), 0d);
    public static readonly DependencyProperty LabelProperty = Register<string>(nameof(Label), "");
    public static readonly DependencyProperty FillProperty = Register<Brush?>(nameof(Fill), null);
    public static readonly DependencyProperty TrackProperty = Register<Brush?>(nameof(Track), null);
    public static readonly DependencyProperty PillBackgroundProperty = Register<Brush?>(nameof(PillBackground), null);
    public static readonly DependencyProperty PillForegroundProperty = Register<Brush?>(nameof(PillForeground), null);
    public static readonly DependencyProperty IsWarningProperty = Register<bool>(nameof(IsWarning), false);

    public double UsedPercent { get => (double)GetValue(UsedPercentProperty); set => SetValue(UsedPercentProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public Brush? PillBackground { get => (Brush?)GetValue(PillBackgroundProperty); set => SetValue(PillBackgroundProperty, value); }
    public Brush? PillForeground { get => (Brush?)GetValue(PillForegroundProperty); set => SetValue(PillForegroundProperty, value); }
    public bool IsWarning { get => (bool)GetValue(IsWarningProperty); set => SetValue(IsWarningProperty, value); }

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(UsageBar),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override Size MeasureOverride(Size available) => new(double.IsInfinity(available.Width) ? 200 : available.Width, 22);

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width < 1 || height < 1) return;
        var track = new Rect(0, (height - BarHeight) / 2, width, BarHeight);
        dc.DrawRoundedRectangle(Track, null, track, BarHeight / 2, BarHeight / 2);
        double used = Math.Clamp(UsedPercent, 0, 100) / 100;
        var fill = new Rect(track.X, track.Y, width * used, BarHeight);
        if (fill.Width > 0)
        {
            var shape = new RectangleGeometry(fill, BarHeight / 2, BarHeight / 2);
            dc.DrawGeometry(Fill, null, shape);
            if (IsWarning)
            {
                // Hatching keeps the warning distinguishable without relying on color alone.
                dc.PushClip(shape);
                var stripe = new Pen(new SolidColorBrush(Color.FromArgb(70, 0, 0, 0)), 2);
                for (double x = fill.Left - BarHeight; x < fill.Right; x += 6)
                    dc.DrawLine(stripe, new Point(x, fill.Bottom), new Point(x + BarHeight, fill.Top));
                dc.Pop();
            }
        }
        if (string.IsNullOrEmpty(Label)) return;
        var text = new FormattedText(Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 11,
            PillForeground ?? Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double pillWidth = text.Width + 16, pillHeight = Math.Min(height, 20);
        double left = Math.Clamp(width * used - pillWidth / 2, 0, Math.Max(0, width - pillWidth));
        var pill = new Rect(left, (height - pillHeight) / 2, pillWidth, pillHeight);
        dc.DrawRoundedRectangle(PillBackground ?? Fill, null, pill, pillHeight / 2, pillHeight / 2);
        dc.DrawText(text, new Point(pill.X + 8, pill.Y + (pillHeight - text.Height) / 2));
    }
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag && flag != Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
