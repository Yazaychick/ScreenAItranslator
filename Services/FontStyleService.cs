using System.IO;
using System.Windows.Media;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

/// <summary>
/// Мгновенный (0 мс) подбор подходящего кириллического шрифта под популярные программы и игры
/// (Telegram, Discord, Steam, Roblox, Minecraft, шутеры, RPG, терминалы) + поддержка ИИ-подсказки стиля.
/// </summary>
public sealed class FontStyleService
{
    private readonly Dictionary<FontStyleProfile, System.Windows.Media.FontFamily> _fontCache = new();
    private readonly string _fontsUriPrefix;

    private static readonly (string[] Keywords, FontStyleProfile Profile)[] AppRules =
    [
        // Roblox и похожие аркадные UI
        (["roblox", "robloxplayerbeta", "robloxstudiobeta", "fortnite", "fallguys", "brawl", "among us"], FontStyleProfile.RobloxArcade),

        // Пиксельные и ретро-игры
        (["minecraft", "javaw", "terraria", "stardew", "undertale", "deltarune", "celeste", "vampire survivors", "factorio", "rimworld", "enter the gungeon", "dead cells"], FontStyleProfile.PixelRetro),

        // RPG и тёмное фэнтези
        (["elden ring", "eldenring", "dark souls", "darksouls", "sekiro", "witcher", "skyrim", "oblivion", "morrowind", "baldur", "bg3", "diablo", "path of exile", "pathofexile", "dragon age", "kingdom come", "hollow knight", "divinity", "grim dawn", "gothic", "resident evil", "silent hill"], FontStyleProfile.FantasyRpg),

        // Шутеры, Sci-Fi, киберпанк, киберспорт
        (["cyberpunk", "cs2", "csgo", "valorant", "apex", "r5apex", "overwatch", "helldivers", "destiny", "starfield", "halo", "warframe", "tarkov", "dota2", "dota 2", "league of legends", "warzone", "call of duty", "battlefield", "doom", "titanfall", "mass effect", "dead space", "subnautica", "no man's sky", "astroneer", "moon sweepers"], FontStyleProfile.ShooterSciFi),

        // Код и терминалы
        (["code", "visual studio", "devenv", "rider", "windowsterminal", "powershell", "cmd", "wt", "sublime", "notepad++", "putty", "git", "pycharm", "idea64", "webstorm"], FontStyleProfile.CodeTerminal),

        // Комиксы, манга, визуальные новеллы, аниме-игры
        (["genshin", "honkai", "star rail", "zenless", "renpy", "manga", "comic", "cdisplay", "tachiyomi", "mihon", "osu!", "doki doki"], FontStyleProfile.ComicIndie),

        // Популярные мессенджеры, лаунчеры, Electron-приложения и браузеры (Telegram, Discord, Steam, Antigravity, Chrome, Opera, YouTube)
        (["discord", "telegram", "steam", "steamwebhelper", "epicgameslauncher", "chrome", "msedge", "opera", "firefox", "brave", "vivaldi", "spotify", "slack", "teams", "whatsapp", "notion", "obsidian", "youtube", "twitch", "antigravity", "cursor", "windsurf", "electron"], FontStyleProfile.ModernUi)
    ];

    public FontStyleService()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fonts");
        _fontsUriPrefix = Directory.Exists(dir)
            ? new Uri(dir.TrimEnd('\\') + "\\", UriKind.Absolute).AbsoluteUri
            : string.Empty;
    }

    /// <summary>Возвращает true, если окно уже опознано в встроенной базе популярных программ/игр.</summary>
    public bool IsKnownApp(WindowContextInfo? info)
    {
        if (info is null) return false;
        string haystack = $"{info.ProcessName} {info.WindowTitle}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(haystack)) return false;
        foreach (var (keywords, _) in AppRules)
            foreach (var kw in keywords)
                if (haystack.Contains(kw, StringComparison.Ordinal))
                    return true;
        return false;
    }

    /// <summary>
    /// Определяет профиль шрифта по окну/процессу за 0 мс, либо использует подсказку ИИ для незнакомых игр.
    /// </summary>
    public FontStyleProfile ResolveProfile(WindowContextInfo? info, FontStyleProfile? aiDetectedProfile)
    {
        if (info is not null)
        {
            string haystack = $"{info.ProcessName} {info.WindowTitle}".ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(haystack))
            {
                foreach (var (keywords, profile) in AppRules)
                {
                    foreach (var kw in keywords)
                    {
                        if (haystack.Contains(kw, StringComparison.Ordinal))
                        {
                            // Для браузеров (Chrome/Opera/Edge) позволяем ИИ-подсказке уточнить стиль страницы (например, комикс/манга на сайте)
                            if (profile == FontStyleProfile.ModernUi && aiDetectedProfile is not null)
                                return aiDetectedProfile.Value;
                            return profile;
                        }
                    }
                }
            }
        }

        return aiDetectedProfile ?? FontStyleProfile.ModernUi;
    }

    public System.Windows.Media.FontFamily GetFontFamily(FontStyleProfile profile)
    {
        if (_fontCache.TryGetValue(profile, out var cached))
            return cached;

        // Для обычных программ (Telegram, Discord, Steam, браузеры, Windows UI) используем родной системный Segoe UI:
        // WPF не поддерживает оси variable-шрифтов (Inter[wght].ttf), поэтому нативный Segoe UI с Display+ClearType выглядит на 100% естественно!
        if (profile == FontStyleProfile.ModernUi)
        {
            var nativeUi = new System.Windows.Media.FontFamily("Segoe UI");
            _fontCache[profile] = nativeUi;
            return nativeUi;
        }

        if (profile == FontStyleProfile.CodeTerminal)
        {
            var mono = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas");
            _fontCache[profile] = mono;
            return mono;
        }

        string familyName = profile switch
        {
            FontStyleProfile.RobloxArcade => "Montserrat",
            FontStyleProfile.ShooterSciFi => "Exo 2",
            FontStyleProfile.FantasyRpg => "PT Serif",
            FontStyleProfile.PixelRetro => "Pixelify Sans",
            FontStyleProfile.ComicIndie => "Comfortaa",
            _ => "Segoe UI"
        };

        string fallback = profile switch
        {
            FontStyleProfile.FantasyRpg => "Georgia, Segoe UI",
            FontStyleProfile.PixelRetro => "Consolas, Segoe UI",
            _ => "Segoe UI"
        };

        System.Windows.Media.FontFamily ff = !string.IsNullOrEmpty(_fontsUriPrefix)
            ? new System.Windows.Media.FontFamily($"{_fontsUriPrefix}#{familyName}, {fallback}")
            : new System.Windows.Media.FontFamily(fallback);

        _fontCache[profile] = ff;
        return ff;
    }

    public static FontStyleProfile? ParseStyleTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim().ToLowerInvariant();
        if (t.Contains("roblox") || t.Contains("arcade") || t.Contains("casual")) return FontStyleProfile.RobloxArcade;
        if (t.Contains("pixel") || t.Contains("retro") || t.Contains("8bit")) return FontStyleProfile.PixelRetro;
        if (t.Contains("fantasy") || t.Contains("rpg") || t.Contains("serif") || t.Contains("medieval")) return FontStyleProfile.FantasyRpg;
        if (t.Contains("scifi") || t.Contains("sci-fi") || t.Contains("shooter") || t.Contains("cyber") || t.Contains("tech")) return FontStyleProfile.ShooterSciFi;
        if (t.Contains("comic") || t.Contains("manga") || t.Contains("anime") || t.Contains("indie")) return FontStyleProfile.ComicIndie;
        if (t.Contains("code") || t.Contains("terminal") || t.Contains("mono")) return FontStyleProfile.CodeTerminal;
        if (t.Contains("modern") || t.Contains("ui") || t.Contains("web") || t.Contains("chat")) return FontStyleProfile.ModernUi;
        return null;
    }
}
