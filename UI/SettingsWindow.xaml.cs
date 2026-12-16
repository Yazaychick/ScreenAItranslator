using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using ScreenTranslator.Models;
using ScreenTranslator.Services;

namespace ScreenTranslator.UI;

public partial class SettingsWindow : Window
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly TranslationService _translator;
    private readonly AppConfig _workingConfig;
    private readonly Action<AppConfig> _onSaved;
    private IntPtr _hwnd;
    private bool _isDisposed;

    public SettingsWindow(AppConfig currentConfig, TranslationService translator, Action<AppConfig> onSaved)
    {
        InitializeComponent();
        _translator = translator;
        _onSaved = onSaved;

        _workingConfig = new AppConfig
        {
            UiLanguage = UiStrings.Normalize(currentConfig.UiLanguage),
            GeminiApiKey = currentConfig.GeminiApiKey,
            GeminiModel = currentConfig.GeminiModel,
            XaiApiKey = currentConfig.XaiApiKey,
            XaiModel = currentConfig.XaiModel,
            EngineMode = currentConfig.EngineMode,
            ScreenSourceLang = "auto",
            ScreenTargetLang = currentConfig.ScreenTargetLang,
            ChatTargetLang = currentConfig.ChatTargetLang,
            ScreenHotkey = currentConfig.ScreenHotkey.Clone(),
            ChatHotkey = currentConfig.ChatHotkey.Clone(),
            CopyTextHotkey = currentConfig.CopyTextHotkey.Clone(),
            UseFixedFontSize = currentConfig.UseFixedFontSize,
            FontSize = currentConfig.FontSize,
            OverlayOpacity = currentConfig.OverlayOpacity,
            OverlayBgMode = currentConfig.OverlayBgMode,
            CustomContextInstruction = currentConfig.CustomContextInstruction,
            StartWithWindows = currentConfig.StartWithWindows
        };

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        StateChanged += OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool isMax = WindowState == WindowState.Maximized;
        // При развороте на весь экран компенсируем стандартный 7px оверфлоу Win32-рамки
        RootHost.Margin = isMax ? new Thickness(7) : new Thickness(0);
        PostToWeb(new { type = "windowState", maximized = isMax });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        // Нативные скруглённые углы и глубокая тень Windows 11 + тонкая перламутровая рамка
        NativeMethods.ApplyWin11RoundedDarkChrome(_hwnd, borderBgr: 0x0058453B);
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScreenTranslator",
                "WebView2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
            await WebView.EnsureCoreWebView2Async(env);
            if (_isDisposed) return;

            var settings = WebView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;

            WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "UI", "Web", "settings.html");
            if (File.Exists(htmlPath))
            {
                WebView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
            }
            else
            {
                WebView.NavigateToString("<html><body style='background:#090b12;color:#fff;font-family:Segoe UI;padding:24px'>UI/Web/settings.html не найден</body></html>");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"Не удалось запустить интерфейс настроек: {ex.Message}",
                "ScreenTranslator",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private void PostToWeb(object payload)
    {
        if (_isDisposed || WebView.CoreWebView2 is null) return;
        try
        {
            WebView.CoreWebView2.PostWebMessageAsString(JsonSerializer.Serialize(payload, JsonOpts));
        }
        catch { }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw)) return;

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var t) ? (t.GetString() ?? "") : "";

            switch (type)
            {
                case "ready":
                    PostToWeb(new
                    {
                        type = "init",
                        config = new
                        {
                            uiLanguage = _workingConfig.UiLanguage,
                            engineMode = (int)_workingConfig.EngineMode,
                            screenTargetLang = _workingConfig.ScreenTargetLang,
                            chatTargetLang = _workingConfig.ChatTargetLang,
                            screenHotkey = new { modifiers = _workingConfig.ScreenHotkey.Modifiers, virtualKey = _workingConfig.ScreenHotkey.VirtualKey, displayText = _workingConfig.ScreenHotkey.DisplayText },
                            chatHotkey = new { modifiers = _workingConfig.ChatHotkey.Modifiers, virtualKey = _workingConfig.ChatHotkey.VirtualKey, displayText = _workingConfig.ChatHotkey.DisplayText },
                            copyTextHotkey = new { modifiers = _workingConfig.CopyTextHotkey.Modifiers, virtualKey = _workingConfig.CopyTextHotkey.VirtualKey, displayText = _workingConfig.CopyTextHotkey.DisplayText },
                            overlayBgMode = (int)_workingConfig.OverlayBgMode,
                            useFixedFontSize = _workingConfig.UseFixedFontSize,
                            fontSize = _workingConfig.FontSize,
                            geminiApiKey = _workingConfig.GeminiApiKey,
                            geminiModel = _workingConfig.GeminiModel,
                            xaiApiKey = _workingConfig.XaiApiKey,
                            xaiModel = _workingConfig.XaiModel,
                            customContextInstruction = _workingConfig.CustomContextInstruction,
                            startWithWindows = _workingConfig.StartWithWindows
                        },
                        languages = LanguageCatalog.TargetLanguages.Select(l => new { code = l.Code, name = l.Name }).ToArray(),
                        uiLanguages = UiStrings.SupportedUiLanguages.Select(l => new { code = l.Code, name = l.Name }).ToArray(),
                        models = LanguageCatalog.GeminiModels.Select(m => new { id = m.Id, label = m.Label }).ToArray(),
                        xaiModels = LanguageCatalog.XaiModels.Select(m => new { id = m.Id, label = m.Label }).ToArray()
                    });
                    break;

                case "drag":
                    if (WindowState == WindowState.Maximized)
                        WindowState = WindowState.Normal;
                    if (_hwnd != IntPtr.Zero)
                        NativeMethods.BeginNativeWindowDrag(_hwnd);
                    break;

                case "minimize":
                    WindowState = WindowState.Minimized;
                    break;

                case "toggleMaximize":
                    WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                    break;

                case "close":
                    Close();
                    break;

                case "testKey":
                {
                    string key = root.TryGetProperty("apiKey", out var k) ? (k.GetString() ?? "") : "";
                    string model = root.TryGetProperty("model", out var m) ? (m.GetString() ?? "gemini-3.5-flash-lite") : "gemini-3.5-flash-lite";
                    var (ok, _, msg) = await _translator.TestGeminiConnectionAsync(key, model);
                    PostToWeb(new { type = "testResult", ok, message = msg });
                    break;
                }

                case "testXaiKey":
                {
                    string key = root.TryGetProperty("apiKey", out var k) ? (k.GetString() ?? "") : "";
                    string model = root.TryGetProperty("model", out var m) ? (m.GetString() ?? "grok-4.20-non-reasoning") : "grok-4.20-non-reasoning";
                    var (ok, _, msg) = await _translator.TestXaiConnectionAsync(key, model);
                    PostToWeb(new { type = "testXaiResult", ok, message = msg });
                    break;
                }

                case "save":
                {
                    if (root.TryGetProperty("config", out var cfgEl))
                    {
                        ApplyConfigFromJson(cfgEl);
                        _onSaved(_workingConfig);
                    }
                    Close();
                    break;
                }
            }
        }
        catch { }
    }

    private void ApplyConfigFromJson(JsonElement el)
    {
        if (el.TryGetProperty("uiLanguage", out var ul) && ul.GetString() is string uls && !string.IsNullOrWhiteSpace(uls))
            _workingConfig.UiLanguage = UiStrings.Normalize(uls);
        if (el.TryGetProperty("engineMode", out var em) && em.TryGetInt32(out int emVal))
            _workingConfig.EngineMode = (TranslationEngineMode)Math.Clamp(emVal, 0, 2);
        if (el.TryGetProperty("screenTargetLang", out var sl) && sl.GetString() is string sls && !string.IsNullOrWhiteSpace(sls))
            _workingConfig.ScreenTargetLang = sls;
        if (el.TryGetProperty("chatTargetLang", out var cl) && cl.GetString() is string cls && !string.IsNullOrWhiteSpace(cls))
            _workingConfig.ChatTargetLang = cls;

        _workingConfig.ScreenHotkey = ReadHotkey(el, "screenHotkey", _workingConfig.ScreenHotkey);
        _workingConfig.ChatHotkey = ReadHotkey(el, "chatHotkey", _workingConfig.ChatHotkey);
        _workingConfig.CopyTextHotkey = ReadHotkey(el, "copyTextHotkey", _workingConfig.CopyTextHotkey);

        if (el.TryGetProperty("overlayBgMode", out var obm) && obm.TryGetInt32(out int obmVal))
            _workingConfig.OverlayBgMode = (OverlayBackgroundMode)Math.Clamp(obmVal, 0, 2);
        if (el.TryGetProperty("useFixedFontSize", out var uf) && (uf.ValueKind is JsonValueKind.True or JsonValueKind.False))
            _workingConfig.UseFixedFontSize = uf.GetBoolean();
        if (el.TryGetProperty("fontSize", out var fs) && fs.TryGetDouble(out double fsVal))
            _workingConfig.FontSize = Math.Clamp(fsVal, 12, 24);
        if (el.TryGetProperty("geminiApiKey", out var ak) && ak.GetString() is string aks)
            _workingConfig.GeminiApiKey = aks.Trim();
        if (el.TryGetProperty("geminiModel", out var gm) && gm.GetString() is string gms && !string.IsNullOrWhiteSpace(gms))
            _workingConfig.GeminiModel = gms;
        if (el.TryGetProperty("xaiApiKey", out var xk) && xk.GetString() is string xks)
            _workingConfig.XaiApiKey = xks.Trim();
        if (el.TryGetProperty("xaiModel", out var xm) && xm.GetString() is string xms && !string.IsNullOrWhiteSpace(xms))
            _workingConfig.XaiModel = xms.Trim();
        if (el.TryGetProperty("customContextInstruction", out var cc) && cc.GetString() is string ccs)
            _workingConfig.CustomContextInstruction = ccs.Trim();
        if (el.TryGetProperty("startWithWindows", out var sw) && (sw.ValueKind is JsonValueKind.True or JsonValueKind.False))
            _workingConfig.StartWithWindows = sw.GetBoolean();
    }

    private static HotkeyBinding ReadHotkey(JsonElement parent, string prop, HotkeyBinding fallback)
    {
        if (parent.TryGetProperty(prop, out var hk) &&
            hk.TryGetProperty("modifiers", out var m) && m.TryGetUInt32(out uint mods) &&
            hk.TryGetProperty("virtualKey", out var v) && v.TryGetUInt32(out uint vk) &&
            vk != 0)
        {
            return new HotkeyBinding(mods, vk);
        }
        return fallback;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        _isDisposed = true;
        try
        {
            if (WebView.CoreWebView2 is not null)
                WebView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            WebView.Dispose();
        }
        catch { }
        // Освобождаем память сразу после закрытия окна настроек, чтобы в трее снова было ~80 МБ!
        NativeMethods.TrimProcessMemory();
    }
}
