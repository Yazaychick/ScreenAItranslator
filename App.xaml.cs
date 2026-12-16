using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Windows;
using ScreenTranslator.Models;
using ScreenTranslator.Services;
using ScreenTranslator.UI;
using Forms = System.Windows.Forms;

namespace ScreenTranslator;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private ConfigService _configService = null!;
    private AppConfig _config = null!;
    private ScreenCaptureService _captureService = null!;
    private OcrService _ocrService = null!;
    private TranslationService _translationService = null!;
    private SmartContextService _smartContextService = null!;
    private FontStyleService _fontStyleService = null!;
    private ChatTranslateService _chatTranslateService = null!;
    private HotkeyService _hotkeyService = null!;

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _turboMenuItem;
    private Forms.ToolStripMenuItem? _smartMenuItem;
    private Forms.ToolStripMenuItem? _grokMenuItem;
    private Forms.ToolStripMenuItem? _screenActionMenuItem;
    private Forms.ToolStripMenuItem? _chatActionMenuItem;
    private Forms.ToolStripMenuItem? _copyActionMenuItem;
    private Forms.ToolStripMenuItem? _settingsMenuItem;
    private Forms.ToolStripMenuItem? _exitMenuItem;

    private ToastWindow? _toast;
    private RegionSelectorWindow? _selectorWindow;
    private TranslationOverlayWindow? _overlayWindow;
    private SettingsWindow? _settingsWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool demoMode = e.Args.Any(a => a.Equals("--demo-ui", StringComparison.OrdinalIgnoreCase));
        bool selfTestMode = e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase));

        if (!demoMode && !selfTestMode)
        {
            _singleInstanceMutex = new Mutex(true, "ScreenTranslator_SingleInstance_Mutex_v1", out bool createdNew);
            if (!createdNew)
            {
                Shutdown();
                return;
            }
        }

        _configService = new ConfigService();
        _config = _configService.Load();
        _captureService = new ScreenCaptureService();
        _ocrService = new OcrService();
        _translationService = new TranslationService();
        _smartContextService = new SmartContextService();
        _fontStyleService = new FontStyleService();
        _toast = new ToastWindow();

        _chatTranslateService = new ChatTranslateService(
            _translationService,
            _smartContextService,
            () => _config,
            (msg, isErr) => Dispatcher.InvokeAsync(() => _toast?.ShowMessage(msg, isErr)));

        if (selfTestMode)
        {
            _ = RunSelfTestAsync();
            return;
        }

        if (demoMode)
        {
            LaunchDemoUi();
            return;
        }

        _hotkeyService = new HotkeyService();
        _hotkeyService.ScreenHotkeyPressed += OnScreenHotkeyPressed;
        _hotkeyService.ChatHotkeyPressed += OnChatHotkeyPressed;
        _hotkeyService.CopyTextHotkeyPressed += OnCopyTextHotkeyPressed;

        SetupTrayIcon();
        ApplyHotkeys(showToastOnFailure: true);

        // Фоновый прогрев нейросети RapidOCR и сетевых соединений, чтобы первый Alt+Q сработал мгновенно
        _ocrService.WarmUpInBackground();
        _ = _translationService.WarmUpAsync(_config.GeminiApiKey, _config.GetEffectiveXaiApiKey());

        _toast.ShowMessage($"{UiStrings.Get(_config.UiLanguage, "toast_ready")} • {_config.ScreenHotkey.DisplayText}", false, 2400);
    }

    private async Task RunSelfTestAsync()
    {
        var lines = new List<string>();
        try
        {
            using var bmp = new Bitmap(560, 190, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                // Имитируем сложный тёмно-градиентный игровой HUD со смешанным RU + жёлтым + тусклым EN текстом
                using var grad = new LinearGradientBrush(new Rectangle(0, 0, 560, 190), Color.FromArgb(255, 24, 34, 52), Color.FromArgb(255, 42, 24, 48), 25f);
                g.FillRectangle(grad, 0, 0, 560, 190);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var fTitle = new Font("Segoe UI", 18f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
                using var fSmall = new Font("Segoe UI", 14f, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel);
                using var yellow = new SolidBrush(Color.FromArgb(255, 240, 200, 90));
                using var muted = new SolidBrush(Color.FromArgb(255, 175, 185, 205));
                g.DrawString("Русский текст: это не трогать", fSmall, muted, new PointF(16, 14));
                g.DrawString("PRESS E TO INTERACT", fTitle, yellow, new PointF(16, 52));
                g.DrawString("Warning: Low oxygen level detected", fSmall, Brushes.White, new PointF(16, 95));
                g.DrawString("Play", fSmall, Brushes.White, new PointF(16, 138));
                g.DrawString("Settings", fSmall, Brushes.White, new PointF(140, 138));
                g.DrawString("Exit", fSmall, Brushes.White, new PointF(280, 138));
            }

            long ramBeforeMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
            lines.Add($"RAM_IDLE_START: {ramBeforeMb} MB");

            var swOcrCold = System.Diagnostics.Stopwatch.StartNew();
            var blocksCold = await _ocrService.RecognizeBlocksAsync(bmp, "auto", "ru");
            swOcrCold.Stop();
            long ramActiveMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
            lines.Add($"ENGINE: {_ocrService.ActiveEngineName} | RAM_ACTIVE: {ramActiveMb} MB");
            lines.Add($"OCR_COLD ({swOcrCold.ElapsedMilliseconds}ms, count={blocksCold.Count}): {string.Join(" | ", blocksCold.Select(b => b.SourceText))}");

            var swOcrWarm = System.Diagnostics.Stopwatch.StartNew();
            var blocks = await _ocrService.RecognizeBlocksAsync(bmp, "auto", "ru");
            swOcrWarm.Stop();
            lines.Add($"OCR_WARM ({swOcrWarm.ElapsedMilliseconds}ms, count={blocks.Count}): {string.Join(" | ", blocks.Select(b => b.SourceText))}");

            await _translationService.WarmUpAsync(_config.GeminiApiKey);
            var swTurbo = System.Diagnostics.Stopwatch.StartNew();
            await _translationService.TranslateBlocksAsync(blocks, "auto", "ru", _config, forceTurbo: true);
            swTurbo.Stop();
            lines.Add($"TURBO_WARM_BLOCKS ({swTurbo.ElapsedMilliseconds}ms): {string.Join(" | ", blocks.Select(b => b.TranslatedText))}");

            // Проверяем Alt+W (ChatTranslateService) на реальной фразе через Турбо
            var swChat = System.Diagnostics.Stopwatch.StartNew();
            var chatOut = await _translationService.TranslateTextAsync("Привет, погнали на мид", "auto", "en", _config, forceTurbo: true);
            swChat.Stop();
            lines.Add($"CHAT_TURBO ({swChat.ElapsedMilliseconds}ms): {chatOut}");

            // Проверяем трекер прокрутки (как на тёмном сайдбаре пользователя с фиксированной шапкой и списком чатов!)
            using var sbBase = RenderMockSidebar(scrollOffsetY: 0, hoverRow: -1);
            using var sbDown47 = RenderMockSidebar(scrollOffsetY: -47, hoverRow: -1);
            using var sbUp83 = RenderMockSidebar(scrollOffsetY: 83, hoverRow: -1);
            using var sbHover = RenderMockSidebar(scrollOffsetY: 0, hoverRow: 4);
            using var sbOther = RenderMockSidebar(scrollOffsetY: 0, hoverRow: -1, completelyDifferent: true);

            var swScroll = System.Diagnostics.Stopwatch.StartNew();
            var stBase = _captureService.ComputeVerticalStrip(sbBase);
            var stDown = _captureService.ComputeVerticalStrip(sbDown47);
            var stUp = _captureService.ComputeVerticalStrip(sbUp83);
            var stHover = _captureService.ComputeVerticalStrip(sbHover);
            var stOther = _captureService.ComputeVerticalStrip(sbOther);

            var rStatic = _captureService.AnalyzeFrameChange(stBase, stBase);
            var rDown = _captureService.AnalyzeFrameChange(stBase, stDown);
            var rUp = _captureService.AnalyzeFrameChange(stBase, stUp);
            var rHover = _captureService.AnalyzeFrameChange(stBase, stHover);
            var rOther = _captureService.AnalyzeFrameChange(stBase, stOther);
            swScroll.Stop();

            lines.Add($"SCROLL_TEST ({swScroll.ElapsedMilliseconds}ms for 5 frames):");
            lines.Add($"  STATIC: {rStatic.Kind} dy={rStatic.DyPixels}");
            lines.Add($"  DOWN_-47: {rDown.Kind} dy={rDown.DyPixels} band=[{rDown.BandTopPhys}..{rDown.BandBottomPhys}] z={rDown.ZeroDiff:F2} m={rDown.MatchedDiff:F2}");
            lines.Add($"  UP_+83: {rUp.Kind} dy={rUp.DyPixels} band=[{rUp.BandTopPhys}..{rUp.BandBottomPhys}] z={rUp.ZeroDiff:F2} m={rUp.MatchedDiff:F2}");
            lines.Add($"  HOVER_ONLY: {rHover.Kind} dy={rHover.DyPixels} z={rHover.ZeroDiff:F2} ratio={rHover.ChangedRowRatio:F2}");
            lines.Add($"  OTHER_PAGE: {rOther.Kind} dy={rOther.DyPixels} z={rOther.ZeroDiff:F2} m={rOther.MatchedDiff:F2}");

            // Проверяем новую функцию Alt+E (копирование текста с экрана — русский + английский вместе!)
            var swCopy = System.Diagnostics.Stopwatch.StartNew();
            var copiedText = await _ocrService.ExtractRawTextAsync(bmp);
            swCopy.Stop();
            lines.Add($"COPY_TEXT_OCR ({swCopy.ElapsedMilliseconds}ms): {copiedText.Replace("\r\n", " | ").Replace("\n", " | ")}");
        }
        catch (Exception ex)
        {
            lines.Add($"ERROR: {ex}");
        }
        finally
        {
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "selftest.log");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown();
        }
    }

    private static Bitmap RenderMockSidebar(int scrollOffsetY, int hoverRow, bool completelyDifferent = false)
    {
        var bmp = new Bitmap(340, 620, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.FromArgb(255, 26, 28, 37));
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe UI", 13f, System.Drawing.FontStyle.Regular, GraphicsUnit.Pixel);
        using var fg = new SolidBrush(Color.FromArgb(255, 220, 224, 235));
        using var hoverBg = new SolidBrush(Color.FromArgb(255, 44, 48, 62));

        if (completelyDifferent)
        {
            g.Clear(Color.FromArgb(255, 240, 242, 246));
            using var dark = new SolidBrush(Color.FromArgb(255, 25, 28, 36));
            using var big = new Font("Segoe UI", 22f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("Completely Different Page", big, dark, new PointF(20, 120));
            return bmp;
        }

        // Прокручиваемый список (зона Y = 54 .. 575)
        g.SetClip(new Rectangle(0, 54, 340, 521));
        string[] items =
        [
            "Global System Prompt Update", "AI Smart TV Ad Blocking", "YouTube Shorts Autopilot",
            "Optimization For Gaming Laptop", "Opera GX Bridge Plugin Modification", "Open Google NanoBanana Website",
            "Pinterest Account Creation Request", "Session Context Recall", "Zero Ruble Project Ideas",
            "Rockstar Games Launcher GTA V", "Porting PC Game to PS4", "Router Internet Usage",
            "Transfer PKG Files To PS4", "Teardown Crash Troubleshooting", "Teardown FPS Limit to 30",
            "Roblox Place Icons Not Loading", "Configure Voicemod Shortcuts", "Hook The Pit Roblox Game",
            "Local MCP Server With Gemini", "Swarm Command Execution", "Watch Dogs 2 Lossless Scaling",
            "Moon Sweepers Optimization", "Real-Time Screen Translator Idea", "Google Bans For Custom Harnesses"
        ];

        for (int i = 0; i < items.Length; i++)
        {
            int y = 60 + i * 28 + scrollOffsetY;
            if (y < 20 || y > 590) continue;
            if (i == hoverRow) g.FillRectangle(hoverBg, 8, y - 3, 316, 24);
            g.DrawString(items[i], font, fg, new PointF(14, y));
        }

        // Фиксированная шапка и подвал (не скроллятся!)
        g.ResetClip();
        using var headerBg = new SolidBrush(Color.FromArgb(255, 26, 28, 37));
        g.FillRectangle(headerBg, 0, 0, 340, 54);
        g.FillRectangle(headerBg, 0, 575, 340, 45);
        g.DrawString("Plugins", font, fg, new PointF(14, 18));
        g.DrawString("Settings", font, fg, new PointF(14, 588));
        return bmp;
    }

    private void LaunchDemoUi()
    {
        // Точная копия бокового списка чатов со скриншота пользователя (проверяем: без склейки, без лишней жирности, без 3д 3д!)
        var sidebar = new Window
        {
            Title = "Discord — Sidebar Demo",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            Left = 120,
            Top = 80,
            Width = 370,
            Height = 560,
            Topmost = false
        };

        var card = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 28, 37)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14, 16, 14)
        };

        var stack = new System.Windows.Controls.StackPanel();
        var rows = new (string Title, string Age)[]
        {
            ("Global System Prompt Update", "3d"),
            ("AI Smart TV Ad Blocking", "3d"),
            ("Оптимизация GTA V RP Для Ноутбука", "3d"),
            ("Optimization For Gaming Laptop", "3d"),
            ("Nanobanana Official Site Opera GX Bridge", "9d"),
            ("Opera GX Bridge Plugin Modification", "9d"),
            ("Open Google NanoBanana Website", "9d"),
            ("Pinterest Account Creation Request", "9d"),
            ("Session Context Recall", "9d"),
            ("Zero Ruble Project Ideas", "9d"),
            ("/windows-desktop-bridge Следи за загрузкой GTA V Enh...", "9d"),
            ("Rockstar Games Launcher GTA V Monitor", "9d"),
            ("Привет", "10d"),
            ("Opera GX Browser Automation Plugin", "10d"),
            ("Porting PC Game to PS4", "10d"),
            ("Настройка Джойстика в GTA", "10d"),
            ("Transfer PKG Files To PS4", "17d")
        };

        foreach (var (t, age) in rows)
        {
            var g = new System.Windows.Controls.Grid { Margin = new Thickness(0, 5, 0, 5) };
            g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });

            var tb = new System.Windows.Controls.TextBlock
            {
                Text = t,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 224, 235)),
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var ageTb = new System.Windows.Controls.TextBlock
            {
                Text = age,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(140, 146, 165)),
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 12
            };
            System.Windows.Controls.Grid.SetColumn(ageTb, 1);
            g.Children.Add(tb);
            g.Children.Add(ageTb);
            stack.Children.Add(g);
        }

        card.Child = stack;
        sidebar.Content = card;

        sidebar.Loaded += async (_, _) =>
        {
            await Task.Delay(350);
            var tl = sidebar.PointToScreen(new System.Windows.Point(0, 0));
            var br = sidebar.PointToScreen(new System.Windows.Point(sidebar.ActualWidth, sidebar.ActualHeight));
            var physRect = new Rectangle((int)Math.Round(tl.X), (int)Math.Round(tl.Y), (int)Math.Round(br.X - tl.X), (int)Math.Round(br.Y - tl.Y));
            var fromDev = PresentationSource.FromVisual(sidebar)!.CompositionTarget.TransformFromDevice;
            var dipRect = new Rect(fromDev.Transform(tl), fromDev.Transform(br));

            var targetHwnd = new System.Windows.Interop.WindowInteropHelper(sidebar).Handle;
            var overlay = new TranslationOverlayWindow(_captureService, _ocrService, _translationService, _smartContextService, _fontStyleService, () => _config, null, allowCaptureForDemo: true);
            overlay.PlaceAtRegion(new SelectedRegionResult(dipRect, physRect), targetHwnd);
        };

        sidebar.Closed += (_, _) => Shutdown();
        sidebar.Show();
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        _screenActionMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => OnScreenHotkeyPressed());
        _chatActionMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => OnChatHotkeyPressed());
        _copyActionMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => OnCopyTextHotkeyPressed());

        _turboMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => SwitchEngineMode(TranslationEngineMode.Turbo));
        _smartMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => SwitchEngineMode(TranslationEngineMode.Smart));
        _grokMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => SwitchEngineMode(TranslationEngineMode.XaiGrok));

        _settingsMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => OpenSettings());
        _exitMenuItem = new Forms.ToolStripMenuItem("", null, (_, _) => Shutdown());

        menu.Items.Add(_screenActionMenuItem);
        menu.Items.Add(_chatActionMenuItem);
        menu.Items.Add(_copyActionMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_turboMenuItem);
        menu.Items.Add(_smartMenuItem);
        menu.Items.Add(_grokMenuItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_settingsMenuItem);
        menu.Items.Add(_exitMenuItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = CreateAppIcon(),
            Text = "ScreenTranslator — перевод экрана и чата",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => OpenSettings();

        RefreshTrayMenuState();
    }

    private void RefreshTrayMenuState()
    {
        var lang = _config.UiLanguage;
        if (_turboMenuItem is not null)
        {
            _turboMenuItem.Text = UiStrings.Get(lang, "tray_mode_turbo");
            _turboMenuItem.Checked = _config.EngineMode == TranslationEngineMode.Turbo;
        }
        if (_smartMenuItem is not null)
        {
            _smartMenuItem.Text = UiStrings.Get(lang, "tray_mode_smart");
            _smartMenuItem.Checked = _config.EngineMode == TranslationEngineMode.Smart;
        }
        if (_grokMenuItem is not null)
        {
            _grokMenuItem.Text = UiStrings.Get(lang, "tray_mode_grok");
            _grokMenuItem.Checked = _config.EngineMode == TranslationEngineMode.XaiGrok;
        }
        if (_screenActionMenuItem is not null)
            _screenActionMenuItem.Text = $"{UiStrings.Get(lang, "tray_translate_area")} ({_config.ScreenHotkey.DisplayText})";
        if (_chatActionMenuItem is not null)
            _chatActionMenuItem.Text = $"{UiStrings.Get(lang, "tray_translate_chat")} ({_config.ChatHotkey.DisplayText})";
        if (_copyActionMenuItem is not null)
            _copyActionMenuItem.Text = $"{UiStrings.Get(lang, "tray_copy_text")} ({_config.CopyTextHotkey.DisplayText})";
        if (_settingsMenuItem is not null)
            _settingsMenuItem.Text = UiStrings.Get(lang, "tray_settings");
        if (_exitMenuItem is not null)
            _exitMenuItem.Text = UiStrings.Get(lang, "tray_exit");
    }

    private void SwitchEngineMode(TranslationEngineMode mode)
    {
        _config.EngineMode = mode;
        _configService.Save(_config);
        RefreshTrayMenuState();
        string toastKey = mode switch
        {
            TranslationEngineMode.Smart => "toast_mode_smart",
            TranslationEngineMode.XaiGrok => "toast_mode_grok",
            _ => "toast_mode_turbo"
        };
        _toast?.ShowMessage(UiStrings.Get(_config.UiLanguage, toastKey));
    }

    private void ApplyHotkeys(bool showToastOnFailure)
    {
        var (screenOk, chatOk, copyOk) = _hotkeyService.RegisterHotkeys(
            _config.ScreenHotkey,
            _config.ChatHotkey,
            _config.CopyTextHotkey);

        if (showToastOnFailure && (!screenOk || !chatOk || !copyOk))
        {
            var busyList = new List<string>();
            if (!screenOk) busyList.Add(_config.ScreenHotkey.DisplayText);
            if (!chatOk) busyList.Add(_config.ChatHotkey.DisplayText);
            if (!copyOk) busyList.Add(_config.CopyTextHotkey.DisplayText);
            _toast?.ShowMessage($"Занята клавиша: {string.Join(", ", busyList)} — смените в настройках", isError: true, durationMs: 3600);
        }
    }

    private void OnScreenHotkeyPressed()
    {
        if (_selectorWindow is not null)
        {
            _selectorWindow.Close();
            _selectorWindow = null;
            return;
        }

        // Запоминаем активное окно ДО появления затемнения
        IntPtr fallbackForeground = NativeMethods.GetForegroundWindow();

        _selectorWindow = new RegionSelectorWindow(copyTextMode: false, uiLanguage: _config.UiLanguage);
        _selectorWindow.Closed += (_, _) =>
        {
            var res = _selectorWindow?.Result;
            _selectorWindow = null;
            if (res is not null)
            {
                // Сначала проверяем, попадает ли выделение внутрь активного окна (в играх WindowFromPoint может попасть в невидимый оверлей Steam/NVIDIA!)
                int cx = res.PhysicalBounds.Left + res.PhysicalBounds.Width / 2;
                int cy = res.PhysicalBounds.Top + res.PhysicalBounds.Height / 2;
                IntPtr targetHwnd = fallbackForeground;
                bool insideActive = fallbackForeground != IntPtr.Zero &&
                                    NativeMethods.GetWindowRect(fallbackForeground, out var fgRect) &&
                                    cx >= fgRect.Left && cx <= fgRect.Right &&
                                    cy >= fgRect.Top && cy <= fgRect.Bottom;
                if (!insideActive)
                {
                    IntPtr underHwnd = NativeMethods.GetTopLevelWindowAt(cx, cy);
                    if (underHwnd != IntPtr.Zero) targetHwnd = underHwnd;
                }
                ShowOverlayForRegion(res, targetHwnd);
            }
        };
        _selectorWindow.Show();
    }

    private void OnChatHotkeyPressed()
    {
        _ = _chatTranslateService.TranslateActiveInputAsync();
    }

    private void OnCopyTextHotkeyPressed()
    {
        if (_selectorWindow is not null)
        {
            _selectorWindow.Close();
            _selectorWindow = null;
            return;
        }

        _selectorWindow = new RegionSelectorWindow(copyTextMode: true, uiLanguage: _config.UiLanguage);
        _selectorWindow.Closed += (_, _) =>
        {
            var res = _selectorWindow?.Result;
            _selectorWindow = null;
            if (res is not null)
                _ = CopyTextFromRegionAsync(res.PhysicalBounds);
        };
        _selectorWindow.Show();
    }

    private async Task CopyTextFromRegionAsync(Rectangle physBounds)
    {
        try
        {
            await Task.Delay(25);
            using var bitmap = _captureService.CaptureRegion(physBounds);
            string extracted = await _ocrService.ExtractRawTextAsync(bitmap);

            if (string.IsNullOrWhiteSpace(extracted))
            {
                _toast?.ShowMessage(UiStrings.Get(_config.UiLanguage, "toast_no_text"), isError: true);
                return;
            }

            bool copied = false;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(extracted, true);
                    copied = true;
                    break;
                }
                catch
                {
                    await Task.Delay(25);
                }
            }

            if (!copied)
            {
                _toast?.ShowMessage("Буфер обмена занят другой программой", isError: true);
                return;
            }

            string preview = extracted.Replace("\r\n", " ").Replace('\n', ' ').Trim();
            if (preview.Length > 34) preview = preview[..34] + "…";
            _toast?.ShowMessage($"{UiStrings.Get(_config.UiLanguage, "toast_copied")}: {preview}", false, 2400);
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 42 ? ex.Message[..42] + "…" : ex.Message;
            _toast?.ShowMessage($"Ошибка: {msg}", isError: true);
        }
    }

    private void ShowOverlayForRegion(SelectedRegionResult region, IntPtr targetWindowHwnd)
    {
        if (_overlayWindow is null || !_overlayWindow.IsLoaded)
            _overlayWindow = new TranslationOverlayWindow(
                _captureService,
                _ocrService,
                _translationService,
                _smartContextService,
                _fontStyleService,
                () => _config,
                (msg, isErr) => Dispatcher.InvokeAsync(() => _toast?.ShowMessage(msg, isErr)));

        _overlayWindow.PlaceAtRegion(region, targetWindowHwnd);
    }

    private void OpenSettings()
    {
        if (_settingsWindow is not null && _settingsWindow.IsVisible)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_config, _translationService, updated =>
        {
            _config = updated;
            _configService.Save(_config);
            ApplyHotkeys(showToastOnFailure: true);
            RefreshTrayMenuState();
            _overlayWindow?.ApplyAppearance(_config);
            _toast?.ShowMessage(UiStrings.Get(_config.UiLanguage, "toast_saved"));
        });
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _hotkeyService?.Dispose();
        _translationService?.Dispose();
        _ocrService?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgPath = CreateRoundedRect(new Rectangle(1, 1, 30, 30), 8);
        using var bgBrush = new LinearGradientBrush(
            new Rectangle(0, 0, 32, 32),
            Color.FromArgb(255, 22, 30, 48),
            Color.FromArgb(255, 14, 18, 28),
            45f);
        g.FillPath(bgBrush, bgPath);

        using var borderPen = new Pen(Color.FromArgb(220, 56, 189, 248), 1.8f);
        g.DrawPath(borderPen, bgPath);

        using var font = new Font("Segoe UI", 15f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var txtBrush = new SolidBrush(Color.FromArgb(255, 56, 189, 248));
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("А", font, txtBrush, new RectangleF(0, 1, 32, 31), sf);

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
