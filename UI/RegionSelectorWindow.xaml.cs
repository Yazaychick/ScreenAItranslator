using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenTranslator.Services;

namespace ScreenTranslator.UI;

public sealed record SelectedRegionResult(Rect DipBounds, Rectangle PhysicalBounds);

public partial class RegionSelectorWindow : Window
{
    private bool _isDragging;
    private System.Windows.Point _startPoint;
    private Rect _currentDipRect;

    public SelectedRegionResult? Result { get; private set; }

    public RegionSelectorWindow(bool copyTextMode = false, string uiLanguage = "ru")
    {
        InitializeComponent();

        HintText.Text = UiStrings.Get(uiLanguage, copyTextMode ? "select_copy" : "select_translate");
        HintCancelText.Text = UiStrings.Get(uiLanguage, "select_cancel");

        if (copyTextMode)
        {
            var emerald = System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81);
            var emeraldBrush = new SolidColorBrush(emerald);
            SelectionBorder.BorderBrush = emeraldBrush;
            SelectionBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0x10, 0xB9, 0x81));
            if (SelectionBorder.Effect is System.Windows.Media.Effects.DropShadowEffect dse)
                dse.Color = emerald;
            SizeBadge.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x70, 0x10, 0xB9, 0x81));
            HintDot.Fill = emeraldBrush;
        }

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        Loaded += (_, _) =>
        {
            UpdateScrim(Rect.Empty);
            Activate();
            Focus();
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            ScrimPath.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
            HintPill.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
            HintSlide.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.MakeToolWindow(hwnd);
        NativeMethods.ExcludeFromCapture(hwnd);
    }

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Result = null;
            Close();
        }
    }

    private void OnMouseRightDown(object sender, MouseButtonEventArgs e)
    {
        Result = null;
        Close();
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _startPoint = e.GetPosition(RootGrid);
        _currentDipRect = new Rect(_startPoint, new System.Windows.Size(0, 0));
        SelectionBorder.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        CaptureMouse();
        UpdateSelectionVisuals(_currentDipRect);
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;
        var pos = e.GetPosition(RootGrid);
        double x = Math.Min(_startPoint.X, pos.X);
        double y = Math.Min(_startPoint.Y, pos.Y);
        double w = Math.Abs(pos.X - _startPoint.X);
        double h = Math.Abs(pos.Y - _startPoint.Y);
        _currentDipRect = new Rect(x, y, w, h);
        UpdateSelectionVisuals(_currentDipRect);
    }

    private void OnMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();

        if (_currentDipRect.Width < 14 || _currentDipRect.Height < 12)
        {
            Result = null;
            Close();
            return;
        }

        var topLeftPhys = PointToScreen(new System.Windows.Point(_currentDipRect.Left, _currentDipRect.Top));
        var botRightPhys = PointToScreen(new System.Windows.Point(_currentDipRect.Right, _currentDipRect.Bottom));

        var physRect = new Rectangle(
            (int)Math.Round(topLeftPhys.X),
            (int)Math.Round(topLeftPhys.Y),
            Math.Max(2, (int)Math.Round(botRightPhys.X - topLeftPhys.X)),
            Math.Max(2, (int)Math.Round(botRightPhys.Y - topLeftPhys.Y)));

        // Вычисляем DIP-координаты строго из тех же физических точек — гарантирует 0 px смещения на любом DPI и мультимониторе
        var source = PresentationSource.FromVisual(this);
        Rect screenDipRect;
        if (source?.CompositionTarget is not null)
        {
            var fromDev = source.CompositionTarget.TransformFromDevice;
            var dipTL = fromDev.Transform(topLeftPhys);
            var dipBR = fromDev.Transform(botRightPhys);
            screenDipRect = new Rect(dipTL, dipBR);
        }
        else
        {
            screenDipRect = new Rect(
                Left + _currentDipRect.Left,
                Top + _currentDipRect.Top,
                _currentDipRect.Width,
                _currentDipRect.Height);
        }

        Result = new SelectedRegionResult(screenDipRect, physRect);
        Close();
    }

    private void UpdateSelectionVisuals(Rect rect)
    {
        Canvas.SetLeft(SelectionBorder, rect.Left);
        Canvas.SetTop(SelectionBorder, rect.Top);
        SelectionBorder.Width = Math.Max(1, rect.Width);
        SelectionBorder.Height = Math.Max(1, rect.Height);

        var p1 = PointToScreen(new System.Windows.Point(rect.Left, rect.Top));
        var p2 = PointToScreen(new System.Windows.Point(rect.Right, rect.Bottom));
        SizeText.Text = $"{Math.Abs((int)(p2.X - p1.X))} × {Math.Abs((int)(p2.Y - p1.Y))}";

        double badgeTop = rect.Top >= 30 ? rect.Top - 28 : rect.Bottom + 6;
        Canvas.SetLeft(SizeBadge, rect.Left);
        Canvas.SetTop(SizeBadge, badgeTop);

        UpdateScrim(rect);
    }

    private void UpdateScrim(Rect hole)
    {
        var full = new RectangleGeometry(new Rect(0, 0, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height));
        if (hole.Width > 1 && hole.Height > 1)
        {
            var inner = new RectangleGeometry(hole, 4, 4);
            ScrimPath.Data = new CombinedGeometry(GeometryCombineMode.Exclude, full, inner);
        }
        else
        {
            ScrimPath.Data = full;
        }
    }
}
