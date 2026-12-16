using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ScreenTranslator.Services;

namespace ScreenTranslator.UI;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _hideTimer;
    private bool _hiding;

    public ToastWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.1) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            AnimateOutAndHide();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.MakeToolAndNoActivate(hwnd);
        NativeMethods.ExcludeFromCapture(hwnd);
    }

    public void ShowMessage(string message, bool isError = false, int durationMs = 2100)
    {
        _hiding = false;
        MessageText.Text = message;

        bool isSuccess = !isError && (message.StartsWith("Скопировано") || message.StartsWith("Готово") || message.StartsWith("Настройки") || message.Contains("включён"));
        var accent = isError
            ? System.Windows.Media.Color.FromRgb(0xFB, 0x71, 0x85)
            : isSuccess
                ? System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99)
                : System.Windows.Media.Color.FromRgb(0x67, 0xE8, 0xF9);

        Dot.Fill = new SolidColorBrush(accent);
        DotGlow.Color = accent;

        var borderGrad = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 1) };
        if (isError)
        {
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xA0, 0xFB, 0x71, 0x85), 0));
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x70, 0xF4, 0x3F, 0x5E), 1));
        }
        else if (isSuccess)
        {
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0xA0, 0x6E, 0xE7, 0xB7), 0));
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x90, 0x7D, 0xD3, 0xFC), 1));
        }
        else
        {
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x98, 0xBA, 0xE6, 0xFD), 0));
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x98, 0xDD, 0xD6, 0xFE), 0.5));
            borderGrad.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0x88, 0xFB, 0xCF, 0xE8), 1));
        }
        RootCard.BorderBrush = borderGrad;

        if (!IsVisible) Show();
        UpdateLayout();

        var work = SystemParameters.WorkArea;
        Left = work.Right - ActualWidth - 10;
        Top = work.Bottom - ActualHeight - 10;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootCard.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });

        _hideTimer.Stop();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        _hideTimer.Start();
    }

    private void AnimateOutAndHide()
    {
        if (_hiding) return;
        _hiding = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_hiding) Hide();
        };
        RootCard.BeginAnimation(OpacityProperty, fade);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
    }
}
