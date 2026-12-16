using System.Drawing;

namespace ScreenTranslator.Models;

public enum BlockTextAlignment
{
    Left = 0,
    Center = 1,
    Right = 2
}

public enum FontStyleProfile
{
    ModernUi = 0,     // Inter / Segoe UI (Telegram, Discord, Steam, браузеры, YouTube)
    RobloxArcade = 1, // Montserrat (Roblox, аркады, округлые игровые UI)
    ShooterSciFi = 2, // Exo 2 (CS2, Valorant, Cyberpunk, Apex, шутеры, Sci-Fi HUD)
    FantasyRpg = 3,   // PT Serif (Elden Ring, Witcher, Skyrim, Dark Souls, BG3, RPG)
    PixelRetro = 4,   // Pixelify Sans (Minecraft, Terraria, Undertale, Stardew, пиксель-арт)
    ComicIndie = 5,   // Comfortaa (комиксы, манга, визуальные новеллы, инди)
    CodeTerminal = 6  // JetBrains Mono (VS Code, терминалы, консоли, код)
}

public sealed class TextOverlayBlock
{
    public string SourceText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;

    /// <summary>Координаты самого текста в физических пикселях относительно захваченной области.</summary>
    public Rectangle PixelRect { get; set; }

    /// <summary>Сверхплотный прямоугольник строго по пикселям самих букв (без лишних полей полигона OCR).</summary>
    public Rectangle InkRect { get; set; }

    /// <summary>Внутренние границы контейнера/кнопки вокруг текста (по равномерному цвету фона).</summary>
    public Rectangle ContainerRect { get; set; }

    /// <summary>Признак компактной кнопки/плашки.</summary>
    public bool IsButtonLike { get; set; }

    /// <summary>Оценка высоты одной строки оригинала (полигон OCR) в физических пикселях.</summary>
    public double LinePixelHeight { get; set; }

    /// <summary>Истинная измеренная высота пикселей самих букв (без пустых отступов рамки).</summary>
    public double InkPixelHeight { get; set; }

    /// <summary>Точный межстрочный шаг оригинала в физических пикселях (для многострочных абзацев).</summary>
    public double LineStepPixelHeight { get; set; }

    /// <summary>Количество исходных строк в блоке.</summary>
    public int OriginalLineCount { get; set; } = 1;

    /// <summary>Жирное начертание (определено по толщине штрихов букв).</summary>
    public bool IsBold { get; set; }

    /// <summary>Оригинал написан ЗАГЛАВНЫМИ БУКВАМИ (КАПС).</summary>
    public bool IsAllCaps { get; set; }

    /// <summary>Выравнивание текста в оригинале (влево / по центру / вправо).</summary>
    public BlockTextAlignment Alignment { get; set; } = BlockTextAlignment.Left;

    /// <summary>Пёстрый фон или градиент (игра / видео) — включаем умное затягивание фона вместо однотонной заливки.</summary>
    public bool IsComplexBackground { get; set; }

    /// <summary>Разброс цвета вокруг текста (0 = идеально ровный фон, &gt;10 = градиент, &gt;45 = пёстрая сцена).</summary>
    public double BackgroundSpread { get; set; }

    /// <summary>Готовая BGRA32-заплатка «ластика» (Coons-инпейнтинг фона по краям текста) с мягкими краями.</summary>
    public byte[]? InpaintedBgBgra { get; set; }
    public Rectangle InpaintedBgRect { get; set; }

    /// <summary>Реальный цвет фона вокруг текста.</summary>
    public Color BackgroundColor { get; set; } = Color.FromArgb(255, 18, 21, 30);

    /// <summary>Реальный цвет самих букв оригинала (жёлтый, голубой, красный, серый, белый и т.д.).</summary>
    public Color ForegroundColor { get; set; } = Color.FromArgb(255, 245, 247, 252);
}
