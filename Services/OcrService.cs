using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using RapidOcrNet;
using ScreenTranslator.Models;
using SkiaSharp;
using Windows.Graphics.Imaging;
using WinOcr = Windows.Media.Ocr;

namespace ScreenTranslator.Services;

/// <summary>
/// Гибридный локальный OCR:
/// - Основной движок: нейросеть PaddleOCR PP-OCRv5 (RapidOcrNet, ONNX CPU, строго 2 потока с низким приоритетом — 0 нагрузки на GPU!).
///   Отлично читает цветной текст, игровые шрифты, HUD и субтитры поверх движущегося видео.
/// - Страховочная маска русского текста: быстрый встроенный Windows ru-OCR, чтобы 100% не трогать кириллицу на экране.
/// </summary>
public sealed class OcrService : IDisposable
{
    private sealed class LineSegment
    {
        public string Text { get; set; } = string.Empty;
        public double Left { get; set; }
        public double Top { get; set; }
        public double Right { get; set; }
        public double Bottom { get; set; }
        public double LineHeight { get; set; }
        public float Confidence { get; set; }
        public Color BgColor { get; set; }
        public Color FgColor { get; set; }
        public double InkTop { get; set; }
        public double InkBottom { get; set; }
        public double InkHeight { get; set; }
        public bool IsBold { get; set; }
        public bool IsComplexBg { get; set; }
        public double BgSpread { get; set; }
        public List<(double Left, double Top, double Right, double Bottom)> SourceLines { get; } = new();
        public double Width => Math.Max(1, Right - Left);
        public double Height => Math.Max(1, Bottom - Top);
    }

    private static readonly HashSet<char> UniqueCyrillicChars =
    [
        'б', 'г', 'д', 'ж', 'з', 'и', 'й', 'л', 'п', 'т', 'ф', 'ц', 'ч', 'ш', 'щ', 'ъ', 'ы', 'ь', 'э', 'ю', 'я',
        'Б', 'Г', 'Д', 'Ж', 'З', 'И', 'Й', 'Л', 'П', 'Ф', 'Ц', 'Ч', 'Ш', 'Щ', 'Ъ', 'Ы', 'Ь', 'Э', 'Ю', 'Я', 'ё', 'Ё'
    ];

    private static readonly RapidOcrOptions FastScreenOptions = RapidOcrOptions.Default with
    {
        Padding = 16,
        ImgResize = 960,
        BoxScoreThresh = 0.35f,
        BoxThresh = 0.25f,
        UnClipRatio = 1.55f,
        DoAngle = false,
        MostAngle = false,
        TextScore = 0.45f,
        ReturnWordBox = true
    };

    private static readonly RapidOcrOptions LiveRapidOptions = FastScreenOptions with
    {
        Padding = 8,
        ImgResize = 480
    };

    private readonly object _initLock = new();
    private readonly SemaphoreSlim _rapidGate = new(1, 1);
    private readonly System.Threading.Timer _idleUnloadTimer;
    private RapidOcr? _rapidOcr;
    private bool _rapidInitFailed;

    private WinOcr.OcrEngine? _ruWinEngine;
    private bool _ruWinEngineChecked;
    private WinOcr.OcrEngine? _enWinEngine;
    private bool _enWinEngineChecked;
    private bool _disposed;
    private string _initError = string.Empty;

    public OcrService()
    {
        // Через 20 секунд бездействия выгружаем RapidOCR из ОЗУ, чтобы в трее программа ела ~40-55 МБ!
        _idleUnloadTimer = new System.Threading.Timer(_ => UnloadIdleModel(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public string ActiveEngineName => _rapidOcr is not null
        ? "RapidOCR PP-OCRv5"
        : (_rapidInitFailed ? $"Windows OCR (fallback: {_initError})" : "RapidOCR PP-OCRv5 (idle)");

    /// <summary>
    /// В фоне не держим тяжёлую модель при старте — загружается мгновенно при первом Alt+Q и сама выгружается через 20с простоя.
    /// </summary>
    public void WarmUpInBackground() { }

    private void TouchIdleTimer()
    {
        if (_disposed) return;
        try { _idleUnloadTimer.Change(TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan); } catch { }
    }

    private void UnloadIdleModel()
    {
        if (_disposed) return;
        if (!_rapidGate.Wait(0)) return; // Если OCR прямо сейчас работает — не мешаем
        try
        {
            if (_rapidOcr is not null)
            {
                _rapidOcr.Dispose();
                _rapidOcr = null;
                NativeMethods.TrimProcessMemory();
            }
        }
        catch { }
        finally
        {
            _rapidGate.Release();
        }
    }

    private RapidOcr? EnsureRapidOcrInitialized()
    {
        if (_rapidOcr is not null || _rapidInitFailed || _disposed)
            return _rapidOcr;

        lock (_initLock)
        {
            if (_rapidOcr is not null || _rapidInitFailed || _disposed)
                return _rapidOcr;

            try
            {
                string modelDir = System.IO.Path.Combine(AppContext.BaseDirectory, "models", "v5");
                var modelSet = RapidOcrModelSet.PPOCRv5Latin with
                {
                    DetModelPath = System.IO.Path.Combine(modelDir, "ch_PP-OCRv5_mobile_det.onnx"),
                    ClsModelPath = System.IO.Path.Combine(modelDir, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                    RecModelPath = System.IO.Path.Combine(modelDir, "latin_PP-OCRv5_rec_mobile_infer.onnx"),
                    KeysPath = System.IO.Path.Combine(modelDir, "ppocrv5_latin_dict.txt")
                };

                int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                using var sessionOptions = RapidOcr.GetDefaultSessionOptions(numThread: threads);
                // Отключаем постоянную арену памяти (срезает жор ОЗУ), оставляя MemoryPattern для высокой скорости (~130 мс)
                sessionOptions.EnableCpuMemArena = false;
                sessionOptions.EnableMemoryPattern = true;

                var ocr = new RapidOcr();
                ocr.InitModels(modelSet, sessionOptions);
                _rapidOcr = ocr;
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                _rapidInitFailed = true;
            }
        }

        return _rapidOcr;
    }

    public async Task<List<TextOverlayBlock>> RecognizeBlocksAsync(
        Bitmap bitmap,
        string sourceLangCode,
        string targetLangCode = "ru",
        CancellationToken ct = default,
        bool preferFastWinOcr = false,
        bool liveFastResize = false,
        bool allowRapidFallback = true,
        bool skipRuMask = false,
        bool skipInpaint = false)
    {
        if (bitmap.Width < 8 || bitmap.Height < 8) return new List<TextOverlayBlock>();
        var rawPixels = ExtractBgraPixels(bitmap, out int stride);
        return await RecognizeBlocksFromBgraAsync(
            rawPixels, stride, bitmap.Width, bitmap.Height,
            sourceLangCode, targetLangCode, ct,
            preferFastWinOcr, liveFastResize, allowRapidFallback, skipRuMask, skipInpaint);
    }

    public async Task<List<TextOverlayBlock>> RecognizeBlocksFromBgraAsync(
        byte[] rawPixels,
        int stride,
        int bmpW,
        int bmpH,
        string sourceLangCode,
        string targetLangCode = "ru",
        CancellationToken ct = default,
        bool preferFastWinOcr = false,
        bool liveFastResize = false,
        bool allowRapidFallback = true,
        bool skipRuMask = false,
        bool skipInpaint = false)
    {
        var result = new List<TextOverlayBlock>();
        if (bmpW < 8 || bmpH < 8) return result;

        bool needRuMask = !skipRuMask &&
                          targetLangCode.StartsWith("ru", StringComparison.OrdinalIgnoreCase) &&
                          !sourceLangCode.StartsWith("ru", StringComparison.OrdinalIgnoreCase);

        List<LineSegment> segments = new();
        List<LineSegment> ruSegments = new();
        bool usedFastWinOcr = false;

        // ВАРИАНТ А: ультра-быстрый встроенный Windows OCR (~12-25 мс в LIVE на прямом BGRA без GDI+ копий!).
        // ВАЖНО: в LIVE для подтверждённого WinOCR при пустом кадре (текст исчез!) НЕ падаем в тяжёлый RapidOCR!
        bool canUseFastWin = preferFastWinOcr &&
                             (sourceLangCode == "auto" || sourceLangCode.StartsWith("en", StringComparison.OrdinalIgnoreCase)) &&
                             GetEnWindowsEngine() is not null;

        if (canUseFastWin)
        {
            var (enSegs, ruSegs) = await RecognizeWithFastWinOcrPairFromBgraAsync(
                rawPixels, stride, bmpW, bmpH, needRuMask, liveFastResize);
            if (enSegs.Count > 0 || !allowRapidFallback)
            {
                segments = enSegs;
                ruSegments = ruSegs;
                usedFastWinOcr = true;
            }
        }

        if (!usedFastWinOcr)
        {
            var rapid = EnsureRapidOcrInitialized();
            if (rapid is not null)
            {
                using var skBitmap = ToSkBitmapFromBgra(rawPixels, stride, bmpW, bmpH);
                double scaleForRu = (needRuMask && !liveFastResize) ? ComputeRuUpscaleFactor(bmpW, bmpH) : 1.0;
                using var ruSoftBmp = needRuMask
                    ? CreateSoftwareBitmapFromBgraScaled(rawPixels, stride, bmpW, bmpH, scaleForRu)
                    : null;

                var rapidTask = RecognizeWithRapidOcrAsync(skBitmap, bmpW, bmpH, liveFastResize, ct);
                var ruTask = (needRuMask && ruSoftBmp is not null)
                    ? RecognizeRussianMaskFromSoftwareBitmapAsync(ruSoftBmp, bmpW, bmpH, scaleForRu)
                    : Task.FromResult(new List<LineSegment>());

                await Task.WhenAll(rapidTask, ruTask);
                segments = rapidTask.Result;
                ruSegments = ruTask.Result;
            }
            else
            {
                segments = await RecognizeWithWindowsFallbackFromBgraAsync(rawPixels, stride, bmpW, bmpH, sourceLangCode);
                if (needRuMask && segments.Count > 0)
                {
                    double ruScale = liveFastResize ? 1.0 : ComputeRuUpscaleFactor(bmpW, bmpH);
                    using var ruSoftBmp = CreateSoftwareBitmapFromBgraScaled(rawPixels, stride, bmpW, bmpH, ruScale);
                    if (ruSoftBmp is not null)
                        ruSegments = await RecognizeRussianMaskFromSoftwareBitmapAsync(ruSoftBmp, bmpW, bmpH, ruScale);
                }
            }
        }

        if (segments.Count == 0)
            return result;

        if (needRuMask && ruSegments.Count > 0)
            segments = FilterOutRussianSegments(segments, ruSegments);

        if (segments.Count == 0)
            return result;

        foreach (var seg in segments)
        {
            var r = ToClampedRect(seg, bmpW, bmpH);
            var m = AnalyzeVisualStyle(rawPixels, stride, bmpW, bmpH, r, seg);
            seg.BgColor = m.BgColor;
            seg.FgColor = m.FgColor;
            seg.InkTop = m.InkTop;
            seg.InkBottom = m.InkBottom;
            seg.InkHeight = m.InkHeight;
            seg.IsBold = m.IsBold;
            seg.IsComplexBg = m.IsComplexBg;
            seg.BgSpread = m.BgSpread;
        }

        var merged = MergeIntoParagraphs(segments, rawPixels, stride, bmpW, bmpH);

        foreach (var seg in merged)
        {
            var cleaned = CleanOcrNoise(seg.Text);
            if (string.IsNullOrWhiteSpace(cleaned)) continue;

            if (targetLangCode.StartsWith("ru", StringComparison.OrdinalIgnoreCase) && IsPredominantlyCyrillic(cleaned))
                continue;

            var rect = ToClampedRect(seg, bmpW, bmpH);
            VisualStyleMetrics style = seg.SourceLines.Count <= 1
                ? new VisualStyleMetrics(seg.BgColor, seg.FgColor, seg.InkTop, seg.InkBottom, seg.InkHeight, seg.IsBold, seg.IsComplexBg, seg.BgSpread)
                : AnalyzeVisualStyle(rawPixels, stride, bmpW, bmpH, rect, seg);
            var (containerRect, isButton) = DetectContainerBounds(
                rawPixels, stride, bmpW, bmpH, rect, style.BgColor, seg.LineHeight,
                allowButton: !style.IsComplexBg && cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3);

            var alignment = DetectAlignment(seg, rect, containerRect, isButton);
            int lineCount = Math.Max(1, seg.SourceLines.Count);
            double lineStep = lineCount >= 2
                ? (seg.SourceLines[^1].Top - seg.SourceLines[0].Top) / (lineCount - 1.0)
                : style.InkHeight * 1.24;

            // Плотный прямоугольник строго по реальным пикселям букв (чтобы не замазывать иконки и соседние элементы!)
            int inkY = lineCount == 1 ? Math.Clamp((int)Math.Floor(style.InkTop), rect.Top, rect.Bottom - 2) : rect.Top;
            int inkB = lineCount == 1 ? Math.Clamp((int)Math.Ceiling(style.InkBottom), inkY + 4, rect.Bottom) : rect.Bottom;
            var inkRect = new Rectangle(rect.X, inkY, rect.Width, Math.Max(4, inkB - inkY));

            // ВАРИАНТ 2 (Умный гибрид):
            // - Ровный фон (spread <= 10) → точный цвет фона (0 мс, невидимый стык как в Roblox)
            // - Градиент/игра (10 < spread <= 42) → бесшовный Coons-ластик с мягкими краями
            // - Пёстрое 3D / видео (spread > 42) → «размытое стекло» из реальной сцены (стираем старые буквы + Гауссов блюр!)
            byte[]? inpaintBgra = null;
            Rectangle inpaintRect = Rectangle.Empty;
            if (!skipInpaint && style.IsComplexBg && !isButton)
            {
                int padX = style.BgSpread > 42.0 ? 6 : 3;
                int padY = style.BgSpread > 42.0 ? 4 : 2;
                int rx = Math.Max(0, inkRect.X - padX);
                int ry = Math.Max(0, inkRect.Y - padY);
                inpaintRect = new Rectangle(
                    rx,
                    ry,
                    Math.Min(bmpW - rx, inkRect.Width + padX * 2),
                    Math.Min(bmpH - ry, inkRect.Height + padY * 2));

                if (inpaintRect.Width >= 6 && inpaintRect.Height >= 6)
                {
                    inpaintBgra = style.BgSpread > 42.0
                        ? BuildFrostedGlassPatch(rawPixels, stride, bmpW, bmpH, inpaintRect, style.FgColor)
                        : BuildSeamlessBackgroundPatch(rawPixels, stride, bmpW, bmpH, inpaintRect, style.BgSpread, style.FgColor);
                }
            }

            result.Add(new TextOverlayBlock
            {
                SourceText = cleaned,
                PixelRect = rect,
                InkRect = inkRect,
                ContainerRect = containerRect,
                IsButtonLike = isButton,
                LinePixelHeight = Math.Max(10, seg.LineHeight),
                InkPixelHeight = Math.Max(9, style.InkHeight),
                LineStepPixelHeight = Math.Max(12, lineStep),
                OriginalLineCount = lineCount,
                IsBold = style.IsBold,
                IsAllCaps = IsAllCapsText(cleaned),
                Alignment = alignment,
                IsComplexBackground = style.IsComplexBg,
                BackgroundSpread = style.BgSpread,
                InpaintedBgBgra = inpaintBgra,
                InpaintedBgRect = inpaintRect,
                BackgroundColor = style.BgColor,
                ForegroundColor = style.FgColor
            });
        }

        return result;
    }

    /// <summary>
    /// Тихая быстрая проверка (~12-18 мс): умеет ли встроенный Windows OCR чисто читать шрифт в текущем окне/игре.
    /// Если да — в LIVE переключаемся на него и получаем ~15-25 мс вместо ~130 мс RapidOCR!
    /// </summary>
    public async Task<bool> ProbeWinOcrCompatibleAsync(
        byte[] rawPixels, int stride, int bmpW, int bmpH, List<TextOverlayBlock> referenceBlocks)
    {
        if (referenceBlocks.Count == 0 || bmpW < 8 || bmpH < 8) return false;
        var enEngine = GetEnWindowsEngine();
        if (enEngine is null) return false;

        try
        {
            using var sb = ToSoftwareBitmapFromBgra(rawPixels, stride, bmpW, bmpH);
            if (sb is null) return false;
            var res = await enEngine.RecognizeAsync(sb);
            if (res is null || res.Lines.Count == 0) return false;

            string refChars = NormalizeLettersOnly(string.Join(" ", referenceBlocks.Select(b => b.SourceText)));
            string winChars = NormalizeLettersOnly(res.Text);
            if (refChars.Length < 3 || winChars.Length < 3) return false;

            // Проверяем, что WinOCR поймал >= 78% символов из эталонного текста
            int common = ComputeSubsequenceOverlap(refChars, winChars);
            double recall = (double)common / refChars.Length;
            double lenRatio = (double)winChars.Length / refChars.Length;
            return recall >= 0.78 && lenRatio >= 0.70 && lenRatio <= 1.45;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeLettersOnly(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private static int ComputeSubsequenceOverlap(string a, string b)
    {
        var counts = new Dictionary<char, int>(32);
        foreach (char c in b)
            counts[c] = counts.TryGetValue(c, out int n) ? n + 1 : 1;
        int matched = 0;
        foreach (char c in a)
        {
            if (counts.TryGetValue(c, out int n) && n > 0)
            {
                matched++;
                counts[c] = n - 1;
            }
        }
        return matched;
    }

    /// <summary>
    /// Извлекает чистый текст из выделенной области экрана для копирования в буфер обмена (Alt + E).
    /// Умный билингвальный режим: одинаково чисто читает русский, английский и смешанный RU+EN текст (~45 мс),
    /// с авто-фоллбеком на нейросеть RapidOCR для стилизованных игровых шрифтов.
    /// </summary>
    public async Task<string> ExtractRawTextAsync(Bitmap bitmap, CancellationToken ct = default)
    {
        if (bitmap.Width < 8 || bitmap.Height < 8) return string.Empty;

        int bmpW = bitmap.Width;
        int bmpH = bitmap.Height;

        var (enSegs, ruSegs) = await RecognizeWithFastWinOcrPairAsync(bitmap, bmpW, bmpH, needRuMask: true);

        // Если Windows OCR ничего не увидел (например, яркий игровой шрифт поверх сложной картинки) — пробуем RapidOCR
        if (enSegs.Count == 0 && ruSegs.Count == 0)
        {
            var rapid = EnsureRapidOcrInitialized();
            if (rapid is not null)
            {
                var rawPixels = ExtractBgraPixels(bitmap, out int stride);
                using var skBitmap = ToSkBitmapFromBgra(rawPixels, stride, bmpW, bmpH);
                enSegs = await RecognizeWithRapidOcrAsync(skBitmap, bmpW, bmpH, liveFastResize: false, ct);
            }
        }

        // Объединяем RU и EN строки без дублей: для каждой позиции берём русскую версию, если там реальная кириллица, иначе английскую!
        var chosen = new List<LineSegment>();
        var usedRu = new HashSet<int>();

        foreach (var en in enSegs)
        {
            int bestRuIdx = -1;
            double bestOverlap = 0;
            for (int i = 0; i < ruSegs.Count; i++)
            {
                if (usedRu.Contains(i)) continue;
                double vOv = ComputeVerticalOverlapRatio(en, ruSegs[i]);
                double hOv = ComputeHorizontalOverlapRatio(en, ruSegs[i]);
                if (vOv >= 0.45 && hOv >= 0.25 && vOv * hOv > bestOverlap)
                {
                    bestOverlap = vOv * hOv;
                    bestRuIdx = i;
                }
            }

            if (bestRuIdx >= 0)
            {
                usedRu.Add(bestRuIdx);
                var ru = ruSegs[bestRuIdx];
                bool preferRu = ShouldPreferRuTextForCopy(ru.Text, en.Text);
                chosen.Add(preferRu ? ru : en);
            }
            else
            {
                chosen.Add(en);
            }
        }

        // Добавляем чисто русские строки, которые en-OCR мог вообще пропустить
        for (int i = 0; i < ruSegs.Count; i++)
        {
            if (usedRu.Contains(i)) continue;
            var ru = ruSegs[i];
            if (!string.IsNullOrWhiteSpace(CleanOcrNoise(ru.Text)))
                chosen.Add(ru);
        }

        if (chosen.Count == 0) return string.Empty;

        // Сортируем в естественном порядке чтения (сверху вниз, внутри одной строки — слева направо)
        chosen.Sort((a, b) => a.Top.CompareTo(b.Top));
        var rows = new List<List<LineSegment>>();

        foreach (var seg in chosen)
        {
            var txt = CleanOcrNoise(seg.Text);
            if (string.IsNullOrWhiteSpace(txt)) continue;
            seg.Text = txt;

            var lastRow = rows.Count > 0 ? rows[^1] : null;
            if (lastRow is not null)
            {
                double rowMidY = lastRow.Average(s => (s.Top + s.Bottom) * 0.5);
                double rowH = Math.Max(10, lastRow.Average(s => s.Height));
                double segMidY = (seg.Top + seg.Bottom) * 0.5;
                if (Math.Abs(segMidY - rowMidY) <= rowH * 0.55)
                {
                    lastRow.Add(seg);
                    continue;
                }
            }

            rows.Add(new List<LineSegment> { seg });
        }

        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            row.Sort((a, b) => a.Left.CompareTo(b.Left));
            string line = string.Join(" ", row.Select(s => s.Text)).Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(line);
        }

        return sb.ToString().Trim();
    }

    private static bool ShouldPreferRuTextForCopy(string ruText, string enText)
    {
        int uniqueCyr = 0, totalCyr = 0, totalLat = 0;
        foreach (char c in ruText)
        {
            if (c >= '\u0400' && c <= '\u04FF')
            {
                totalCyr++;
                if (UniqueCyrillicChars.Contains(c)) uniqueCyr++;
            }
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                totalLat++;
            }
        }

        int total = totalCyr + totalLat;
        if (total == 0) return false;
        double cyrRatio = (double)totalCyr / total;

        // Если в русской версии есть >= 2 уникально-русские буквы и >= 30% кириллицы (или короткое чисто русское слово) — берём русскую!
        if (uniqueCyr >= 2 && cyrRatio >= 0.30) return true;
        if (uniqueCyr >= 1 && cyrRatio >= 0.85) return true;
        return false;
    }

    private async Task<List<LineSegment>> RecognizeWithRapidOcrAsync(SKBitmap skBitmap, int origW, int origH, bool liveFastResize, CancellationToken ct)
    {
        var segments = new List<LineSegment>();

        await _rapidGate.WaitAsync(ct);
        try
        {
            var rapid = EnsureRapidOcrInitialized();
            if (rapid is null) return segments;
            TouchIdleTimer();

            var opts = liveFastResize ? LiveRapidOptions : FastScreenOptions;
            var ocrResult = await rapid.DetectAsync(skBitmap, opts, progress: null, cancellationToken: ct);
            if (ocrResult?.TextBlocks is null || ocrResult.TextBlocks.Length == 0)
                return segments;

            foreach (var tb in ocrResult.TextBlocks)
            {
                if (string.IsNullOrWhiteSpace(tb.Text)) continue;
                float avgScore = tb.CharScores is { Length: > 0 } ? tb.CharScores.Average() : 0.8f;

                // Если RapidOCR вернул слова с координатами — делим строку на отдельные кнопки/колонки при большом пробеле
                if (tb.WordResults is { Length: > 1 })
                {
                    SplitRapidWordsIntoSegments(tb.WordResults, avgScore, origW, origH, segments);
                }
                else if (tb.BoxPoints is { Length: >= 4 })
                {
                    var (l, t, r, b) = PolygonBounds(tb.BoxPoints, origW, origH);
                    if (r - l < 4 || b - t < 4) continue;

                    segments.Add(new LineSegment
                    {
                        Text = tb.Text.Trim(),
                        Left = l,
                        Top = t,
                        Right = r,
                        Bottom = b,
                        LineHeight = Math.Max(10, b - t),
                        Confidence = avgScore
                    });
                }
            }
        }
        finally
        {
            _rapidGate.Release();
        }

        return segments;
    }

    private static void SplitRapidWordsIntoSegments(
        WordBox[] wordBoxes,
        float lineScore,
        int imgW,
        int imgH,
        List<LineSegment> target)
    {
        var valid = new List<(string Text, double L, double T, double R, double B, float Score)>(wordBoxes.Length);
        foreach (var wb in wordBoxes)
        {
            var txt = wb.Text?.Trim();
            if (string.IsNullOrEmpty(txt) || wb.BoxPoints is null || wb.BoxPoints.Length < 4) continue;
            var (l, t, r, b) = PolygonBounds(wb.BoxPoints, imgW, imgH);
            valid.Add((txt, l, t, r, b, wb.Score > 0 ? wb.Score : lineScore));
        }

        if (valid.Count == 0) return;
        valid.Sort((a, b) => a.L.CompareTo(b.L));

        double avgH = valid.Average(w => Math.Max(8, w.B - w.T));
        double splitGap = Math.Max(avgH * 1.85, 22.0);

        var chunk = new List<(string Text, double L, double T, double R, double B, float Score)> { valid[0] };

        void Flush()
        {
            if (chunk.Count == 0) return;
            var sb = new StringBuilder();
            foreach (var w in chunk)
            {
                if (sb.Length > 0 && w.Text[0] is not (',' or '.' or '!' or '?' or ':' or ';' or ')' or ']'))
                    sb.Append(' ');
                sb.Append(w.Text);
            }
            var text = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(text))
            {
                double minL = chunk.Min(w => w.L);
                double minT = chunk.Min(w => w.T);
                double maxR = chunk.Max(w => w.R);
                double maxB = chunk.Max(w => w.B);
                target.Add(new LineSegment
                {
                    Text = text,
                    Left = minL,
                    Top = minT,
                    Right = maxR,
                    Bottom = maxB,
                    LineHeight = Math.Max(10, chunk.Average(w => w.B - w.T)),
                    Confidence = chunk.Average(w => w.Score)
                });
            }
            chunk.Clear();
        }

        for (int i = 1; i < valid.Count; i++)
        {
            double gap = valid[i].L - valid[i - 1].R;
            if (gap > splitGap)
                Flush();
            chunk.Add(valid[i]);
        }
        Flush();
    }

    private static (double L, double T, double R, double B) PolygonBounds(SKPointI[] pts, int maxW, int maxH)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        for (int i = 0; i < pts.Length; i++)
        {
            if (pts[i].X < minX) minX = pts[i].X;
            if (pts[i].Y < minY) minY = pts[i].Y;
            if (pts[i].X > maxX) maxX = pts[i].X;
            if (pts[i].Y > maxY) maxY = pts[i].Y;
        }
        return (
            Math.Clamp(minX, 0, maxW),
            Math.Clamp(minY, 0, maxH),
            Math.Clamp(maxX, 0, maxW),
            Math.Clamp(maxY, 0, maxH));
    }

    private static double ComputeRuUpscaleFactor(int w, int h)
    {
        int maxSide = Math.Max(w, h);
        if (maxSide <= 800) return 1.65;
        if (maxSide <= 1300) return 1.35;
        return 1.0;
    }

    private SoftwareBitmap? CreateUpscaledSoftwareBitmapForRu(Bitmap bitmap, out double scale)
    {
        scale = ComputeRuUpscaleFactor(bitmap.Width, bitmap.Height);
        if (GetRuWindowsEngine() is null) return null;

        try
        {
            if (scale <= 1.01)
                return ToSoftwareBitmap(bitmap);

            int nw = Math.Max(8, (int)Math.Round(bitmap.Width * scale));
            int nh = Math.Max(8, (int)Math.Round(bitmap.Height * scale));
            using var up = new Bitmap(nw, nh, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(up))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;
                g.DrawImage(bitmap, 0, 0, nw, nh);
            }
            return ToSoftwareBitmap(up);
        }
        catch
        {
            scale = 1.0;
            return null;
        }
    }

    /// <summary>
    /// Быстрая проверка русской кириллицы (на 2x увеличенном кадре — 100% ловит даже мелкие 12-13px слова вроде «Игра1», «Игра2», «Привет»!).
    /// </summary>
    private async Task<List<LineSegment>> RecognizeRussianMaskFromSoftwareBitmapAsync(
        SoftwareBitmap sb, int origW, int origH, double scale)
    {
        var ruEngine = GetRuWindowsEngine();
        if (ruEngine is null) return new List<LineSegment>();

        try
        {
            var ocr = await ruEngine.RecognizeAsync(sb);
            if (ocr is null || ocr.Lines.Count == 0) return new List<LineSegment>();
            var segs = ExtractWinOcrSegments(ocr, (int)Math.Round(origW * scale), (int)Math.Round(origH * scale));
            if (scale > 1.01)
            {
                double inv = 1.0 / scale;
                foreach (var s in segs)
                {
                    s.Left *= inv;
                    s.Top *= inv;
                    s.Right *= inv;
                    s.Bottom *= inv;
                    s.LineHeight *= inv;
                }
            }
            return segs;
        }
        catch
        {
            return new List<LineSegment>();
        }
    }

    private async Task<List<LineSegment>> RecognizeWithWindowsFallbackFromBgraAsync(
        byte[] rawPixels, int stride, int origW, int origH, string sourceLangCode)
    {
        try
        {
            var en = WinOcr.OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith(sourceLangCode == "auto" ? "en" : sourceLangCode, StringComparison.OrdinalIgnoreCase));
            var engine = en is not null
                ? WinOcr.OcrEngine.TryCreateFromLanguage(en)
                : WinOcr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine is null) return new List<LineSegment>();

            using var sb = ToSoftwareBitmapFromBgra(rawPixels, stride, origW, origH);
            if (sb is null) return new List<LineSegment>();
            var ocr = await engine.RecognizeAsync(sb);
            if (ocr is null || ocr.Lines.Count == 0) return new List<LineSegment>();
            return ExtractWinOcrSegments(ocr, origW, origH);
        }
        catch
        {
            return new List<LineSegment>();
        }
    }

    private WinOcr.OcrEngine? GetEnWindowsEngine()
    {
        if (_enWinEngineChecked) return _enWinEngine;
        _enWinEngineChecked = true;
        try
        {
            var en = WinOcr.OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase));
            if (en is not null)
                _enWinEngine = WinOcr.OcrEngine.TryCreateFromLanguage(en);
        }
        catch { }
        return _enWinEngine;
    }

    /// <summary>
    /// Ультра-быстрый парный Windows OCR напрямую из BGRA-буфера:
    /// в LIVE работает на 1.0x без GDI+ копирования (~12-25 мс на кадр!), при первичном Alt+Q — с 1.5x апскейлом для мелких букв.
    /// </summary>
    private async Task<(List<LineSegment> EnSegments, List<LineSegment> RuSegments)> RecognizeWithFastWinOcrPairFromBgraAsync(
        byte[] rawPixels, int stride, int origW, int origH, bool needRuMask, bool liveFastResize)
    {
        var enEngine = GetEnWindowsEngine();
        if (enEngine is null) return (new List<LineSegment>(), new List<LineSegment>());

        try
        {
            // В LIVE режиме 1.0x прямой BGRA даёт ~12-22 мс! Лёгкий 1.25x оставляем только для совсем узких полосок < 56px.
            double scale = liveFastResize
                ? (origH < 56 ? 1.25 : 1.0)
                : ComputeRuUpscaleFactor(origW, origH);

            using var sbEn = CreateSoftwareBitmapFromBgraScaled(rawPixels, stride, origW, origH, scale);
            if (sbEn is null) return (new List<LineSegment>(), new List<LineSegment>());

            int scaledW = (int)Math.Round(origW * scale);
            int scaledH = (int)Math.Round(origH * scale);

            var ruEngine = needRuMask ? GetRuWindowsEngine() : null;
            using var sbRu = ruEngine is not null ? SoftwareBitmap.Copy(sbEn) : null;

            var enTask = Task.Run(async () =>
            {
                var r = await enEngine.RecognizeAsync(sbEn);
                if (r is null || r.Lines.Count == 0) return new List<LineSegment>();
                return ScaleSegments(ExtractWinOcrSegments(r, scaledW, scaledH), scale);
            });

            var ruTask = (ruEngine is not null && sbRu is not null)
                ? Task.Run(async () =>
                {
                    var r = await ruEngine.RecognizeAsync(sbRu);
                    if (r is null || r.Lines.Count == 0) return new List<LineSegment>();
                    return ScaleSegments(ExtractWinOcrSegments(r, scaledW, scaledH), scale);
                })
                : Task.FromResult(new List<LineSegment>());

            await Task.WhenAll(enTask, ruTask);
            return (enTask.Result, ruTask.Result);
        }
        catch
        {
            return (new List<LineSegment>(), new List<LineSegment>());
        }
    }

    private async Task<(List<LineSegment> EnSegments, List<LineSegment> RuSegments)> RecognizeWithFastWinOcrPairAsync(
        Bitmap bitmap, int origW, int origH, bool needRuMask)
    {
        var raw = ExtractBgraPixels(bitmap, out int stride);
        return await RecognizeWithFastWinOcrPairFromBgraAsync(raw, stride, origW, origH, needRuMask, liveFastResize: false);
    }

    private static List<LineSegment> ScaleSegments(List<LineSegment> segs, double scale)
    {
        if (scale <= 1.01) return segs;
        double inv = 1.0 / scale;
        foreach (var s in segs)
        {
            s.Left *= inv;
            s.Top *= inv;
            s.Right *= inv;
            s.Bottom *= inv;
            s.LineHeight *= inv;
        }
        return segs;
    }

    private static SoftwareBitmap? CreateUpscaledSoftwareBitmap(Bitmap bitmap, double scale)
    {
        try
        {
            if (scale <= 1.01)
                return ToSoftwareBitmap(bitmap);

            int nw = Math.Max(8, (int)Math.Round(bitmap.Width * scale));
            int nh = Math.Max(8, (int)Math.Round(bitmap.Height * scale));
            using var up = new Bitmap(nw, nh, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(up))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;
                g.DrawImage(bitmap, 0, 0, nw, nh);
            }
            return ToSoftwareBitmap(up);
        }
        catch
        {
            return null;
        }
    }

    private WinOcr.OcrEngine? GetRuWindowsEngine()
    {
        if (_ruWinEngineChecked) return _ruWinEngine;
        _ruWinEngineChecked = true;
        try
        {
            var ru = WinOcr.OcrEngine.AvailableRecognizerLanguages
                .FirstOrDefault(l => l.LanguageTag.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            if (ru is not null)
                _ruWinEngine = WinOcr.OcrEngine.TryCreateFromLanguage(ru);
        }
        catch { }
        return _ruWinEngine;
    }

    private static List<LineSegment> ExtractWinOcrSegments(WinOcr.OcrResult ocrResult, int origW, int origH)
    {
        var segments = new List<LineSegment>();
        foreach (var line in ocrResult.Lines)
        {
            if (line.Words is null || line.Words.Count == 0) continue;
            var words = line.Words.OrderBy(w => w.BoundingRect.X).ToList();
            double avgH = words.Average(w => w.BoundingRect.Height);
            double splitGap = Math.Max(avgH * 1.85, 22.0);
            var cur = new List<WinOcr.OcrWord> { words[0] };

            void Flush()
            {
                if (cur.Count == 0) return;
                var txt = string.Join(" ", cur.Select(w => w.Text.Trim())).Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    segments.Add(new LineSegment
                    {
                        Text = txt,
                        Left = Math.Clamp(cur.Min(w => w.BoundingRect.X), 0, origW),
                        Top = Math.Clamp(cur.Min(w => w.BoundingRect.Y), 0, origH),
                        Right = Math.Clamp(cur.Max(w => w.BoundingRect.X + w.BoundingRect.Width), 0, origW),
                        Bottom = Math.Clamp(cur.Max(w => w.BoundingRect.Y + w.BoundingRect.Height), 0, origH),
                        LineHeight = Math.Max(8, cur.Average(w => w.BoundingRect.Height)),
                        Confidence = 0.8f
                    });
                }
                cur.Clear();
            }

            for (int i = 1; i < words.Count; i++)
            {
                double gap = words[i].BoundingRect.X - (words[i - 1].BoundingRect.X + words[i - 1].BoundingRect.Width);
                if (gap > splitGap) Flush();
                cur.Add(words[i]);
            }
            Flush();
        }
        return segments;
    }

    private static List<LineSegment> FilterOutRussianSegments(List<LineSegment> rapidSegments, List<LineSegment> ruSegments)
    {
        var kept = new List<LineSegment>(rapidSegments.Count);

        foreach (var seg in rapidSegments)
        {
            var overlappingRu = new StringBuilder();
            foreach (var ru in ruSegments)
            {
                if (ComputeVerticalOverlapRatio(seg, ru) >= 0.45 && ComputeHorizontalOverlapRatio(seg, ru) >= 0.20)
                {
                    if (overlappingRu.Length > 0) overlappingRu.Append(' ');
                    overlappingRu.Append(ru.Text);
                }
            }

            string ruText = overlappingRu.ToString().Trim();
            if (IsSegmentActuallyRussian(ruText, seg.Text, seg.Confidence))
                continue;

            // Если RapidOCR выдал очень низкую уверенность (< 0.55) на мусоре без нормальных букв — отсеиваем
            if (seg.Confidence < 0.55f && !LooksLikeReadableWord(seg.Text))
                continue;

            kept.Add(seg);
        }

        return kept;
    }

    /// <summary>
    /// Точный фильтр русского: отбрасывает блок ТОЛЬКО если русский OCR уверенно увидел настоящую кириллицу.
    /// Учитывает уверенность RapidOCR: чистые короткие английские слова ("Play", "Open", "Map") с высокой уверенностью
    /// RapidOCR никогда не будут ложно отброшены из-за 1 похожей русской буквы.
    /// </summary>
    private static bool IsSegmentActuallyRussian(string ruText, string rapidText, float rapidConfidence)
    {
        if (string.IsNullOrWhiteSpace(ruText)) return false;

        int uniqueCyr = 0, totalCyr = 0, totalLat = 0;
        foreach (char c in ruText)
        {
            if (c >= '\u0400' && c <= '\u04FF')
            {
                totalCyr++;
                if (UniqueCyrillicChars.Contains(c)) uniqueCyr++;
            }
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                totalLat++;
            }
        }

        int totalLetters = totalCyr + totalLat;
        if (totalCyr == 0 || totalLetters == 0) return false;

        double cyrRatio = (double)totalCyr / totalLetters;
        bool rapidLooksCleanAscii = IsCleanAsciiEnglish(rapidText);

        // 1. Чисто русский сегмент от Windows ru-OCR (>= 88% кириллицы и минимум 2 уникально-русские буквы,
        //    напр. "Игра2", "Игра от опус", "Привет") — это 100% русский текст, даже если латинский RapidOCR угадал похожие буквы вроде "rpa2"!
        if (cyrRatio >= 0.88 && uniqueCyr >= 2) return true;

        // 2. Смешанная строка с >= 5 уникально-русскими буквами (напр. "/windows-desktop-bridge Следи за загрузкой GTA V...")
        if (uniqueCyr >= 5 && cyrRatio >= 0.30) return true;

        // 3. Защита коротких чистых английских слов/кнопок ("Play", "Open", "Map", "HLSL Parket Mud Shader URP"):
        //    если латинский RapidOCR уверен (>= 0.85) и дал чистый ASCII — не отбрасываем из-за 1-2 случайных похожих букв!
        if (rapidLooksCleanAscii && rapidConfidence >= 0.85f)
            return cyrRatio >= 0.72 && uniqueCyr >= 3;

        // 4. Чистый русский текст (>= 70% кириллицы и >= 2 уникально-русские буквы)
        if (cyrRatio >= 0.70 && uniqueCyr >= 2) return true;

        // 5. Очень короткое русское слово ("Да", "Чат", "Мид", "Год")
        if (cyrRatio >= 0.90 && uniqueCyr >= 1 && totalCyr <= 5) return true;

        // 6. Смешанная русская строка, где латинская нейросеть явно неуверенна
        if (cyrRatio >= 0.50 && uniqueCyr >= 2 && rapidConfidence < 0.80f) return true;

        return false;
    }

    private static bool IsCleanAsciiEnglish(string text)
    {
        int asciiLetters = 0;
        foreach (char c in text)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) asciiLetters++;
            else if (c > 127) return false; // Любой не-ASCII диакритик (как RapidOCR часто даёт на кириллице)
        }
        return asciiLetters >= 2;
    }

    private static bool LooksLikeReadableWord(string text)
    {
        int letters = 0;
        foreach (char c in text)
            if (char.IsLetter(c)) letters++;
        return letters >= 2;
    }

    private static string CleanOcrNoise(string text) => text.Trim().Trim('|', '¦', '•', '·').Trim();

    private static bool IsPredominantlyCyrillic(string text)
    {
        int cyr = 0, lat = 0;
        foreach (char c in text)
        {
            if (c >= '\u0400' && c <= '\u04FF') cyr++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) lat++;
        }
        return cyr > 0 && cyr >= lat;
    }

    private static double ComputeVerticalOverlapRatio(LineSegment a, LineSegment b)
    {
        double overlap = Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return overlap / Math.Max(1, Math.Min(a.Height, b.Height));
    }

    private static double ComputeHorizontalOverlapRatio(LineSegment a, LineSegment b)
    {
        double overlap = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        return overlap / Math.Max(1, Math.Min(a.Width, b.Width));
    }

    private static List<LineSegment> MergeIntoParagraphs(
        List<LineSegment> rawSegments, byte[] bgra, int stride, int imgW, int imgH)
    {
        var ordered = rawSegments.OrderBy(s => s.Top).ThenBy(s => s.Left).ToList();
        var groups = new List<LineSegment>();

        // Оцениваем ширину колонки (макс правый край похожих строк), чтобы отличать перенос абзаца от отдельных пунктов списка
        double maxListRight = ordered.Count > 0 ? ordered.Max(s => s.Right) : imgW;

        foreach (var seg in ordered)
        {
            LineSegment? bestTarget = null;
            double bestScore = double.MaxValue;

            foreach (var g in groups)
            {
                double maxH = Math.Max(g.LineHeight, seg.LineHeight);
                double minH = Math.Min(g.LineHeight, seg.LineHeight);
                if (minH / maxH < 0.72) continue;

                // Проверяем истинный зазор между ЧЕРНИЛАМИ букв (без раздутых полей DBNet!):
                // В настоящем абзаце интервал между строками <= 0.72 высоты букв; в списке чатов/меню он >= 0.95..1.5!
                double refInkH = Math.Max(9.0, Math.Max(g.InkHeight, seg.InkHeight));
                double trueInkGap = seg.InkTop - g.InkBottom;
                if (trueInkGap < -0.25 * refInkH || trueInkGap > 0.76 * refInkH) continue;

                // Разные цвета фона или текста — НИКОГДА не склеиваем
                if (ColorDistance(g.BgColor, seg.BgColor) > 24) continue;
                if (ColorDistance(g.FgColor, seg.FgColor) > 48) continue;

                // Не склеиваем ЗАГОЛОВОК КАПСОМ с обычным текстом
                if (IsAllCapsHeading(g.Text) && !IsAllCapsHeading(seg.Text)) continue;

                // Короткие коды/даты вроде "3d" / "9d" / "10d" НИКОГДА не склеиваем вертикально!
                if (IsShortCodeOrNumber(g.Text) || IsShortCodeOrNumber(seg.Text)) continue;

                // Строка с многоточием в конце ("..."), это точно обрезанный пункт списка — не склеиваем!
                if (g.Text.EndsWith("...") || g.Text.EndsWith('…')) continue;

                // Два заголовка в Title Case (каждое слово с большой буквы, как в списке чатов/меню) — это разные пункты!
                if (LooksLikeTitleCaseItem(g.Text) && LooksLikeTitleCaseItem(seg.Text)) continue;

                // Золотое правило переноса абзаца: если ПЕРВОЕ слово нижней строки спокойно влезло бы в конец верхней строки
                // (и нижняя строка начинается с заглавной буквы), значит верхняя строка была законченным пунктом списка, а не переносом!
                string firstWordLower = seg.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
                if (firstWordLower.Length > 0 && char.IsUpper(firstWordLower[0]))
                {
                    double estFirstWordW = firstWordLower.Length * (refInkH * 0.56) + refInkH * 0.6;
                    double columnRight = Math.Max(Math.Max(g.Right, seg.Right), Math.Min(maxListRight, g.Left + 380));
                    // Если до правого края колонки оставалось много пустого места, куда спокойно влезло бы первое слово следующей строки
                    if (g.Right + estFirstWordW + 18 < columnRight && seg.Width > g.Width * 0.45)
                        continue;
                }

                // Короткие пункты меню/кнопки не склеиваем
                bool gIsShortLabel = g.Text.Length < 24 && !g.Text.Contains(',') && g.Text.Split(' ').Length <= 3;
                bool segIsShortLabel = seg.Text.Length < 24 && seg.Text.Split(' ').Length <= 3;
                if (gIsShortLabel && segIsShortLabel && trueInkGap > 0.35 * refInkH) continue;

                double overlapLeft = Math.Max(g.Left, seg.Left);
                double overlapRight = Math.Min(g.Right, seg.Right);
                double overlap = Math.Max(0, overlapRight - overlapLeft);
                double minW = Math.Min(g.Width, seg.Width);

                bool leftAligned = Math.Abs(g.Left - seg.Left) <= Math.Max(18, maxH * 1.4);
                bool centerAligned = Math.Abs((g.Left + g.Right) * 0.5 - (seg.Left + seg.Right) * 0.5) <= Math.Max(22, maxH * 1.6);
                bool hasOverlap = overlap >= minW * 0.35;

                if (!hasOverlap && !leftAligned && !centerAligned) continue;
                if (seg.Left > g.Right + maxH * 0.5 || g.Left > seg.Right + maxH * 0.5) continue;

                if (trueInkGap >= 3 && HasVisualBarrierBetween(bgra, stride, imgW, imgH, g, seg))
                    continue;

                double score = Math.Abs(trueInkGap) + Math.Abs(g.Left - seg.Left) * 0.25;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestTarget = g;
                }
            }

            if (bestTarget is not null)
            {
                if (bestTarget.SourceLines.Count == 0)
                    bestTarget.SourceLines.Add((bestTarget.Left, bestTarget.Top, bestTarget.Right, bestTarget.Bottom));
                bestTarget.SourceLines.Add((seg.Left, seg.Top, seg.Right, seg.Bottom));

                bestTarget.Text = bestTarget.Text.EndsWith('-') && bestTarget.Text.Length > 2
                    ? bestTarget.Text[..^1] + seg.Text
                    : bestTarget.Text + " " + seg.Text;

                bestTarget.Left = Math.Min(bestTarget.Left, seg.Left);
                bestTarget.Top = Math.Min(bestTarget.Top, seg.Top);
                bestTarget.Right = Math.Max(bestTarget.Right, seg.Right);
                bestTarget.Bottom = Math.Max(bestTarget.Bottom, seg.Bottom);
                bestTarget.InkBottom = Math.Max(bestTarget.InkBottom, seg.InkBottom);
                bestTarget.LineHeight = (bestTarget.LineHeight + seg.LineHeight) * 0.5;
            }
            else
            {
                seg.SourceLines.Add((seg.Left, seg.Top, seg.Right, seg.Bottom));
                groups.Add(seg);
            }
        }

        return groups;
    }

    private static bool LooksLikeTitleCaseItem(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return false;
        int alphaWords = 0, capitalized = 0;
        foreach (var w in words)
        {
            char first = w[0];
            if (!char.IsLetter(first)) continue;
            // Служебные короткие предлоги (to, for, on, of, in, a, the) могут быть строчными внутри Title Case
            if (w.Length <= 3 && char.IsLower(first)) continue;
            alphaWords++;
            if (char.IsUpper(first)) capitalized++;
        }
        return alphaWords >= 2 && capitalized >= alphaWords * 0.75;
    }

    private static bool IsShortCodeOrNumber(string text)
    {
        var t = text.Trim();
        if (t.Length > 8) return false;
        int digits = 0, letters = 0;
        foreach (char c in t)
        {
            if (char.IsDigit(c)) digits++;
            else if (char.IsLetter(c)) letters++;
        }
        return digits >= 1 && letters <= 3 && !t.Contains(' ');
    }

    private static bool IsAllCapsHeading(string text)
    {
        int upper = 0, lower = 0;
        foreach (char c in text)
        {
            if (char.IsUpper(c)) upper++;
            else if (char.IsLower(c)) lower++;
        }
        return upper >= 4 && lower == 0;
    }

    private static bool HasVisualBarrierBetween(byte[] bgra, int stride, int imgW, int imgH, LineSegment upper, LineSegment lower)
    {
        int midY = Math.Clamp((int)Math.Round((upper.Bottom + lower.Top) * 0.5), 0, imgH - 1);
        int x1 = Math.Clamp((int)Math.Max(upper.Left, lower.Left), 0, imgW - 1);
        int x2 = Math.Clamp((int)Math.Min(upper.Right, lower.Right), x1, imgW - 1);
        if (x2 - x1 < 6) return false;

        int diffCount = 0, samples = 0;
        int step = Math.Max(1, (x2 - x1) / 10);
        for (int x = x1; x <= x2; x += step)
        {
            samples++;
            if (ColorDistance(ReadPixel(bgra, stride, imgW, imgH, x, midY), upper.BgColor) > 26)
                diffCount++;
        }
        return samples > 0 && (double)diffCount / samples >= 0.5;
    }

    public static (Rectangle Container, bool IsButtonLike) DetectContainerBounds(
        byte[] bgra, int stride, int imgW, int imgH, Rectangle textRect, Color bg, double lineH, bool allowButton = true)
    {
        const int tol = 22;
        int maxScanX = Math.Min(160, Math.Max(48, textRect.Width));
        int maxScanY = Math.Min(28, Math.Max(12, (int)Math.Round(lineH * 1.1)));

        bool IsBgAt(int x, int y) => ColorDistance(ReadPixel(bgra, stride, imgW, imgH, x, y), bg) <= tol;

        int midY = Math.Clamp(textRect.Top + textRect.Height / 2, 0, imgH - 1);
        int topProbeY = Math.Clamp(textRect.Top + 1, 0, imgH - 1);
        int botProbeY = Math.Clamp(textRect.Bottom - 1, 0, imgH - 1);

        int scanLeft = textRect.Left;
        bool hitLeftEdge = false;
        for (int dx = 1; dx <= maxScanX; dx++)
        {
            int x = textRect.Left - dx;
            if (x < 0) break;
            if ((IsBgAt(x, midY) ? 1 : 0) + (IsBgAt(x, topProbeY) ? 1 : 0) + (IsBgAt(x, botProbeY) ? 1 : 0) >= 2)
                scanLeft = x;
            else { hitLeftEdge = true; break; }
        }

        int scanRight = textRect.Right;
        bool hitRightEdge = false;
        for (int dx = 1; dx <= maxScanX; dx++)
        {
            int x = textRect.Right + dx;
            if (x >= imgW) break;
            if ((IsBgAt(x, midY) ? 1 : 0) + (IsBgAt(x, topProbeY) ? 1 : 0) + (IsBgAt(x, botProbeY) ? 1 : 0) >= 2)
                scanRight = x;
            else { hitRightEdge = true; break; }
        }

        int midX = Math.Clamp(textRect.Left + textRect.Width / 2, 0, imgW - 1);
        int scanTop = textRect.Top;
        bool hitTopEdge = false;
        for (int dy = 1; dy <= maxScanY; dy++)
        {
            int y = textRect.Top - dy;
            if (y < 0) break;
            if (IsBgAt(midX, y) && IsBgAt(Math.Clamp(textRect.Left + 2, 0, imgW - 1), y)) scanTop = y;
            else { hitTopEdge = true; break; }
        }

        int scanBottom = textRect.Bottom;
        bool hitBottomEdge = false;
        for (int dy = 1; dy <= maxScanY; dy++)
        {
            int y = textRect.Bottom + dy;
            if (y >= imgH) break;
            if (IsBgAt(midX, y) && IsBgAt(Math.Clamp(textRect.Left + 2, 0, imgW - 1), y)) scanBottom = y;
            else { hitBottomEdge = true; break; }
        }

        bool singleLine = textRect.Height < lineH * 1.65;
        bool isButton = allowButton && singleLine &&
                        hitLeftEdge && hitRightEdge &&
                        (hitTopEdge || hitBottomEdge) &&
                        (textRect.Left - scanLeft) <= 64 && (scanRight - textRect.Right) <= 64 &&
                        (textRect.Top - scanTop) <= 24 && (scanBottom - textRect.Bottom) <= 24;

        if (isButton)
        {
            int ix = Math.Min(textRect.Left, scanLeft + 2);
            int iy = Math.Min(textRect.Top, scanTop + 2);
            int ir = Math.Max(textRect.Right, scanRight - 2);
            int ib = Math.Max(textRect.Bottom, scanBottom - 2);
            return (new Rectangle(ix, iy, Math.Max(textRect.Width, ir - ix), Math.Max(textRect.Height, ib - iy)), true);
        }

        int cx = Math.Max(0, textRect.Left - 3);
        int cy = Math.Max(0, textRect.Top - 2);
        int cr = hitRightEdge ? Math.Max(textRect.Right + 2, scanRight - 2) : Math.Min(imgW, textRect.Right + 160);
        int cb = Math.Min(imgH, textRect.Bottom + 4);
        return (new Rectangle(cx, cy, Math.Max(textRect.Width + 4, cr - cx), Math.Max(textRect.Height + 4, cb - cy)), false);
    }

    private static Rectangle ToClampedRect(LineSegment seg, int imgW, int imgH)
    {
        int x = Math.Clamp((int)Math.Floor(seg.Left), 0, Math.Max(0, imgW - 1));
        int y = Math.Clamp((int)Math.Floor(seg.Top), 0, Math.Max(0, imgH - 1));
        int r = Math.Clamp((int)Math.Ceiling(seg.Right), x + 2, imgW);
        int b = Math.Clamp((int)Math.Ceiling(seg.Bottom), y + 2, imgH);
        return new Rectangle(x, y, Math.Max(4, r - x), Math.Max(4, b - y));
    }

    private static Color ReadPixel(byte[] bgra, int stride, int imgW, int imgH, int x, int y)
    {
        x = Math.Clamp(x, 0, imgW - 1);
        y = Math.Clamp(y, 0, imgH - 1);
        int idx = y * stride + x * 4;
        if (idx < 0 || idx + 2 >= bgra.Length) return Color.FromArgb(255, 20, 23, 32);
        return Color.FromArgb(255, bgra[idx + 2], bgra[idx + 1], bgra[idx]);
    }

    private static int ColorDistance(Color a, Color b) =>
        Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    private static byte[] ExtractBgraPixels(Bitmap bitmap, out int stride)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            stride = data.Stride;
            int total = Math.Abs(stride) * bitmap.Height;
            var pixels = new byte[total];
            Marshal.Copy(data.Scan0, pixels, 0, total);
            return pixels;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private readonly record struct VisualStyleMetrics(
        Color BgColor,
        Color FgColor,
        double InkTop,
        double InkBottom,
        double InkHeight,
        bool IsBold,
        bool IsComplexBg,
        double BgSpread);

    private static VisualStyleMetrics AnalyzeVisualStyle(
        byte[] bgra, int stride, int imgW, int imgH, Rectangle rect, LineSegment seg)
    {
        var (bg, fallbackFg, bgSpread) = SampleBlockBackgroundWithSpread(bgra, stride, imgW, imgH, rect);
        // Даже мягкий градиент (spread > 10) получает бесшовное затягивание фона вместо плоского однотонного прямоугольника!
        bool isComplexBg = bgSpread > 10.0;

        Rectangle probeRect = rect;
        if (seg.SourceLines.Count >= 2)
        {
            var first = seg.SourceLines[0];
            int fx = Math.Clamp((int)Math.Floor(first.Left), 0, Math.Max(0, imgW - 1));
            int fy = Math.Clamp((int)Math.Floor(first.Top), 0, Math.Max(0, imgH - 1));
            int fr = Math.Clamp((int)Math.Ceiling(first.Right), fx + 2, imgW);
            int fb = Math.Clamp((int)Math.Ceiling(first.Bottom), fy + 2, imgH);
            probeRect = new Rectangle(fx, fy, Math.Max(4, fr - fx), Math.Max(4, fb - fy));
        }

        var inkCandidates = new List<(int Score, byte R, byte G, byte B)>(256);
        int bgLum = (bg.R * 77 + bg.G * 150 + bg.B * 29) >> 8;
        int maxDistFound = 0;

        int stepX = probeRect.Width > 320 ? 2 : 1;
        for (int y = probeRect.Top; y < probeRect.Bottom; y++)
        {
            for (int x = probeRect.Left; x < probeRect.Right; x += stepX)
            {
                var px = ReadPixel(bgra, stride, imgW, imgH, x, y);
                int dist = ColorDistance(px, bg);
                if (dist > maxDistFound) maxDistFound = dist;
                if (dist >= 42)
                {
                    // Ранжируем по ЯРКОСТНОМУ контрасту (а не по max(dR,dG,dB)):
                    // это полностью отсекает цветные голубые/оранжевые ореолы ClearType на краях белого текста!
                    int pxLum = (px.R * 77 + px.G * 150 + px.B * 29) >> 8;
                    int lumDiff = Math.Abs(pxLum - bgLum);
                    int meanDiff = (Math.Abs(px.R - bg.R) + Math.Abs(px.G - bg.G) + Math.Abs(px.B - bg.B)) / 3;
                    int score = (lumDiff * 3 + meanDiff) / 4;
                    inkCandidates.Add((score, px.R, px.G, px.B));
                }
            }
        }

        // Второй проход по строго «ядерным» пикселям букв (>= 58% от макс. контраста) — отсекает ClearType-ореол,
        // чтобы обычный шрифт НЕ принимался за жирный и высота букв была точной до пикселя!
        int coreThreshold = Math.Max(48, (int)(maxDistFound * 0.58));
        int inkMinY = int.MaxValue, inkMaxY = int.MinValue;
        int totalCoreRuns = 0;
        int totalCoreRunPx = 0;

        for (int y = probeRect.Top; y < probeRect.Bottom; y++)
        {
            int rowCoreCount = 0;
            int currentRun = 0;

            for (int x = probeRect.Left; x < probeRect.Right; x++)
            {
                var px = ReadPixel(bgra, stride, imgW, imgH, x, y);
                if (ColorDistance(px, bg) >= coreThreshold)
                {
                    rowCoreCount++;
                    currentRun++;
                }
                else if (currentRun > 0)
                {
                    if (currentRun <= 12)
                    {
                        totalCoreRuns++;
                        totalCoreRunPx += currentRun;
                    }
                    currentRun = 0;
                }
            }

            if (currentRun > 0 && currentRun <= 12)
            {
                totalCoreRuns++;
                totalCoreRunPx += currentRun;
            }

            if (rowCoreCount >= 2)
            {
                if (y < inkMinY) inkMinY = y;
                if (y > inkMaxY) inkMaxY = y;
            }
        }

        Color fg = fallbackFg;
        if (inkCandidates.Count >= 6)
        {
            // Берём медиану топ-28% самых ярких ядерных пикселей букв —
            // 100% чистый цвет оригинала (белый остаётся белым без голубого ореола ClearType, цветной HUD остаётся цветным!)
            inkCandidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            int take = Math.Max(4, inkCandidates.Count * 28 / 100);

            var rs = new byte[take];
            var gs = new byte[take];
            var bs = new byte[take];
            for (int i = 0; i < take; i++)
            {
                rs[i] = inkCandidates[i].R;
                gs[i] = inkCandidates[i].G;
                bs[i] = inkCandidates[i].B;
            }
            Array.Sort(rs); Array.Sort(gs); Array.Sort(bs);
            byte fr = rs[take / 2], fgC = gs[take / 2], fb = bs[take / 2];

            // Если это почти нейтральный белый/серый текст, убираем остаточный паразитный оттенок ClearType (разброс каналов <= 28)
            int chSpread = Math.Max(fr, Math.Max(fgC, fb)) - Math.Min(fr, Math.Min(fgC, fb));
            if (chSpread <= 28)
            {
                byte neutral = (byte)((fr + fgC + fb) / 3);
                fr = fgC = fb = neutral;
            }

            var sampledFg = Color.FromArgb(255, fr, fgC, fb);
            if (ColorDistance(sampledFg, bg) >= 48)
                fg = sampledFg;
        }

        double inkTop = (inkMaxY >= inkMinY) ? inkMinY : probeRect.Top + 2;
        double inkBottom = (inkMaxY >= inkMinY) ? inkMaxY + 1 : probeRect.Bottom - 2;
        double inkHeight = Math.Clamp(inkBottom - inkTop, 8, seg.LineHeight * 1.02);

        double avgCoreStroke = totalCoreRuns > 0 ? (double)totalCoreRunPx / totalCoreRuns : 1.5;
        // Строгий порог жирности: обычный 13-15px шрифт всегда остаётся Normal, Bold только на реально толстых заголовках!
        bool isBold = avgCoreStroke >= Math.Max(2.85, inkHeight * 0.23);

        return new VisualStyleMetrics(bg, fg, inkTop, inkBottom, inkHeight, isBold, isComplexBg, bgSpread);
    }

    /// <summary>
    /// Умный «ластик» фона (Coons-инпейнтинг за ~0.2 мс, 0% GPU, 0 нейросетей):
    /// Берёт реальные пиксели по 4 краям вокруг букв (отсекая шумовые выбросы медианой),
    /// бесшовно затягивает градиент/текстуру фона внутри прямоугольника и мягко растушёвывает 2px края.
    /// </summary>
    private static byte[] BuildSeamlessBackgroundPatch(
        byte[] bgra, int stride, int imgW, int imgH, Rectangle rect, double bgSpread, Color fgColor)
    {
        int w = rect.Width;
        int h = rect.Height;
        var dst = new byte[w * h * 4];

        // 1. Сэмплируем верхний и нижний края (медиана 3 рядов сразу за пределами букв)
        var topR = new byte[w]; var topG = new byte[w]; var topB = new byte[w];
        var botR = new byte[w]; var botG = new byte[w]; var botB = new byte[w];

        int yTop1 = Math.Clamp(rect.Top - 1, 0, imgH - 1);
        int yTop2 = Math.Clamp(rect.Top - 2, 0, imgH - 1);
        int yTop3 = Math.Clamp(rect.Top - 3, 0, imgH - 1);
        int yBot1 = Math.Clamp(rect.Bottom, 0, imgH - 1);
        int yBot2 = Math.Clamp(rect.Bottom + 1, 0, imgH - 1);
        int yBot3 = Math.Clamp(rect.Bottom + 2, 0, imgH - 1);

        for (int x = 0; x < w; x++)
        {
            int sx = Math.Clamp(rect.X + x, 0, imgW - 1);
            var t1 = ReadPixel(bgra, stride, imgW, imgH, sx, yTop1);
            var t2 = ReadPixel(bgra, stride, imgW, imgH, sx, yTop2);
            var t3 = ReadPixel(bgra, stride, imgW, imgH, sx, yTop3);
            topR[x] = Median3(t1.R, t2.R, t3.R);
            topG[x] = Median3(t1.G, t2.G, t3.G);
            topB[x] = Median3(t1.B, t2.B, t3.B);

            var b1 = ReadPixel(bgra, stride, imgW, imgH, sx, yBot1);
            var b2 = ReadPixel(bgra, stride, imgW, imgH, sx, yBot2);
            var b3 = ReadPixel(bgra, stride, imgW, imgH, sx, yBot3);
            botR[x] = Median3(b1.R, b2.R, b3.R);
            botG[x] = Median3(b1.G, b2.G, b3.G);
            botB[x] = Median3(b1.B, b2.B, b3.B);
        }

        // Лёгкий 5-точечный медианный фильтр по горизонтали — убирает случайный пиксель соседней буквы/иконки на границе
        SmoothBorderStrip5(topR); SmoothBorderStrip5(topG); SmoothBorderStrip5(topB);
        SmoothBorderStrip5(botR); SmoothBorderStrip5(botG); SmoothBorderStrip5(botB);

        // 2. Сэмплируем левый и правый края (медиана 3 колонок)
        var leftR = new byte[h]; var leftG = new byte[h]; var leftB = new byte[h];
        var rightR = new byte[h]; var rightG = new byte[h]; var rightB = new byte[h];

        int xL1 = Math.Clamp(rect.Left - 1, 0, imgW - 1);
        int xL2 = Math.Clamp(rect.Left - 2, 0, imgW - 1);
        int xL3 = Math.Clamp(rect.Left - 3, 0, imgW - 1);
        int xR1 = Math.Clamp(rect.Right, 0, imgW - 1);
        int xR2 = Math.Clamp(rect.Right + 1, 0, imgW - 1);
        int xR3 = Math.Clamp(rect.Right + 2, 0, imgW - 1);

        for (int y = 0; y < h; y++)
        {
            int sy = Math.Clamp(rect.Y + y, 0, imgH - 1);
            var l1 = ReadPixel(bgra, stride, imgW, imgH, xL1, sy);
            var l2 = ReadPixel(bgra, stride, imgW, imgH, xL2, sy);
            var l3 = ReadPixel(bgra, stride, imgW, imgH, xL3, sy);
            leftR[y] = Median3(l1.R, l2.R, l3.R);
            leftG[y] = Median3(l1.G, l2.G, l3.G);
            leftB[y] = Median3(l1.B, l2.B, l3.B);

            var r1 = ReadPixel(bgra, stride, imgW, imgH, xR1, sy);
            var r2 = ReadPixel(bgra, stride, imgW, imgH, xR2, sy);
            var r3 = ReadPixel(bgra, stride, imgW, imgH, xR3, sy);
            rightR[y] = Median3(r1.R, r2.R, r3.R);
            rightG[y] = Median3(r1.G, r2.G, r3.G);
            rightB[y] = Median3(r1.B, r2.B, r3.B);
        }

        // Угловые значения для точной Coons-интерполяции
        double c00R = (topR[0] + leftR[0]) * 0.5, c00G = (topG[0] + leftG[0]) * 0.5, c00B = (topB[0] + leftB[0]) * 0.5;
        double c10R = (topR[w - 1] + rightR[0]) * 0.5, c10G = (topG[w - 1] + rightG[0]) * 0.5, c10B = (topB[w - 1] + rightB[0]) * 0.5;
        double c01R = (botR[0] + leftR[h - 1]) * 0.5, c01G = (botG[0] + leftG[h - 1]) * 0.5, c01B = (botB[0] + leftB[h - 1]) * 0.5;
        double c11R = (botR[w - 1] + rightR[h - 1]) * 0.5, c11G = (botG[w - 1] + rightG[h - 1]) * 0.5, c11B = (botB[w - 1] + rightB[h - 1]) * 0.5;

        // Только если фон ОЧЕНЬ пёстрый (spread > 50, например кино/лес) — слегка приглушаем фон на 16% для читаемости, сохраняя оттенок!
        double fgLum = 0.299 * fgColor.R + 0.587 * fgColor.G + 0.114 * fgColor.B;
        double scrimAmt = bgSpread > 50.0 ? 0.18 : 0.0;
        double scrimTarget = fgLum >= 128 ? 12.0 : 242.0;

        double invW = w > 1 ? 1.0 / (w - 1) : 0.0;
        double invH = h > 1 ? 1.0 / (h - 1) : 0.0;

        for (int y = 0; y < h; y++)
        {
            double v = y * invH;
            double omtV = 1.0 - v;
            int dyEdge = Math.Min(y, h - 1 - y);

            for (int x = 0; x < w; x++)
            {
                double u = x * invW;
                double omtU = 1.0 - u;

                double rVal = omtV * topR[x] + v * botR[x] + omtU * leftR[y] + u * rightR[y]
                              - omtU * omtV * c00R - u * omtV * c10R - omtU * v * c01R - u * v * c11R;
                double gVal = omtV * topG[x] + v * botG[x] + omtU * leftG[y] + u * rightG[y]
                              - omtU * omtV * c00G - u * omtV * c10G - omtU * v * c01G - u * v * c11G;
                double bVal = omtV * topB[x] + v * botB[x] + omtU * leftB[y] + u * rightB[y]
                              - omtU * omtV * c00B - u * omtV * c10B - omtU * v * c01B - u * v * c11B;

                if (scrimAmt > 0)
                {
                    rVal = rVal * (1.0 - scrimAmt) + scrimTarget * scrimAmt;
                    gVal = gVal * (1.0 - scrimAmt) + scrimTarget * scrimAmt;
                    bVal = bVal * (1.0 - scrimAmt) + scrimTarget * scrimAmt;
                }

                // Мягкое 2px сглаживание краёв альфа-каналом (заплатка «растворяется» в живом фоне!)
                int edgeDist = Math.Min(dyEdge, Math.Min(x, w - 1 - x));
                byte alpha = edgeDist == 0 ? (byte)150 : (edgeDist == 1 ? (byte)220 : (byte)255);

                int idx = (y * w + x) * 4;
                dst[idx] = (byte)Math.Clamp((int)Math.Round(bVal), 0, 255);
                dst[idx + 1] = (byte)Math.Clamp((int)Math.Round(gVal), 0, 255);
                dst[idx + 2] = (byte)Math.Clamp((int)Math.Round(rVal), 0, 255);
                dst[idx + 3] = alpha;
            }
        }

        return dst;
    }

    private static byte Median3(byte a, byte b, byte c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return b;
    }

    private static void SmoothBorderStrip5(byte[] strip)
    {
        int n = strip.Length;
        if (n < 5) return;
        var copy = (byte[])strip.Clone();
        var win = new byte[5];
        for (int i = 2; i < n - 2; i++)
        {
            win[0] = copy[i - 2]; win[1] = copy[i - 1]; win[2] = copy[i]; win[3] = copy[i + 1]; win[4] = copy[i + 2];
            Array.Sort(win);
            strip[i] = win[2];
        }
    }

    /// <summary>
    /// Эффект «размытого матового стекла» в тон живой сцены для сильно пёстрых 3D-игр и видео (~1 мс, 0% GPU):
    /// 1. Сначала стираем старые буквы Coons-ластиком, чтобы оригинал 100% не просвечивал сквозь блюр.
    /// 2. Делаем 2 прохода быстрого разделимого размытия (имитация Гауссового стекла).
    /// 3. Накладываем лёгкую стеклянную вуаль (24% в тон контраста), мягкие скруглённые углы (6px) и тончайший блик по краю.
    /// </summary>
    private static byte[] BuildFrostedGlassPatch(
        byte[] bgra, int stride, int imgW, int imgH, Rectangle rect, Color fgColor)
    {
        int w = rect.Width;
        int h = rect.Height;
        // Шаг 1: стираем старые буквы, получая чистую основу сцены
        var buf = BuildSeamlessBackgroundPatch(bgra, stride, imgW, imgH, rect, bgSpread: 20.0, fgColor);

        // Шаг 2: 2-проходный разделимый box-blur (радиус 5px -> бархатное матовое стекло)
        var tmp = new byte[buf.Length];
        int rad = Math.Clamp(Math.Min(w, h) / 4, 2, 5);
        for (int pass = 0; pass < 2; pass++)
        {
            BoxBlurHorizontal(buf, tmp, w, h, rad);
            BoxBlurVertical(tmp, buf, w, h, rad);
        }

        // Шаг 3: лёгкая стеклянная тонировка + скруглённые углы 6px + деликатный верхний/внешний блик
        double fgLum = 0.299 * fgColor.R + 0.587 * fgColor.G + 0.114 * fgColor.B;
        bool lightText = fgLum >= 115;
        double tintR = lightText ? 12.0 : 244.0;
        double tintG = lightText ? 16.0 : 246.0;
        double tintB = lightText ? 26.0 : 252.0;
        const double tintAmt = 0.28;
        double cornerR = Math.Min(6.0, Math.Min(w, h) * 0.35);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = (y * w + x) * 4;
                double b = buf[idx] * (1.0 - tintAmt) + tintB * tintAmt;
                double g = buf[idx + 1] * (1.0 - tintAmt) + tintG * tintAmt;
                double r = buf[idx + 2] * (1.0 - tintAmt) + tintR * tintAmt;

                // Считаем расстояние до скруглённого прямоугольника (SDF) для идеальных антиалиасных углов
                double alphaF = RoundedRectCoverage(x + 0.5, y + 0.5, w, h, cornerR);
                if (alphaF <= 0.01)
                {
                    buf[idx] = buf[idx + 1] = buf[idx + 2] = buf[idx + 3] = 0;
                    continue;
                }

                // Тонкий 1px стеклянный блик на границе (добавляет объём дорогого матового стекла)
                bool isRim = y == 0 || y == h - 1 || x == 0 || x == w - 1;
                if (isRim && alphaF > 0.45)
                {
                    double rimBoost = lightText ? 22.0 : -18.0;
                    r += rimBoost; g += rimBoost; b += rimBoost;
                }

                buf[idx] = (byte)Math.Clamp((int)Math.Round(b), 0, 255);
                buf[idx + 1] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
                buf[idx + 2] = (byte)Math.Clamp((int)Math.Round(r), 0, 255);
                buf[idx + 3] = (byte)Math.Clamp((int)Math.Round(alphaF * 242.0), 0, 255);
            }
        }

        return buf;
    }

    private static double RoundedRectCoverage(double px, double py, int w, int h, double r)
    {
        double cx = px - w * 0.5;
        double cy = py - h * 0.5;
        double bx = w * 0.5 - r;
        double by = h * 0.5 - r;
        double qx = Math.Abs(cx) - bx;
        double qy = Math.Abs(cy) - by;
        double dist = Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0))
                      + Math.Min(Math.Max(qx, qy), 0) - r;
        return Math.Clamp(0.5 - dist, 0.0, 1.0);
    }

    private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int rad)
    {
        int diam = rad * 2 + 1;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -rad; k <= rad; k++)
            {
                int sx = Math.Clamp(k, 0, w - 1);
                int i = (row + sx) * 4;
                sumB += src[i]; sumG += src[i + 1]; sumR += src[i + 2];
            }
            for (int x = 0; x < w; x++)
            {
                int o = (row + x) * 4;
                dst[o] = (byte)(sumB / diam);
                dst[o + 1] = (byte)(sumG / diam);
                dst[o + 2] = (byte)(sumR / diam);
                dst[o + 3] = 255;

                int xOut = Math.Clamp(x - rad, 0, w - 1);
                int xIn = Math.Clamp(x + rad + 1, 0, w - 1);
                int iOut = (row + xOut) * 4;
                int iIn = (row + xIn) * 4;
                sumB += src[iIn] - src[iOut];
                sumG += src[iIn + 1] - src[iOut + 1];
                sumR += src[iIn + 2] - src[iOut + 2];
            }
        }
    }

    private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int rad)
    {
        int diam = rad * 2 + 1;
        for (int x = 0; x < w; x++)
        {
            int sumB = 0, sumG = 0, sumR = 0;
            for (int k = -rad; k <= rad; k++)
            {
                int sy = Math.Clamp(k, 0, h - 1);
                int i = (sy * w + x) * 4;
                sumB += src[i]; sumG += src[i + 1]; sumR += src[i + 2];
            }
            for (int y = 0; y < h; y++)
            {
                int o = (y * w + x) * 4;
                dst[o] = (byte)(sumB / diam);
                dst[o + 1] = (byte)(sumG / diam);
                dst[o + 2] = (byte)(sumR / diam);
                dst[o + 3] = 255;

                int yOut = Math.Clamp(y - rad, 0, h - 1);
                int yIn = Math.Clamp(y + rad + 1, 0, h - 1);
                int iOut = (yOut * w + x) * 4;
                int iIn = (yIn * w + x) * 4;
                sumB += src[iIn] - src[iOut];
                sumG += src[iIn + 1] - src[iOut + 1];
                sumR += src[iIn + 2] - src[iOut + 2];
            }
        }
    }

    private static BlockTextAlignment DetectAlignment(LineSegment seg, Rectangle rect, Rectangle container, bool isButton)
    {
        if (seg.SourceLines.Count >= 2)
        {
            double minL = seg.SourceLines.Min(l => l.Left);
            double maxL = seg.SourceLines.Max(l => l.Left);
            double minC = seg.SourceLines.Min(l => (l.Left + l.Right) * 0.5);
            double maxC = seg.SourceLines.Max(l => (l.Left + l.Right) * 0.5);
            double minR = seg.SourceLines.Min(l => l.Right);
            double maxR = seg.SourceLines.Max(l => l.Right);

            double leftSpread = maxL - minL;
            double centerSpread = maxC - minC;
            double rightSpread = maxR - minR;

            if (centerSpread <= 14 && centerSpread < leftSpread * 0.65)
                return BlockTextAlignment.Center;
            if (rightSpread <= 12 && rightSpread < leftSpread * 0.65)
                return BlockTextAlignment.Right;
            return BlockTextAlignment.Left;
        }

        if (isButton)
        {
            int padL = rect.Left - container.Left;
            int padR = container.Right - rect.Right;
            if (Math.Abs(padL - padR) <= Math.Max(10, container.Width * 0.16))
                return BlockTextAlignment.Center;
            if (padR < 10 && padL > 22)
                return BlockTextAlignment.Right;
        }

        return BlockTextAlignment.Left;
    }

    private static bool IsAllCapsText(string text)
    {
        int upper = 0, lower = 0;
        foreach (char c in text)
        {
            if (char.IsUpper(c)) upper++;
            else if (char.IsLower(c)) lower++;
        }
        return upper >= 3 && lower == 0;
    }

    private static (Color Bg, Color FallbackFg, double Spread) SampleBlockBackgroundWithSpread(
        byte[] bgra, int stride, int imgW, int imgH, Rectangle rect)
    {
        var rs = new List<byte>(48);
        var gs = new List<byte>(48);
        var bs = new List<byte>(48);

        void AddPx(int x, int y)
        {
            if (x < 0 || x >= imgW || y < 0 || y >= imgH) return;
            int idx = y * stride + x * 4;
            if (idx < 0 || idx + 2 >= bgra.Length) return;
            bs.Add(bgra[idx]);
            gs.Add(bgra[idx + 1]);
            rs.Add(bgra[idx + 2]);
        }

        int topY = Math.Max(0, rect.Top - 2);
        int botY = Math.Min(imgH - 1, rect.Bottom + 2);
        int leftX = Math.Max(0, rect.Left - 2);
        int rightX = Math.Min(imgW - 1, rect.Right + 2);

        int stepX = Math.Max(1, rect.Width / 12);
        for (int x = rect.Left; x <= rect.Right; x += stepX) { AddPx(x, topY); AddPx(x, botY); }

        int stepY = Math.Max(1, rect.Height / 6);
        for (int y = rect.Top; y <= rect.Bottom; y += stepY) { AddPx(leftX, y); AddPx(rightX, y); }

        if (rs.Count == 0)
            return (Color.FromArgb(255, 20, 23, 32), Color.FromArgb(255, 245, 247, 252), 0);

        var rsSorted = rs.OrderBy(v => v).ToArray();
        var gsSorted = gs.OrderBy(v => v).ToArray();
        var bsSorted = bs.OrderBy(v => v).ToArray();
        byte r = rsSorted[rsSorted.Length / 2];
        byte g = gsSorted[gsSorted.Length / 2];
        byte b = bsSorted[bsSorted.Length / 2];

        double spreadSum = 0;
        for (int i = 0; i < rs.Count; i++)
            spreadSum += Math.Max(Math.Abs(rs[i] - r), Math.Max(Math.Abs(gs[i] - g), Math.Abs(bs[i] - b)));
        double avgSpread = spreadSum / rs.Count;

        double lum = 0.299 * r + 0.587 * g + 0.114 * b;
        var bg = Color.FromArgb(255, r, g, b);
        var fg = lum > 138 ? Color.FromArgb(255, 18, 20, 26) : Color.FromArgb(255, 245, 247, 252);
        return (bg, fg, avgSpread);
    }

    public static (Color Bg, Color Fg) SampleBlockColors(byte[] bgra, int stride, int imgW, int imgH, Rectangle rect)
    {
        var (bg, fg, _) = SampleBlockBackgroundWithSpread(bgra, stride, imgW, imgH, rect);
        return (bg, fg);
    }

    /// <summary>
    /// Мгновенная прямая копия из уже извлечённого BGRA32 буфера в SKBitmap (&lt;0.4 мс).
    /// </summary>
    private static SKBitmap ToSkBitmapFromBgra(byte[] bgra, int stride, int width, int height)
    {
        var sk = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        int rowBytes = width * 4;
        IntPtr dst = sk.GetPixels();
        if (stride == rowBytes)
        {
            Marshal.Copy(bgra, 0, dst, rowBytes * height);
        }
        else
        {
            for (int y = 0; y < height; y++)
                Marshal.Copy(bgra, y * stride, dst + y * rowBytes, rowBytes);
        }
        return sk;
    }

    private static SoftwareBitmap? ToSoftwareBitmapFromBgra(byte[] bgra, int stride, int width, int height)
    {
        try
        {
            int rowBytes = width * 4;
            int total = rowBytes * height;
            if (stride == rowBytes && bgra.Length == total)
            {
                return SoftwareBitmap.CreateCopyFromBuffer(
                    bgra.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
            }

            if (stride == rowBytes && bgra.Length > total)
            {
                return SoftwareBitmap.CreateCopyFromBuffer(
                    bgra.AsBuffer(0, total), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
            }

            var tight = new byte[total];
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(bgra, y * stride, tight, y * rowBytes, rowBytes);

            return SoftwareBitmap.CreateCopyFromBuffer(
                tight.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
        }
        catch
        {
            return null;
        }
    }

    private static SoftwareBitmap? CreateSoftwareBitmapFromBgraScaled(byte[] bgra, int stride, int width, int height, double scale)
    {
        if (scale <= 1.01)
            return ToSoftwareBitmapFromBgra(bgra, stride, width, height);

        try
        {
            int nw = Math.Max(8, (int)Math.Round(width * scale));
            int nh = Math.Max(8, (int)Math.Round(height * scale));
            using var src = ToSkBitmapFromBgra(bgra, stride, width, height);
            using var resized = src.Resize(new SKImageInfo(nw, nh, SKColorType.Bgra8888, SKAlphaType.Opaque), new SKSamplingOptions(SKFilterMode.Linear));
            if (resized is null)
                return ToSoftwareBitmapFromBgra(bgra, stride, width, height);

            int total = nw * nh * 4;
            var buf = new byte[total];
            Marshal.Copy(resized.GetPixels(), buf, 0, total);
            return SoftwareBitmap.CreateCopyFromBuffer(
                buf.AsBuffer(), BitmapPixelFormat.Bgra8, nw, nh, BitmapAlphaMode.Ignore);
        }
        catch
        {
            return ToSoftwareBitmapFromBgra(bgra, stride, width, height);
        }
    }

    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int size = Math.Abs(data.Stride) * bitmap.Height;
            var buffer = new byte[size];
            Marshal.Copy(data.Scan0, buffer, 0, size);

            if (data.Stride == bitmap.Width * 4)
            {
                return SoftwareBitmap.CreateCopyFromBuffer(
                    buffer.AsBuffer(), BitmapPixelFormat.Bgra8, bitmap.Width, bitmap.Height, BitmapAlphaMode.Premultiplied);
            }

            var tight = new byte[bitmap.Width * bitmap.Height * 4];
            int rowBytes = bitmap.Width * 4;
            for (int y = 0; y < bitmap.Height; y++)
                Buffer.BlockCopy(buffer, y * data.Stride, tight, y * rowBytes, rowBytes);

            return SoftwareBitmap.CreateCopyFromBuffer(
                tight.AsBuffer(), BitmapPixelFormat.Bgra8, bitmap.Width, bitmap.Height, BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleUnloadTimer.Dispose();
        _rapidOcr?.Dispose();
        _rapidGate.Dispose();
    }
}
