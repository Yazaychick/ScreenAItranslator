using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

namespace ScreenTranslator.UI;

public partial class TranslationOverlayWindow : Window
{
    private readonly ScreenCaptureService _capture;
    private readonly OcrService _ocr;
    private readonly TranslationService _translator;
    private readonly SmartContextService _smartContext;
    private readonly FontStyleService _fontStyles;
    private readonly Func<AppConfig> _getConfig;
    private readonly Action<string, bool>? _notify;
    private readonly bool _allowCaptureForDemo;

    private IntPtr _ownHwnd;
    private IntPtr _targetWindowHwnd;
    private IntPtr _foregroundHook;
    private IntPtr _minimizeHook;
    private NativeMethods.WinEventDelegate? _winEventDelegate;

    private WindowContextInfo? _windowContext;
    private Rectangle _watchPhysicalRect;
    private double _watchDipWidth;
    private double _watchDipHeight;
    private NativeMethods.RECT _targetWindowLastRect;
    private bool _hasTargetWindowRect;
    private List<TextOverlayBlock> _currentBlocks = new();
    private volatile ScreenCaptureService.VerticalStrip? _baselineStrip;
    private volatile bool _scrollRetranslatePending;
    private volatile bool _hasRenderedContent;
    private long _lastWheelTimestampMs;
    private readonly System.Diagnostics.Stopwatch _sessionClock = System.Diagnostics.Stopwatch.StartNew();
    private bool _rawInputRegistered;
    private bool _isActiveSession;
    private bool _hiddenBecauseOtherApp;
    private bool _cornerHovered;

    private CancellationTokenSource? _oneshotCts;
    private CancellationTokenSource? _watcherCts;
    private CancellationTokenSource? _activeOcrCts;

    /// <summary>Для автотестов: число отрисованных плашек прямо сейчас.</summary>
    public int RenderedBlockCount => BlocksCanvas.Children.Count;

    /// <summary>Для автотестов: прямоугольники всех отрисованных плашек (для проверки 0 наложений).</summary>
    public List<Rect> GetRenderedPatchRectsDip()
    {
        var list = new List<Rect>(BlocksCanvas.Children.Count);
        foreach (UIElement child in BlocksCanvas.Children)
        {
            if (child is FrameworkElement fe && fe.Visibility == Visibility.Visible)
            {
                double x = Canvas.GetLeft(fe); if (double.IsNaN(x)) x = 0;
                double y = Canvas.GetTop(fe); if (double.IsNaN(y)) y = 0;
                double w = fe.ActualWidth > 0 ? fe.ActualWidth : (double.IsNaN(fe.Width) ? 0 : fe.Width);
                double h = fe.ActualHeight > 0 ? fe.ActualHeight : (double.IsNaN(fe.Height) ? 0 : fe.Height);
                list.Add(new Rect(x, y, w, h));
            }
        }
        return list;
    }

    public TranslationOverlayWindow(
        ScreenCaptureService capture,
        OcrService ocr,
        TranslationService translator,
        SmartContextService smartContext,
        FontStyleService fontStyles,
        Func<AppConfig> getConfig,
        Action<string, bool>? notify = null,
        bool allowCaptureForDemo = false)
    {
        InitializeComponent();
        _capture = capture;
        _ocr = ocr;
        _translator = translator;
        _smartContext = smartContext;
        _fontStyles = fontStyles;
        _getConfig = getConfig;
        _notify = notify;
        _allowCaptureForDemo = allowCaptureForDemo;

        Closed += (_, _) =>
        {
            if (_rawInputRegistered)
            {
                NativeMethods.UnregisterRawMouseWheel();
                _rawInputRegistered = false;
            }
            UninstallWindowHooks();
            StopWatcherLoop();
            CancelInFlightOcr();
            _oneshotCts?.Cancel();
            _oneshotCts?.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _ownHwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.MakeToolAndNoActivate(_ownHwnd);
        if (!_allowCaptureForDemo)
            NativeMethods.ExcludeFromCapture(_ownHwnd);

        var source = HwndSource.FromHwnd(_ownHwnd);
        source?.AddHook(WndProc);

        _rawInputRegistered = NativeMethods.RegisterRawMouseWheel(_ownHwnd);

        if (!_allowCaptureForDemo)
            InstallWindowHooks();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST)
        {
            int screenX = (short)(lParam.ToInt64() & 0xFFFF);
            int screenY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

            if (IsPointOverCornerControls(screenX, screenY))
                return IntPtr.Zero;

            handled = true;
            return new IntPtr(NativeMethods.HTTRANSPARENT);
        }

        // Мгновенный (0 мс!) перехват колёсика мыши через официальный Windows Raw Input:
        // как только пользователь начал крутить колёсико над областью — мгновенно прячем старый перевод,
        // чтобы он НИ НА ОДНУ МИЛЛИСЕКУНДУ не «плавал» поверх уезжающего текста!
        if (msg == NativeMethods.WM_INPUT && _isActiveSession && !_hiddenBecauseOtherApp && IsVisible)
        {
            if (NativeMethods.IsRawMouseWheelEvent(lParam) && IsCursorNearWatchOrTarget())
            {
                OnInstantScrollDetected();
            }
        }

        return IntPtr.Zero;
    }

    private bool IsCursorNearWatchOrTarget()
    {
        if (!NativeMethods.GetCursorPos(out var pt))
            return true;

        var r = _watchPhysicalRect;
        if (pt.X >= r.Left - 80 && pt.X <= r.Right + 80 && pt.Y >= r.Top - 80 && pt.Y <= r.Bottom + 80)
            return true;

        if (_hasTargetWindowRect)
        {
            var tr = _targetWindowLastRect;
            if (pt.X >= tr.Left && pt.X <= tr.Right && pt.Y >= tr.Top && pt.Y <= tr.Bottom)
                return true;
        }

        return false;
    }

    private void OnInstantScrollDetected()
    {
        Interlocked.Exchange(ref _lastWheelTimestampMs, _sessionClock.ElapsedMilliseconds);
        _scrollRetranslatePending = true;
        _baselineStrip = null;
        CancelInFlightOcr();

        if (_hasRenderedContent)
            ClearRenderedBlocksUi();
    }

    private void CancelInFlightOcr()
    {
        try { _activeOcrCts?.Cancel(); } catch { }
    }

    private bool IsPointOverCornerControls(int physX, int physY)
    {
        try
        {
            if (!IsVisible || CornerControls.ActualWidth <= 0) return false;
            var tl = CornerControls.PointToScreen(new System.Windows.Point(0, 0));
            var br = CornerControls.PointToScreen(new System.Windows.Point(CornerControls.ActualWidth, CornerControls.ActualHeight));
            return physX >= tl.X - 4 && physX <= br.X + 4 && physY >= tl.Y - 4 && physY <= br.Y + 4;
        }
        catch
        {
            return false;
        }
    }

    private void InstallWindowHooks()
    {
        if (_foregroundHook != IntPtr.Zero) return;
        _winEventDelegate = OnWinEvent;
        _foregroundHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventDelegate,
            0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);

        _minimizeHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_MINIMIZESTART,
            NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero,
            _winEventDelegate,
            0, 0,
            NativeMethods.WINEVENT_OUTOFCONTEXT);
    }

    private void UninstallWindowHooks()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        if (_minimizeHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_minimizeHook);
            _minimizeHook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_isActiveSession || _targetWindowHwnd == IntPtr.Zero) return;
        Dispatcher.InvokeAsync(SyncVisibilityWithTargetWindow);
    }

    private void SyncVisibilityWithTargetWindow()
    {
        if (!_isActiveSession || _targetWindowHwnd == IntPtr.Zero) return;

        if (!NativeMethods.IsWindow(_targetWindowHwnd))
        {
            CloseOverlay();
            return;
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return; // Игнорируем переходный момент смены фокуса Windows (важно для игр!)
        bool targetMinimized = NativeMethods.IsIconic(_targetWindowHwnd);
        bool targetActive = !targetMinimized && (fg == _targetWindowHwnd || fg == _ownHwnd);

        if (targetActive)
        {
            if (_hiddenBecauseOtherApp)
            {
                _hiddenBecauseOtherApp = false;
                if (!IsVisible) Show();
            }
        }
        else
        {
            if (IsVisible)
            {
                _hiddenBecauseOtherApp = true;
                Hide();
            }
        }
    }

    public void ApplyAppearance(AppConfig config)
    {
        if (_currentBlocks.Count > 0)
            RenderBlocks(_currentBlocks);
    }

    public void PlaceAtRegion(SelectedRegionResult region, IntPtr targetWindowHwnd)
    {
        StopWatcherLoop();
        CancelInFlightOcr();
        _scrollRetranslatePending = false;
        _targetWindowHwnd = targetWindowHwnd;
        _hasTargetWindowRect = targetWindowHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(targetWindowHwnd, out _targetWindowLastRect);
        _windowContext = _smartContext.GetWindowContext(targetWindowHwnd);
        _watchPhysicalRect = region.PhysicalBounds;
        _watchDipWidth = Math.Max(16, region.DipBounds.Width);
        _watchDipHeight = Math.Max(16, region.DipBounds.Height);
        _baselineStrip = null;
        _lockedSessionFontSize = 0;
        ClearRenderedBlocksUi();
        _isActiveSession = true;
        _hiddenBecauseOtherApp = false;

        double vRight = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;

        Left = region.DipBounds.Left;
        Top = region.DipBounds.Top;
        // Обрезаем переведённые плашки строго по границам выделенной области
        BlocksClipHost.Width = _watchDipWidth + 12;
        BlocksClipHost.Height = _watchDipHeight + 4;
        // Минимальный запас справа только под полупрозрачный крестик
        Width = Math.Min(Math.Max(region.DipBounds.Width + 32, 48), Math.Max(48, vRight - Left));
        Height = Math.Min(Math.Max(region.DipBounds.Height + 12, 34), Math.Max(34, vBottom - Top));

        if (!IsVisible) Show();
        UpdateCloseButtonOpacity();

        _ = TranslateOnceAsync();
    }

    private bool ShouldPreferFastWinOcr()
    {
        if (_windowContext is null) return false;
        var profile = _fontStyles.ResolveProfile(_windowContext, null);
        // Для обычных окон Windows (браузеры, Discord, Telegram, Steam, Antigravity, редакторы)
        // встроенный Windows OCR в 8 раз быстрее (~40 мс вместо 380 мс) и почти не ест ОЗУ!
        // Для игр и неизвестных окон сразу идёт нейросеть RapidOCR.
        return profile is FontStyleProfile.ModernUi or FontStyleProfile.CodeTerminal &&
               _fontStyles.IsKnownApp(_windowContext);
    }

    private async Task TranslateOnceAsync()
    {
        _oneshotCts?.Cancel();
        _oneshotCts?.Dispose();
        _oneshotCts = new CancellationTokenSource();
        var ct = _oneshotCts.Token;

        var config = _getConfig();

        try
        {
            byte[]? rawBuf = null;
            bool capturedRaw = _capture.CaptureRawBgra(_watchPhysicalRect, ref rawBuf, out int bmpW, out int bmpH, out int stride);
            if (!capturedRaw || rawBuf is null)
            {
                using var fallbackBmp = _capture.CaptureRegion(_watchPhysicalRect);
                bmpW = fallbackBmp.Width;
                bmpH = fallbackBmp.Height;
                stride = bmpW * 4;
                rawBuf = new byte[stride * bmpH];
                var d = fallbackBmp.LockBits(new Rectangle(0, 0, bmpW, bmpH), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                try { System.Runtime.InteropServices.Marshal.Copy(d.Scan0, rawBuf, 0, rawBuf.Length); }
                finally { fallbackBmp.UnlockBits(d); }
            }

            var capturedStrip = _capture.ComputeVerticalStripFromBgra(rawBuf, stride, bmpW, bmpH);

            var blocks = await _ocr.RecognizeBlocksFromBgraAsync(
                rawBuf, stride, bmpW, bmpH,
                config.ScreenSourceLang,
                config.ScreenTargetLang,
                ct,
                preferFastWinOcr: ShouldPreferFastWinOcr(),
                liveFastResize: false,
                allowRapidFallback: true,
                skipInpaint: config.OverlayBgMode == OverlayBackgroundMode.Transparent);

            if (blocks.Count > 0)
            {
                // Один стабильный перевод без перескока «черновик Турбо → другой вариант ИИ»!
                await _translator.TranslateBlocksAsync(
                    blocks,
                    config.ScreenSourceLang,
                    config.ScreenTargetLang,
                    config,
                    _windowContext,
                    _smartContext,
                    forceTurbo: false,
                    ct: ct);
            }
            else if (!string.IsNullOrWhiteSpace(config.GeminiApiKey))
            {
                using var visionBmp = _capture.CaptureRegion(_watchPhysicalRect);
                var jpeg = _capture.EncodeJpeg(visionBmp, maxDimension: 1280, quality: 80L);
                string ctxBlock = _windowContext is not null
                    ? _smartContext.BuildPromptContext(_windowContext, config.CustomContextInstruction)
                    : string.Empty;

                blocks = await _translator.RecognizeAndTranslateVisionBlocksAsync(
                    visionBmp,
                    jpeg,
                    config.ScreenSourceLang,
                    config.ScreenTargetLang,
                    config,
                    ctxBlock,
                    ct);
            }

            if (ct.IsCancellationRequested) return;

            var validBlocks = blocks.Where(b => !string.IsNullOrWhiteSpace(b.TranslatedText)).ToList();
            if (validBlocks.Count == 0)
            {
                _notify?.Invoke("Нет иностранного текста для перевода", false);
                CloseOverlay();
                return;
            }

            _currentBlocks = validBlocks;

            // В играх 3D-фон за текстом шевелится постоянно — НИКОГДА не отбрасываем перевод из-за движения фона!
            if (!_allowCaptureForDemo)
            {
                if (!_scrollRetranslatePending)
                {
                    _baselineStrip = capturedStrip;
                    RenderBlocks(validBlocks, animateFadeIn: true);
                }
                StartWatcherLoop();
            }
            else
            {
                _baselineStrip = capturedStrip;
                RenderBlocks(validBlocks);
            }

            // Тихий 1-разовый фоновый анализ сцены запускаем ПОСЛЕ показа перевода и ТОЛЬКО для незнакомых окон
            if (config.EngineMode == TranslationEngineMode.Smart &&
                _windowContext is not null &&
                !string.IsNullOrWhiteSpace(config.GeminiApiKey) &&
                !_fontStyles.IsKnownApp(_windowContext))
            {
                using var ctxBmp = _capture.CaptureRegion(_watchPhysicalRect);
                var tinyJpeg = _capture.EncodeJpeg(ctxBmp, maxDimension: 512, quality: 65L);
                _smartContext.EnsureBackgroundSceneSummary(_windowContext, tinyJpeg, config, _translator);
            }
        }
        catch (OperationCanceledException)
        {
            // Отменено новым выделением
        }
        catch (Exception ex)
        {
            _notify?.Invoke($"Ошибка перевода: {ShortErr(ex.Message)}", true);
            CloseOverlay();
        }
    }

    // Фиксированный универсальный шрифт (без попыток копировать шрифт игры)
    private static readonly System.Windows.Media.FontFamily UniversalFont = new("Segoe UI");
    private double _lockedSessionFontSize;

    private void RenderBlocks(List<TextOverlayBlock> blocks, bool animateFadeIn = true)
    {
        BlocksCanvas.Children.Clear();
        _hasRenderedContent = false;
        if (blocks.Count == 0) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        var config = _getConfig();
        var fontFamily = UniversalFont;

        double canvasW = _watchDipWidth > 10 ? _watchDipWidth : (ActualWidth > 10 ? ActualWidth : Width);
        double canvasH = _watchDipHeight > 10 ? _watchDipHeight : (ActualHeight > 10 ? ActualHeight : Height);

        var dipRects = blocks.Select(b => new Rect(
            b.PixelRect.X / dpiX,
            b.PixelRect.Y / dpiY,
            Math.Max(8, b.PixelRect.Width / dpiX),
            Math.Max(8, b.PixelRect.Height / dpiY))).ToList();

        var inkDipRects = blocks.Select(b =>
        {
            var src = b.InkRect.Width >= 4 ? b.InkRect : b.PixelRect;
            return new Rect(
                src.X / dpiX,
                src.Y / dpiY,
                Math.Max(8, src.Width / dpiX),
                Math.Max(8, src.Height / dpiY));
        }).ToList();

        // Жёсткое выравнивание шрифта: либо 1 фиксированный размер из настроек, либо 1 единый базовый размер на всю область
        // (исключение только для реально крупных заголовков >= 1.5x). Никаких скачков и сплющивания букв!
        var (unifiedSizes, unifiedBolds) = ComputeLockedTypography(blocks, dpiY, config);

        // ЕДИНАЯ толщина на всю область (никакого разнобоя Normal / SemiBold на соседних строках!)
        bool anyComplex = blocks.Any(b => b.IsComplexBackground);
        var bgMode = config.OverlayBgMode;
        bool isTransparentOnly = bgMode == OverlayBackgroundMode.Transparent;
        bool isFrostedAlways = bgMode == OverlayBackgroundMode.FrostedGlass;
        var baseFontWeight = (isTransparentOnly || anyComplex) ? FontWeights.SemiBold : FontWeights.Normal;

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (string.IsNullOrWhiteSpace(block.TranslatedText)) continue;

            var r = dipRects[i];
            var inkR = inkDipRects[i];
            var containerDip = block.ContainerRect.Width >= 8
                ? new Rect(
                    block.ContainerRect.X / dpiX,
                    block.ContainerRect.Y / dpiY,
                    block.ContainerRect.Width / dpiX,
                    block.ContainerRect.Height / dpiY)
                : r;

            double lockedFontSize = unifiedSizes[i];
            double origLineStep = (block.LineStepPixelHeight > 10 ? block.LineStepPixelHeight : lockedFontSize * 1.32) / dpiY;

            var fontWeight = (block.IsAllCaps && unifiedBolds[i]) ? FontWeights.Bold : baseFontWeight;
            var typeface = new Typeface(fontFamily, FontStyles.Normal, fontWeight, FontStretches.Normal);

            var fgBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                255, block.ForegroundColor.R, block.ForegroundColor.G, block.ForegroundColor.B));
            fgBrush.Freeze();

            bool hasInpaintPatch = !isTransparentOnly &&
                                   block.InpaintedBgBgra is not null &&
                                   block.InpaintedBgRect.Width >= 6 &&
                                   block.InpaintedBgRect.Height >= 6 &&
                                   !block.IsButtonLike;

            System.Windows.Media.Brush bgBrush;
            if (isTransparentOnly)
            {
                bgBrush = System.Windows.Media.Brushes.Transparent;
            }
            else if (hasInpaintPatch)
            {
                // Слой 1: на градиенте — бесшовный Coons-ластик, на пёстром 3D/видео — размытое стекло из живой сцены!
                var ir = block.InpaintedBgRect;
                var bmpSrc = System.Windows.Media.Imaging.BitmapSource.Create(
                    ir.Width, ir.Height, 96, 96,
                    PixelFormats.Bgra32, null,
                    block.InpaintedBgBgra!, ir.Width * 4);
                bmpSrc.Freeze();

                var eraserImg = new System.Windows.Controls.Image
                {
                    Source = bmpSrc,
                    Width = ir.Width / dpiX,
                    Height = ir.Height / dpiY,
                    Stretch = Stretch.Fill,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(eraserImg, ir.X / dpiX);
                Canvas.SetTop(eraserImg, ir.Y / dpiY);
                BlocksCanvas.Children.Add(eraserImg);

                bgBrush = System.Windows.Media.Brushes.Transparent;
            }
            else if (isFrostedAlways)
            {
                // Режим «Стекло» даже на однотонных окнах — мягкая полупрозрачная подложка в тон фона
                bgBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                    0xDC, block.BackgroundColor.R, block.BackgroundColor.G, block.BackgroundColor.B));
            }
            else
            {
                // Ровный фон (Discord, Telegram, меню, кнопки) — 100% точный цвет фона (невидимая замена как в Roblox!)
                bgBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                    255, block.BackgroundColor.R, block.BackgroundColor.G, block.BackgroundColor.B));
            }

            // Стиль текста: жирный контур ТОЛЬКО в режиме «Прозрачный»,
            // на градиенте/стекле — чистый Segoe UI + мягкая тень, на ровном UI — чистый родной Segoe UI!
            bool useBoldContour = isTransparentOnly;
            bool useSoftShadow = isTransparentOnly || block.IsComplexBackground || isFrostedAlways;

            var wpfAlign = block.Alignment switch
            {
                BlockTextAlignment.Center => TextAlignment.Center,
                BlockTextAlignment.Right => TextAlignment.Right,
                _ => TextAlignment.Left
            };

            // Вычисляем жёсткий непересекаемый коридор со всех сторон (сверху, снизу, справа),
            // чтобы НИ ОДНА плашка физически не могла налезть на соседнюю строку или колонку!
            // На градиенте/в игре цвет меняется сам по себе — не обрезаем строку по ложной «стене» градиента,
            // ограничиваемся только краем области и реальными соседними строками справа!
            double maxRightLimit = (!block.IsButtonLike && block.IsComplexBackground)
                ? canvasW - 4
                : Math.Min(canvasW - 2, Math.Max(r.Right + 6, containerDip.Right));
            double minTopLimit = 0;
            double maxBottomLimit = canvasH - 2;

            for (int j = 0; j < dipRects.Count; j++)
            {
                if (i == j) continue;
                var other = dipRects[j];
                var otherInk = inkDipRects[j];

                bool sameRow = otherInk.Top < inkR.Bottom + 2 && otherInk.Bottom > inkR.Top - 2;
                if (sameRow && other.Left >= r.Right - 4)
                    maxRightLimit = Math.Min(maxRightLimit, other.Left - 5);

                // Проверяем горизонтальное пересечение с учётом возможного расширения плашки вправо
                bool sameColumn = other.Left < maxRightLimit + 4 && other.Right > r.Left - 6;
                if (sameColumn)
                {
                    if (otherInk.Top >= inkR.Bottom - 2)
                    {
                        double mid = (inkR.Bottom + otherInk.Top) * 0.5 - 0.5;
                        maxBottomLimit = Math.Min(maxBottomLimit, Math.Max(inkR.Bottom + 1, mid));
                    }
                    else if (otherInk.Bottom <= inkR.Top + 2)
                    {
                        double mid = (otherInk.Bottom + inkR.Top) * 0.5 + 0.5;
                        minTopLimit = Math.Max(minTopLimit, Math.Min(inkR.Top - 1, mid));
                    }
                }
            }

            if (block.IsButtonLike)
            {
                RenderButtonBlock(block, r, inkR, containerDip, typeface, fgBrush, bgBrush, lockedFontSize, wpfAlign, dpiX, useBoldContour, useSoftShadow);
            }
            else
            {
                bool isSingleLine = block.OriginalLineCount <= 1 && r.Height < (block.LinePixelHeight / dpiY) * 1.55;
                double availWidth = Math.Max(r.Width + 4, maxRightLimit - r.Left);
                double availHeight = Math.Max(inkR.Height + 2, maxBottomLimit - minTopLimit);

                if (isSingleLine)
                {
                    RenderSingleLineBlock(block, r, inkR, availWidth, minTopLimit, maxBottomLimit, typeface, fgBrush, bgBrush, lockedFontSize, wpfAlign, dpiX, useBoldContour, useSoftShadow);
                }
                else
                {
                    RenderMultiLineBlock(block, r, availWidth, availHeight, minTopLimit, maxBottomLimit, origLineStep, typeface, fgBrush, bgBrush, lockedFontSize, wpfAlign, dpiX, useBoldContour, useSoftShadow);
                }
            }
        }

        _hasRenderedContent = BlocksCanvas.Children.Count > 0;
        if (_hasRenderedContent)
        {
            if (animateFadeIn)
            {
                var fade = new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                };
                BlocksCanvas.BeginAnimation(OpacityProperty, fade);
            }
            else
            {
                BlocksCanvas.BeginAnimation(OpacityProperty, null);
                BlocksCanvas.Opacity = 1.0;
            }
        }
    }

    /// <summary>
    /// Намертво фиксирует единый размер и толщину шрифта по всей выделенной области:
    /// - В режиме «Фиксированный» — строго выбранный размер из настроек на всех блоках.
    /// - В режиме «Авто единый» — один ровный базовый размер (целое число px) на все обычные строки,
    ///   и только реально огромные заголовки (>= 1.5x от базы) получают заголовочный размер.
    /// </summary>
    private (double[] Sizes, bool[] Bolds) ComputeLockedTypography(List<TextOverlayBlock> blocks, double dpiY, AppConfig config)
    {
        int n = blocks.Count;
        var sizes = new double[n];
        var bolds = new bool[n];

        if (config.UseFixedFontSize)
        {
            double fixedSize = Math.Clamp(Math.Round(config.FontSize), 11, 26);
            for (int i = 0; i < n; i++)
            {
                sizes[i] = fixedSize;
                bolds[i] = blocks[i].IsButtonLike || (blocks[i].IsAllCaps && blocks[i].IsBold);
            }
            return (sizes, bolds);
        }

        var rawSizes = new double[n];
        for (int i = 0; i < n; i++)
        {
            var b = blocks[i];
            double boxLineH = (b.LinePixelHeight > 10 ? b.LinePixelHeight : 16.0) / dpiY;
            double inkH = (b.InkPixelHeight > 6 ? b.InkPixelHeight : boxLineH * 0.62) / dpiY;
            // Точная калибровка под родной Segoe UI: DBNet-бокс обычно в ~1.48x выше кегля,
            // а реальная высота чернил букв составляет ~0.87x от кегля (или ~0.73x для КАПС).
            double fromBox = boxLineH / 1.48;
            double fromInk = b.IsAllCaps ? inkH / 0.73 : inkH / 0.87;
            double est = fromBox * 0.40 + fromInk * 0.60;
            rawSizes[i] = Math.Clamp(est, 11.0, 34.0);
        }

        // Берём ОДИН глобальный медианный размер по всей выделенной области (округляем до целого px!)
        // И фиксируем его на текущую сессию области, чтобы в играх/LIVE размер шрифта НИКОГДА не прыгал между кадрами!
        var sorted = rawSizes.OrderBy(v => v).ToArray();
        double measuredBase = Math.Clamp(Math.Round(sorted[sorted.Length / 2]), 12.0, 22.0);
        if (_lockedSessionFontSize < 11.0 || Math.Abs(_lockedSessionFontSize - measuredBase) >= 4.0)
            _lockedSessionFontSize = measuredBase;
        double globalBase = _lockedSessionFontSize;

        for (int i = 0; i < n; i++)
        {
            bool isHugeHeading = rawSizes[i] >= globalBase * 1.48;
            if (isHugeHeading)
            {
                sizes[i] = Math.Round(Math.Min(rawSizes[i], globalBase * 1.85));
                bolds[i] = true;
            }
            else
            {
                sizes[i] = globalBase;
                // В обычных строках и списках всегда ровный Normal — жирными остаются только кнопки и КАПС-заголовки
                bolds[i] = blocks[i].IsButtonLike || (blocks[i].IsAllCaps && blocks[i].IsBold);
            }
        }

        return (sizes, bolds);
    }

    private void RenderButtonBlock(
        TextOverlayBlock block,
        Rect r,
        Rect inkR,
        Rect containerDip,
        Typeface typeface,
        System.Windows.Media.Brush fgBrush,
        System.Windows.Media.Brush bgBrush,
        double lockedFontSize,
        TextAlignment alignment,
        double dpiX,
        bool useBoldContour,
        bool useSoftShadow)
    {
        double maxInnerW = Math.Max(r.Width + 4, containerDip.Width - 4);
        double maxInnerH = Math.Max(inkR.Height + 6, containerDip.Height - 2);
        double fontSize = Math.Min(lockedFontSize, Math.Max(11.0, maxInnerH * 0.70));

        // Никакого сплющивания букв (ScaleTransform убран полностью)! Если текст чуть шире кнопки — максимум -1.5px, иначе аккуратное «…»
        var singleM = MeasureText(block.TranslatedText, typeface, fontSize, double.PositiveInfinity, fontSize * 1.15, dpiX);
        if (singleM.Width > maxInnerW - 4 && fontSize > 11.0)
        {
            fontSize = Math.Max(11.0, fontSize - 1.5);
            singleM = MeasureText(block.TranslatedText, typeface, fontSize, double.PositiveInfinity, fontSize * 1.15, dpiX);
        }

        double neededW = Math.Clamp(Math.Max(r.Width + 6, singleM.Width + 8), r.Width + 4, maxInnerW);
        double neededH = Math.Clamp(Math.Max(inkR.Height + 5, singleM.Height + 2), inkR.Height + 4, maxInnerH);

        double centerX = (r.Left + r.Right) * 0.5;
        double centerY = (inkR.Top + inkR.Bottom) * 0.5;
        double left = Math.Clamp(centerX - neededW * 0.5, containerDip.Left + 1, Math.Max(containerDip.Left + 1, containerDip.Right - neededW - 1));
        double top = Math.Clamp(centerY - neededH * 0.5, containerDip.Top + 1, Math.Max(containerDip.Top + 1, containerDip.Bottom - neededH - 1));

        UIElement btnText = CreateOverlayTextElement(
            block.TranslatedText, typeface, fontSize, fontSize * 1.15, alignment,
            wrap: false, fgBrush, block.ForegroundColor, useBoldContour, useSoftShadow, centerHorizontal: true);

        var btnPatch = new Border
        {
            Background = bgBrush,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(2, 0, 2, 0),
            Width = neededW,
            Height = neededH,
            Child = btnText,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(btnPatch, Math.Max(0, left));
        Canvas.SetTop(btnPatch, Math.Max(0, top));
        BlocksCanvas.Children.Add(btnPatch);
    }

    private void RenderSingleLineBlock(
        TextOverlayBlock block,
        Rect r,
        Rect inkR,
        double availWidth,
        double minTopLimit,
        double maxBottomLimit,
        Typeface typeface,
        System.Windows.Media.Brush fgBrush,
        System.Windows.Media.Brush bgBrush,
        double lockedFontSize,
        TextAlignment alignment,
        double dpiX,
        bool useBoldContour,
        bool useSoftShadow)
    {
        double padX = block.IsComplexBackground ? 5 : 2;
        double padY = block.IsComplexBackground ? 2 : 1.0;

        double maxSlotH = Math.Max(inkR.Height + 2, maxBottomLimit - minTopLimit);
        double fontSize = lockedFontSize;
        if (fontSize > maxSlotH - 2 && maxSlotH >= 12)
            fontSize = Math.Max(11.0, Math.Floor(maxSlotH - 2));

        var m = MeasureText(block.TranslatedText, typeface, fontSize, double.PositiveInfinity, fontSize * 1.15, dpiX);
        double left = Math.Max(0, r.Left - padX);
        double maxPatchW = Math.Max(r.Width + padX * 2, availWidth + padX);
        double neededW = Math.Max(r.Width + padX * 2, m.Width + padX * 2 + 2);
        double patchW = Math.Min(maxPatchW, neededW);

        double desiredH = Math.Max(inkR.Height + padY * 2 + 1, m.Height + padY);
        double patchH = Math.Min(desiredH, maxSlotH);

        double centerY = (inkR.Top + inkR.Bottom) * 0.5;
        double top = centerY - patchH * 0.5;
        top = Math.Clamp(top, minTopLimit, Math.Max(minTopLimit, maxBottomLimit - patchH));

        UIElement tb = CreateOverlayTextElement(
            block.TranslatedText, typeface, fontSize, Math.Min(fontSize * 1.15, patchH), alignment,
            wrap: false, fgBrush, block.ForegroundColor, useBoldContour, useSoftShadow, centerHorizontal: false);

        var patch = new Border
        {
            Background = bgBrush,
            CornerRadius = new CornerRadius(block.IsComplexBackground ? 5 : 2),
            Padding = new Thickness(padX, 0, padX, 0),
            Width = patchW,
            Height = patchH,
            Child = tb,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(patch, left);
        Canvas.SetTop(patch, top);
        BlocksCanvas.Children.Add(patch);
    }

    private void RenderMultiLineBlock(
        TextOverlayBlock block,
        Rect r,
        double availWidth,
        double availHeight,
        double minTopLimit,
        double maxBottomLimit,
        double origLineStep,
        Typeface typeface,
        System.Windows.Media.Brush fgBrush,
        System.Windows.Media.Brush bgBrush,
        double lockedFontSize,
        TextAlignment alignment,
        double dpiX,
        bool useBoldContour,
        bool useSoftShadow)
    {
        double padX = block.IsComplexBackground ? 6 : 3;
        double padY = block.IsComplexBackground ? 3 : 1.5;

        double targetBoxW = Math.Min(Math.Max(r.Width + padX * 2, 48), Math.Min(availWidth, r.Width * 1.08 + padX * 2 + 4));
        double innerTextW = Math.Max(24, targetBoxW - padX * 2);

        double top = Math.Clamp(r.Top - padY, minTopLimit, Math.Max(minTopLimit, maxBottomLimit - 14));
        double hardMaxBoxH = Math.Max(r.Height + 2, maxBottomLimit - top);
        double maxTextH = Math.Max(14, hardMaxBoxH - padY * 2);

        double lineStepRatio = Math.Clamp(origLineStep / Math.Max(10, lockedFontSize), 1.15, 1.38);
        double fontSize = FitFontSizeMultiLine(block.TranslatedText, typeface, Math.Max(11.0, lockedFontSize - 1.5), lockedFontSize, innerTextW, maxTextH, lineStepRatio, dpiX);
        double lineHeight = fontSize * lineStepRatio;

        UIElement tb = CreateOverlayTextElement(
            block.TranslatedText, typeface, fontSize, lineHeight, alignment,
            wrap: true, fgBrush, block.ForegroundColor, useBoldContour, useSoftShadow, centerHorizontal: false);

        var patch = new Border
        {
            Background = bgBrush,
            CornerRadius = new CornerRadius(block.IsComplexBackground ? 5 : 2),
            Padding = new Thickness(padX, 1, padX, 1),
            Width = targetBoxW,
            MinHeight = Math.Min(r.Height + padY * 2, hardMaxBoxH),
            MaxHeight = hardMaxBoxH,
            Child = tb,
            IsHitTestVisible = false
        };

        Canvas.SetLeft(patch, Math.Max(0, r.Left - padX));
        Canvas.SetTop(patch, top);
        BlocksCanvas.Children.Add(patch);
    }

    private static UIElement CreateOverlayTextElement(
        string text,
        Typeface typeface,
        double fontSize,
        double lineHeight,
        TextAlignment alignment,
        bool wrap,
        System.Windows.Media.Brush fgBrush,
        System.Drawing.Color fgColor,
        bool useBoldContour,
        bool useSoftShadow,
        bool centerHorizontal)
    {
        if (useBoldContour)
        {
            return new OutlinedTextBlock
            {
                Text = text,
                Fill = fgBrush,
                Stroke = CreateContourBrush(fgColor),
                StrokeThickness = ComputeContourThickness(fontSize),
                FontFamily = typeface.FontFamily,
                FontWeight = typeface.Weight,
                FontSize = fontSize,
                LineHeight = lineHeight,
                TextAlignment = alignment,
                Wrap = wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Effect = CreateCrispTextShadow(fgColor, strong: true)
            };
        }

        var tb = new TextBlock
        {
            Text = text,
            Foreground = fgBrush,
            FontFamily = typeface.FontFamily,
            FontWeight = typeface.Weight,
            FontSize = fontSize,
            LineHeight = lineHeight,
            LineStackingStrategy = wrap ? LineStackingStrategy.BlockLineHeight : LineStackingStrategy.MaxHeight,
            TextAlignment = alignment,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = centerHorizontal ? System.Windows.HorizontalAlignment.Center : System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (useSoftShadow)
            tb.Effect = CreateCrispTextShadow(fgColor, strong: false);

        return tb;
    }

    private static double ComputeContourThickness(double fontSize) =>
        Math.Clamp(fontSize * 0.24, 2.8, 4.6);

    private static System.Windows.Media.Brush CreateContourBrush(System.Drawing.Color fgColor)
    {
        double fgLum = 0.299 * fgColor.R + 0.587 * fgColor.G + 0.114 * fgColor.B;
        var col = fgLum >= 105
            ? System.Windows.Media.Color.FromArgb(0xFA, 0x04, 0x06, 0x0B)
            : System.Windows.Media.Color.FromArgb(0xFA, 0xFA, 0xFC, 0xFF);
        var b = new SolidColorBrush(col);
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Effects.DropShadowEffect CreateCrispTextShadow(System.Drawing.Color fgColor, bool strong)
    {
        double fgLum = 0.299 * fgColor.R + 0.587 * fgColor.G + 0.114 * fgColor.B;
        return new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = strong ? 6.5 : 3.5,
            ShadowDepth = strong ? 1.8 : 1.0,
            Opacity = strong ? 0.88 : 0.72,
            Color = fgLum >= 105 ? System.Windows.Media.Colors.Black : System.Windows.Media.Colors.White
        };
    }

    private static double FitFontSizeSingleLine(string text, Typeface typeface, double minFs, double maxFs, double maxW, double dpiX)
    {
        double lo = minFs, hi = maxFs, best = minFs;
        for (int iter = 0; iter < 9; iter++)
        {
            double mid = (lo + hi) * 0.5;
            var m = MeasureText(text, typeface, mid, double.PositiveInfinity, mid * 1.18, dpiX);
            if (m.Width <= maxW)
            {
                best = mid;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return Math.Round(best * 4.0) / 4.0;
    }

    private static double FitFontSizeMultiLine(
        string text, Typeface typeface, double minFs, double maxFs,
        double innerW, double maxH, double lineStepRatio, double dpiX)
    {
        var checkMax = MeasureText(text, typeface, maxFs, innerW, maxFs * lineStepRatio, dpiX);
        if (checkMax.Height <= maxH) return maxFs;

        double lo = minFs, hi = maxFs, best = minFs;
        for (int iter = 0; iter < 9; iter++)
        {
            double mid = (lo + hi) * 0.5;
            var m = MeasureText(text, typeface, mid, innerW, mid * lineStepRatio, dpiX);
            if (m.Height <= maxH)
            {
                best = mid;
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }
        return Math.Round(best * 4.0) / 4.0;
    }

    private static System.Windows.Size MeasureText(string text, Typeface typeface, double fontSize, double maxWidth, double lineHeight, double pixelsPerDip)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            System.Windows.FlowDirection.LeftToRight,
            typeface,
            fontSize,
            System.Windows.Media.Brushes.White,
            null,
            TextFormattingMode.Display,
            pixelsPerDip)
        {
            LineHeight = lineHeight
        };
        if (!double.IsInfinity(maxWidth) && maxWidth > 10)
            ft.MaxTextWidth = maxWidth;
        return new System.Windows.Size(Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 2, ft.Height);
    }

    private void StartWatcherLoop()
    {
        StopWatcherLoop();
        _watcherCts = new CancellationTokenSource();
        var ct = _watcherCts.Token;

        _ = Task.Factory.StartNew(
            () => RunWatcherLoopAsync(ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void StopWatcherLoop()
    {
        _watcherCts?.Cancel();
        _watcherCts?.Dispose();
        _watcherCts = null;
    }

    private void ClearRenderedBlocksUi()
    {
        _hasRenderedContent = false;
        _currentBlocks.Clear();
        BlocksCanvas.Children.Clear();
    }

    private bool SyncOverlayWithTargetWindowPosition()
    {
        if (!_hasTargetWindowRect || _targetWindowHwnd == IntPtr.Zero) return false;
        if (!NativeMethods.GetWindowRect(_targetWindowHwnd, out var rect)) return false;

        int dxPhys = rect.Left - _targetWindowLastRect.Left;
        int dyPhys = rect.Top - _targetWindowLastRect.Top;
        int dwPhys = (rect.Right - rect.Left) - (_targetWindowLastRect.Right - _targetWindowLastRect.Left);
        int dhPhys = (rect.Bottom - rect.Top) - (_targetWindowLastRect.Bottom - _targetWindowLastRect.Top);

        if (dxPhys == 0 && dyPhys == 0 && dwPhys == 0 && dhPhys == 0) return false;

        _targetWindowLastRect = rect;
        if (dxPhys != 0 || dyPhys != 0)
        {
            _watchPhysicalRect = new Rectangle(
                _watchPhysicalRect.X + dxPhys,
                _watchPhysicalRect.Y + dyPhys,
                _watchPhysicalRect.Width,
                _watchPhysicalRect.Height);

            Dispatcher.InvokeAsync(() =>
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                double dpiX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double dpiY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                Left += dxPhys / dpiX;
                Top += dyPhys / dpiY;
            });
        }

        if (dwPhys != 0 || dhPhys != 0)
        {
            // При ресайзе окна старые координаты больше не точны — сразу чистим
            _baselineStrip = null;
            Dispatcher.InvokeAsync(ClearRenderedBlocksUi);
        }

        return true;
    }

    /// <summary>
    /// Лёгкий цикл слежения за окном и прокруткой (~0.05% CPU, 0% GPU):
    /// 1. Двигает оверлей вслед за перетаскиваемым окном.
    /// 2. При прокрутке колёсиком (WM_INPUT) за 0 мс прячет старый перевод и после остановки переводит свежие строки.
    /// 3. В играх и на статичном экране НЕ трогает перевод и никогда не мигает!
    /// </summary>
    private async Task RunWatcherLoopAsync(CancellationToken ct)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        ScreenCaptureService.VerticalStrip? prevPollStrip = null;
        byte[]? frameBuf = null;
        int stableFrames = 0;
        bool needTranslateAfterSettle = false;

        while (!ct.IsCancellationRequested)
        {
            bool busySettling = _scrollRetranslatePending || needTranslateAfterSettle;
            int delayMs = busySettling ? 16 : 65;

            try
            {
                await Task.Delay(delayMs, ct);

                if (_hiddenBecauseOtherApp)
                {
                    stableFrames = 0;
                    continue;
                }

                if (_watchPhysicalRect.Width < 16 || _watchPhysicalRect.Height < 16)
                    continue;

                // 1. Следим за перемещением/ресайзом целевого окна
                if (SyncOverlayWithTargetWindowPosition())
                {
                    prevPollStrip = null;
                    stableFrames = 0;
                    continue;
                }

                // 2. Если только что крутили колёсико мыши — короткая пауза 80 мс до остановки прокрутки
                if (_scrollRetranslatePending)
                {
                    long sinceWheel = _sessionClock.ElapsedMilliseconds - Interlocked.Read(ref _lastWheelTimestampMs);
                    if (sinceWheel < 80)
                    {
                        prevPollStrip = null;
                        stableFrames = 0;
                        continue;
                    }
                    needTranslateAfterSettle = true;
                }

                if (!_capture.CaptureRawBgra(_watchPhysicalRect, ref frameBuf, out int fw, out int fh, out int fStride) || frameBuf is null)
                    continue;

                var currStrip = _capture.ComputeVerticalStripFromBgra(frameBuf, fStride, fw, fh);

                bool frameStaticFromPrev = prevPollStrip is not null &&
                    _capture.AnalyzeFrameChange(prevPollStrip, currStrip).Kind == ScreenCaptureService.FrameChangeKind.Static;
                prevPollStrip = currStrip;
                stableFrames = frameStaticFromPrev ? Math.Min(stableFrames + 1, 10) : 0;

                // Ловим перетаскивание ползунка скролла (Scrolled), но НИКОГДА не стираем перевод из-за 3D-фона!
                var baseline = _baselineStrip;
                if (baseline is not null && _hasRenderedContent)
                {
                    var vsBaseline = _capture.AnalyzeFrameChange(baseline, currStrip);
                    if (vsBaseline.Kind == ScreenCaptureService.FrameChangeKind.Scrolled)
                    {
                        _baselineStrip = null;
                        await Dispatcher.InvokeAsync(ClearRenderedBlocksUi);
                        needTranslateAfterSettle = true;
                        stableFrames = 0;
                        continue;
                    }
                }

                if (!_scrollRetranslatePending && !needTranslateAfterSettle)
                    continue;

                bool settled = stableFrames >= 2 &&
                    (!_scrollRetranslatePending || (_sessionClock.ElapsedMilliseconds - Interlocked.Read(ref _lastWheelTimestampMs)) >= 80);
                if (!needTranslateAfterSettle || !settled)
                    continue;

                _scrollRetranslatePending = false;
                needTranslateAfterSettle = false;
                long wheelMarkBeforeOcr = Interlocked.Read(ref _lastWheelTimestampMs);
                var ocrFrameStrip = currStrip;

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeOcrCts = linkedCts;

                List<TextOverlayBlock> blocks;
                var config = _getConfig();
                try
                {
                    blocks = await _ocr.RecognizeBlocksFromBgraAsync(
                        frameBuf, fStride, fw, fh,
                        config.ScreenSourceLang,
                        config.ScreenTargetLang,
                        linkedCts.Token,
                        preferFastWinOcr: ShouldPreferFastWinOcr(),
                        liveFastResize: false,
                        allowRapidFallback: true,
                        skipInpaint: config.OverlayBgMode == OverlayBackgroundMode.Transparent);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue;
                }

                if (blocks.Count == 0)
                {
                    _baselineStrip = ocrFrameStrip;
                    if (_hasRenderedContent)
                        await Dispatcher.InvokeAsync(ClearRenderedBlocksUi);
                    continue;
                }

                try
                {
                    await _translator.TranslateBlocksAsync(
                        blocks,
                        config.ScreenSourceLang,
                        config.ScreenTargetLang,
                        config,
                        _windowContext,
                        _smartContext,
                        forceTurbo: true,
                        ct: linkedCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue;
                }

                if (ct.IsCancellationRequested) break;

                if (Interlocked.Read(ref _lastWheelTimestampMs) != wheelMarkBeforeOcr || _scrollRetranslatePending)
                {
                    needTranslateAfterSettle = true;
                    continue;
                }

                var valid = blocks.Where(b => !string.IsNullOrWhiteSpace(b.TranslatedText)).ToList();
                _baselineStrip = ocrFrameStrip;
                prevPollStrip = ocrFrameStrip;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (Interlocked.Read(ref _lastWheelTimestampMs) != wheelMarkBeforeOcr || _scrollRetranslatePending)
                        return;
                    _currentBlocks = valid;
                    if (valid.Count > 0)
                        RenderBlocks(valid, animateFadeIn: true);
                    else
                        ClearRenderedBlocksUi();
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(150, ct).ContinueWith(_ => { });
            }
            finally
            {
                _activeOcrCts = null;
            }
        }
    }

    private void UpdateCloseButtonOpacity()
    {
        double targetCloseOp = _cornerHovered ? 0.98 : 0.60;
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        CloseBtn.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(targetCloseOp, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void OnCornerMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _cornerHovered = true;
        UpdateCloseButtonOpacity();
    }

    private void OnCornerMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _cornerHovered = false;
        UpdateCloseButtonOpacity();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseOverlay();

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            CloseOverlay();
    }

    private void CloseOverlay()
    {
        _isActiveSession = false;
        _hiddenBecauseOtherApp = false;
        _targetWindowHwnd = IntPtr.Zero;
        _hasTargetWindowRect = false;
        _scrollRetranslatePending = false;
        _baselineStrip = null;
        StopWatcherLoop();
        CancelInFlightOcr();
        _oneshotCts?.Cancel();
        ClearRenderedBlocksUi();
        Hide();
    }

    private static string ShortErr(string msg) => msg.Length > 42 ? msg[..42] + "…" : msg;
}
