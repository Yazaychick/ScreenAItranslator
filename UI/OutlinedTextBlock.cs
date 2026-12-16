using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ScreenTranslator.UI;

/// <summary>
/// Лёгкий векторный текст с настоящей жирной внешней обводкой (contour) и чистой заливкой:
/// рисует сначала толстый округлый контур, а поверх — саму букву, поэтому обводка не «съедает» шрифт
/// и текст идеально читается поверх любых пёстрых текстур, игр и видео.
/// </summary>
public sealed class OutlinedTextBlock : FrameworkElement
{
    public string Text { get; set; } = string.Empty;
    public System.Windows.Media.FontFamily FontFamily { get; set; } = new("Segoe UI");
    public FontWeight FontWeight { get; set; } = FontWeights.SemiBold;
    public double FontSize { get; set; } = 14.0;
    public double LineHeight { get; set; } = 18.0;
    public TextAlignment TextAlignment { get; set; } = TextAlignment.Left;
    public TextTrimming TextTrimming { get; set; } = TextTrimming.CharacterEllipsis;
    public bool Wrap { get; set; }
    public System.Windows.Media.Brush Fill { get; set; } = System.Windows.Media.Brushes.White;
    public System.Windows.Media.Brush Stroke { get; set; } = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF5, 0x05, 0x07, 0x0D));
    public double StrokeThickness { get; set; } = 3.2;

    private FormattedText BuildFormattedText(double maxWidth, double maxHeight)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double ppd = dpi.PixelsPerDip > 0 ? dpi.PixelsPerDip : 1.0;

        var ft = new FormattedText(
            Text ?? string.Empty,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyles.Normal, FontWeight, FontStretches.Normal),
            FontSize,
            Fill,
            null,
            TextFormattingMode.Display,
            ppd)
        {
            TextAlignment = TextAlignment,
            Trimming = TextTrimming,
            LineHeight = Math.Max(FontSize * 1.05, LineHeight)
        };

        if (maxWidth > 4 && !double.IsInfinity(maxWidth))
            ft.MaxTextWidth = maxWidth;

        if (!Wrap)
            ft.MaxLineCount = 1;

        if (maxHeight > 4 && !double.IsInfinity(maxHeight))
            ft.MaxTextHeight = maxHeight;

        return ft;
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize)
    {
        double maxW = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : Math.Max(4, availableSize.Width);
        double maxH = double.IsInfinity(availableSize.Height) ? double.PositiveInfinity : Math.Max(4, availableSize.Height);
        var ft = BuildFormattedText(maxW, maxH);
        double w = double.IsInfinity(maxW) ? Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + StrokeThickness : Math.Min(maxW, Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + StrokeThickness);
        double h = Math.Ceiling(ft.Height) + StrokeThickness;
        return new System.Windows.Size(Math.Max(1, w), Math.Max(1, h));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (string.IsNullOrWhiteSpace(Text)) return;

        double maxW = ActualWidth > 4 ? ActualWidth : double.PositiveInfinity;
        double maxH = ActualHeight > 4 ? ActualHeight : double.PositiveInfinity;
        var ft = BuildFormattedText(maxW, maxH);

        double offsetY = ActualHeight > ft.Height ? (ActualHeight - ft.Height) * 0.5 : 0;
        var geometry = ft.BuildGeometry(new System.Windows.Point(0, offsetY));
        if (geometry is null || geometry.IsEmpty()) return;

        var pen = new System.Windows.Media.Pen(Stroke, StrokeThickness)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();

        // 1. Жирный округлый внешний контур
        dc.DrawGeometry(null, pen, geometry);
        // 2. Чистая чёткая заливка букв поверх контура
        dc.DrawGeometry(Fill, null, geometry);
    }
}
