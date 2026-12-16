using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace ScreenTranslator.Models;

public sealed class HotkeyBinding
{
    public uint Modifiers { get; set; } // Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8
    public uint VirtualKey { get; set; }

    public HotkeyBinding() { }

    public HotkeyBinding(uint modifiers, uint virtualKey)
    {
        Modifiers = modifiers;
        VirtualKey = virtualKey;
    }

    public static HotkeyBinding DefaultScreenHotkey => new(0x0001, (uint)KeyInterop.VirtualKeyFromKey(Key.Q)); // Alt + Q
    public static HotkeyBinding DefaultChatHotkey => new(0x0001, (uint)KeyInterop.VirtualKeyFromKey(Key.W));   // Alt + W
    public static HotkeyBinding DefaultCopyTextHotkey => new(0x0001, (uint)KeyInterop.VirtualKeyFromKey(Key.E)); // Alt + E

    public string DisplayText
    {
        get
        {
            var sb = new StringBuilder();
            if ((Modifiers & 0x0002) != 0) sb.Append("Ctrl + ");
            if ((Modifiers & 0x0001) != 0) sb.Append("Alt + ");
            if ((Modifiers & 0x0004) != 0) sb.Append("Shift + ");
            if ((Modifiers & 0x0008) != 0) sb.Append("Win + ");

            var wpfKey = KeyInterop.KeyFromVirtualKey((int)VirtualKey);
            sb.Append(FormatKeyName(wpfKey));
            return sb.ToString();
        }
    }

    private static string FormatKeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        Key.OemTilde => "`",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemQuestion => "/",
        Key.OemPeriod => ".",
        Key.OemComma => ",",
        _ => key.ToString()
    };

    public HotkeyBinding Clone() => new(Modifiers, VirtualKey);
}

public enum TranslationEngineMode
{
    Turbo = 0,   // Максимальная скорость (Google Translate; авто-фоллбек на Vision если OCR не нашёл текст)
    Smart = 1,   // Умный перевод (Google Gemini API + Vision для скриншотов)
    XaiGrok = 2  // xAI Grok (OpenAI-compatible text + multimodal vision via api.x.ai)
}

public enum OverlayBackgroundMode
{
    SmartHybrid = 0, // Умный гибрид: ровный фон → цвет, градиент → ластик, пёстрое 3D/видео → размытое стекло
    FrostedGlass = 1,// Всегда мягкое размытое стекло в тон сцены
    Transparent = 2  // Только буквы с жирной обводкой (полная прозрачность)
}

public sealed class AppConfig
{
    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";

    [JsonPropertyName("xai_api_key")]
    public string XaiApiKey { get; set; } = string.Empty;

    [JsonPropertyName("xai_model")]
    public string XaiModel { get; set; } = "grok-4.20-non-reasoning";

    public TranslationEngineMode EngineMode { get; set; } = TranslationEngineMode.Turbo;

    [JsonIgnore]
    public bool IsAiMode => EngineMode is TranslationEngineMode.Smart or TranslationEngineMode.XaiGrok;

    public string GetEffectiveXaiApiKey() =>
        !string.IsNullOrWhiteSpace(XaiApiKey)
            ? XaiApiKey.Trim()
            : (Environment.GetEnvironmentVariable("XAI_API_KEY")?.Trim() ?? string.Empty);

    [JsonIgnore]
    public bool HasActiveVisionKey => EngineMode switch
    {
        TranslationEngineMode.XaiGrok => !string.IsNullOrWhiteSpace(GetEffectiveXaiApiKey()),
        _ => !string.IsNullOrWhiteSpace(GeminiApiKey)
    };

    // Язык интерфейса приложения (ru, en, uk, de, es, zh)
    public string UiLanguage { get; set; } = "ru";

    // Языки для перевода экрана
    public string ScreenSourceLang { get; set; } = "auto";
    public string ScreenTargetLang { get; set; } = "ru";

    // Язык для перевода своего текста (Alt + W)
    public string ChatTargetLang { get; set; } = "en";

    // Горячие клавиши
    public HotkeyBinding ScreenHotkey { get; set; } = HotkeyBinding.DefaultScreenHotkey;
    public HotkeyBinding ChatHotkey { get; set; } = HotkeyBinding.DefaultChatHotkey;
    public HotkeyBinding CopyTextHotkey { get; set; } = HotkeyBinding.DefaultCopyTextHotkey;

    // Вид плашки / шрифт
    public bool UseFixedFontSize { get; set; } = false;
    public double FontSize { get; set; } = 14.0;
    public double OverlayOpacity { get; set; } = 0.88;
    public OverlayBackgroundMode OverlayBgMode { get; set; } = OverlayBackgroundMode.SmartHybrid;

    // Необязательная доп. инструкция для Умного режима (автоконтекст работает всегда сам)
    public string CustomContextInstruction { get; set; } = string.Empty;

    // Система
    public bool StartWithWindows { get; set; } = false;
}

public sealed record LanguageOption(string Code, string Name)
{
    public override string ToString() => Name;
}

public static class LanguageCatalog
{
    public static readonly LanguageOption[] SourceLanguages =
    [
        new("auto", "Автоопределение"),
        new("en", "Английский"),
        new("ja", "Японский"),
        new("zh-CN", "Китайский"),
        new("ko", "Корейский"),
        new("de", "Немецкий"),
        new("fr", "Французский"),
        new("es", "Испанский"),
        new("pl", "Польский"),
        new("uk", "Украинский"),
        new("ru", "Русский")
    ];

    public static readonly LanguageOption[] TargetLanguages =
    [
        new("ru", "Русский"),
        new("en", "Английский"),
        new("uk", "Украинский"),
        new("de", "Немецкий"),
        new("fr", "Французский"),
        new("es", "Испанский"),
        new("ja", "Японский"),
        new("zh-CN", "Китайский"),
        new("ko", "Корейский"),
        new("pl", "Польский")
    ];

    public static readonly (string Id, string Label)[] GeminiModels =
    [
        ("gemini-3.5-flash-lite", "Gemini 3.5 Flash-Lite (основная)"),
        ("gemini-3.1-flash-lite", "Gemini 3.1 Flash-Lite (резерв)"),
        ("gemini-4-hydrogen", "Gemini 4 Hydrogen (лимит 20/день)")
    ];

    public static readonly (string Id, string Label)[] XaiModels =
    [
        ("grok-4.20-non-reasoning", "Grok 4.20 Fast (основная, текст + Vision)"),
        ("grok-4.7", "Grok 4.7 (флагман 2026, текст + Vision)"),
        ("grok-4.6", "Grok 4.6 (универсальная, текст + Vision)"),
        ("grok-4.20-reasoning", "Grok 4.20 Reasoning (сложный контекст)"),
        ("grok-4-1-fast-non-reasoning", "Grok 4.1 Fast (лёгкий резерв)")
    ];

    public static string GetEnglishName(string code) => code switch
    {
        "ru" => "Russian",
        "en" => "English",
        "uk" => "Ukrainian",
        "de" => "German",
        "fr" => "French",
        "es" => "Spanish",
        "ja" => "Japanese",
        "zh-CN" => "Simplified Chinese",
        "ko" => "Korean",
        "pl" => "Polish",
        _ => "Russian"
    };
}
