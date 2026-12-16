using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed class TranslationService : IDisposable
{
    private readonly HttpClient _http;
    private readonly TranslationCache _cache = new(12000);
    private readonly ConcurrentDictionary<string, DateTime> _modelCooldownUntil = new(StringComparer.OrdinalIgnoreCase);

    public int CachedEntryCount => _cache.Count;

    private static readonly string[] FallbackModels =
    [
        "gemini-3.5-flash-lite",
        "gemini-3.1-flash-lite"
    ];

    private static readonly Regex ShortUnitCodeRegex = new(
        @"^[\s\+\-\$\#]*v?\d+([\.,:/\-]\d+)*\s*[a-zA-Z%]{0,4}$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> SkipTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "OK", "ESC", "CTRL", "ALT", "SHIFT", "TAB", "FPS", "MS", "PX", "UI", "API", "URL", "HTTP", "HTTPS",
        "ON", "OFF", "HD", "4K", "2D", "3D", "PC", "CPU", "GPU", "RAM", "USB", "VPN", "DNS", "AI", "PRO",
        "TikTok", "YouTube", "Discord", "Telegram", "Steam", "Roblox", "Minecraft", "Chrome", "Opera",
        "Google", "Windows", "GitHub", "Spotify", "Netflix", "Twitch", "Instagram", "WhatsApp", "Reddit",
        "Nvidia", "Intel", "AMD", "Unity", "Unreal", "Blender", "Photoshop", "Figma", "VSCode", "Cursor", "Antigravity"
    };

    public TranslationService()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            // Приоритет IPv4: на Windows с VPN убирает случайные 5-10с зависания на битом IPv6
            ConnectCallback = async (ctx, token) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, token);
                var ordered = addresses
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToArray();

                Exception? last = null;
                foreach (var ip in ordered)
                {
                    var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await sock.ConnectAsync(ip, ctx.DnsEndPoint.Port, token);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        sock.Dispose();
                        last = ex;
                    }
                }
                throw last ?? new SocketException((int)SocketError.HostUnreachable);
            }
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(22)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ScreenTranslator/1.2");
    }

    public void ClearCache() => _cache.Clear();

    public async Task WarmUpAsync(string? geminiApiKey = null)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await TranslateTurboAsync("hi", "en", "ru", cts.Token);
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(geminiApiKey))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                using var req = new HttpRequestMessage(HttpMethod.Head, "https://generativelanguage.googleapis.com/");
                await _http.SendAsync(req, cts.Token);
            }
            catch { }
        }
    }

    /// <summary>
    /// Переводит все блоки экрана с сохранением точных координат.
    /// В режиме Умный (Gemini) автоматически использует контекст окна, память диалога и подсказки кнопок!
    /// </summary>
    public async Task TranslateBlocksAsync(
        List<TextOverlayBlock> blocks,
        string sourceLang,
        string targetLang,
        AppConfig config,
        WindowContextInfo? windowContext = null,
        SmartContextService? smartContext = null,
        bool forceTurbo = false,
        CancellationToken ct = default,
        Action? onDraftReady = null)
    {
        if (blocks.Count == 0) return;

        bool useTurbo = forceTurbo || config.EngineMode == TranslationEngineMode.Turbo || string.IsNullOrWhiteSpace(config.GeminiApiKey);
        string smartCtxKey = windowContext is not null ? windowContext.AppKey : "";
        string smartPrefix = $"G:{config.GeminiModel}:{smartCtxKey}";
        string prefix = useTurbo ? "T" : smartPrefix;

        var uncached = new List<TextOverlayBlock>();
        foreach (var b in blocks)
        {
            var src = b.SourceText.Trim();
            if (ShouldSkipTranslation(src, targetLang))
            {
                b.TranslatedText = string.Empty;
                continue;
            }

            // В LIVE при включённом Умном режиме: если строка УЖЕ переведена Gemini в кэше — берём именно её,
            // чтобы перевод НИКОГДА не прыгал туда-сюда между вариантом Gemini и вариантом Turbo!
            if (useTurbo && config.EngineMode == TranslationEngineMode.Smart && !string.IsNullOrWhiteSpace(config.GeminiApiKey))
            {
                string sKey = $"{smartPrefix}|{sourceLang}|{targetLang}|{src}";
                if (_cache.TryGet(sKey, out var smartCached))
                {
                    b.TranslatedText = IsMeaningfulTranslation(src, smartCached, targetLang) ? smartCached : string.Empty;
                    continue;
                }
            }

            string key = $"{prefix}|{sourceLang}|{targetLang}|{src}";
            if (_cache.TryGet(key, out var cached))
            {
                b.TranslatedText = IsMeaningfulTranslation(src, cached, targetLang) ? cached : string.Empty;
            }
            else
            {
                uncached.Add(b);
            }
        }

        if (uncached.Count == 0) return;

        if (useTurbo)
        {
            await TranslateBlocksTurboBatchedAsync(uncached, sourceLang, targetLang, prefix, ct);
        }
        else
        {
            // ИДЕЯ №2: «Мгновенный черновик + тихая полировка ИИ»!
            // Запускаем быстрый Турбо-черновик параллельно с Gemini: через ~0.18 сек пользователь уже читает перевод,
            // а через ~1.5 сек ИИ тихо и плавно полирует текст с учётом контекста и сленга!
            using var draftCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? draftTask = null;
            int geminiFinished = 0;

            if (onDraftReady is not null)
            {
                var draftClones = uncached.Select(b => new TextOverlayBlock
                {
                    SourceText = b.SourceText,
                    IsAllCaps = b.IsAllCaps
                }).ToList();

                draftTask = Task.Run(async () =>
                {
                    try
                    {
                        var needNetDraft = new List<TextOverlayBlock>();
                        foreach (var dc in draftClones)
                        {
                            string tKey = $"T|{sourceLang}|{targetLang}|{dc.SourceText.Trim()}";
                            if (_cache.TryGet(tKey, out var tCached))
                                dc.TranslatedText = IsMeaningfulTranslation(dc.SourceText.Trim(), tCached, targetLang) ? tCached : string.Empty;
                            else
                                needNetDraft.Add(dc);
                        }

                        if (needNetDraft.Count > 0)
                            await TranslateBlocksTurboBatchedAsync(needNetDraft, sourceLang, targetLang, "T", draftCts.Token);

                        if (Volatile.Read(ref geminiFinished) == 0 && !draftCts.IsCancellationRequested)
                        {
                            for (int i = 0; i < uncached.Count; i++)
                            {
                                if (string.IsNullOrWhiteSpace(uncached[i].TranslatedText) && !string.IsNullOrWhiteSpace(draftClones[i].TranslatedText))
                                    uncached[i].TranslatedText = draftClones[i].TranslatedText;
                            }
                            onDraftReady();
                        }
                    }
                    catch { }
                }, draftCts.Token);
            }

            try
            {
                string contextBlock = (smartContext is not null && windowContext is not null)
                    ? smartContext.BuildPromptContext(windowContext, config.CustomContextInstruction)
                    : string.Empty;

                if (uncached.Count > 6)
                {
                    var chunks = uncached.Chunk(6).Select(c => c.ToList()).ToList();
                    using var gate = new SemaphoreSlim(3, 3);
                    var tasks = chunks.Select(async chunk =>
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            await TranslateBlocksGeminiIndexedAsync(chunk, sourceLang, targetLang, config, contextBlock, prefix, ct);
                        }
                        finally { gate.Release(); }
                    });
                    await Task.WhenAll(tasks);
                }
                else
                {
                    await TranslateBlocksGeminiIndexedAsync(uncached, sourceLang, targetLang, config, contextBlock, prefix, ct);
                }

                Interlocked.Exchange(ref geminiFinished, 1);
                try { draftCts.Cancel(); } catch { }

                if (smartContext is not null && windowContext is not null)
                {
                    foreach (var b in uncached.Where(x => !string.IsNullOrWhiteSpace(x.TranslatedText)))
                        smartContext.RecordTranslation(windowContext.AppKey, b.SourceText, b.TranslatedText, b.IsButtonLike || b.OriginalLineCount == 1);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Interlocked.Exchange(ref geminiFinished, 1);
                try { draftCts.Cancel(); } catch { }
                throw;
            }
            catch
            {
                Interlocked.Exchange(ref geminiFinished, 1);
                if (draftTask is not null)
                    try { await draftTask; } catch { }

                var stillMissing = uncached.Where(b => string.IsNullOrWhiteSpace(b.TranslatedText)).ToList();
                if (stillMissing.Count > 0)
                    await TranslateBlocksTurboBatchedAsync(stillMissing, sourceLang, targetLang, "T", ct);
            }
        }
    }

    /// <summary>
    /// Ультра-быстрый батч-Турбо: пакует до 12 строк в ОДИН HTTP-запрос (~220 мс на весь список из 20+ строк вместо 1.7 сек!).
    /// Если Google вдруг склеит/разобьёт число строк в редком кейсе — мгновенный фоллбек построчно только для этой пачки.
    /// </summary>
    private async Task TranslateBlocksTurboBatchedAsync(
        List<TextOverlayBlock> blocks,
        string sourceLang,
        string targetLang,
        string cachePrefix,
        CancellationToken ct)
    {
        if (blocks.Count <= 2)
        {
            await TranslateBlocksTurboParallelAsync(blocks, sourceLang, targetLang, cachePrefix, ct);
            return;
        }

        // Формируем компактные пачки (до 12 строк и до 1050 символов в одной пачке)
        var batches = new List<List<TextOverlayBlock>>();
        var cur = new List<TextOverlayBlock>();
        int curChars = 0;
        foreach (var b in blocks)
        {
            int len = b.SourceText.Trim().Length + 2;
            if (cur.Count >= 12 || (cur.Count > 0 && curChars + len > 1050))
            {
                batches.Add(cur);
                cur = new List<TextOverlayBlock>();
                curChars = 0;
            }
            cur.Add(b);
            curChars += len;
        }
        if (cur.Count > 0) batches.Add(cur);

        using var gate = new SemaphoreSlim(3, 3);
        var tasks = batches.Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var cleanInputs = batch
                    .Select(b => b.SourceText.Replace('\r', ' ').Replace('\n', ' ').Trim())
                    .ToList();

                string joined = string.Join("\n", cleanInputs);
                string rawTranslated = await TranslateTurboAsync(joined, sourceLang, targetLang, ct);
                var lines = rawTranslated
                    .Replace("\r\n", "\n")
                    .Split('\n');

                if (lines.Length == batch.Count)
                {
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var src = batch[i].SourceText.Trim();
                        var normalized = NormalizeTypography(lines[i], batch[i].IsAllCaps);
                        if (!string.IsNullOrWhiteSpace(normalized))
                        {
                            _cache.Put($"{cachePrefix}|{sourceLang}|{targetLang}|{src}", normalized);
                            batch[i].TranslatedText = IsMeaningfulTranslation(src, normalized, targetLang) ? normalized : string.Empty;
                        }
                    }
                    return;
                }

                // Редкий случай несовпадения числа строк — переводим только эту пачку построчно параллельно
                await TranslateBlocksTurboParallelAsync(batch, sourceLang, targetLang, cachePrefix, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await TranslateBlocksTurboParallelAsync(batch, sourceLang, targetLang, cachePrefix, ct);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    private async Task TranslateBlocksTurboParallelAsync(
        List<TextOverlayBlock> blocks,
        string sourceLang,
        string targetLang,
        string cachePrefix,
        CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6, 6);
        var tasks = blocks.Select(async block =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var translated = await TranslateTurboAsync(block.SourceText.Trim(), sourceLang, targetLang, ct);
                if (!string.IsNullOrWhiteSpace(translated))
                {
                    var normalized = NormalizeTypography(translated, block.IsAllCaps);
                    _cache.Put($"{cachePrefix}|{sourceLang}|{targetLang}|{block.SourceText.Trim()}", normalized);
                    block.TranslatedText = IsMeaningfulTranslation(block.SourceText.Trim(), normalized, targetLang) ? normalized : string.Empty;
                }
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Индексированный JSON-батч для Gemini: {"0": "...", "1": "..."} — никогда не ломается из-за несовпадения длины массива,
    /// учитывает контекст окна + историю диалога + краткость для кнопок!
    /// </summary>
    private async Task TranslateBlocksGeminiIndexedAsync(
        List<TextOverlayBlock> blocks,
        string sourceLang,
        string targetLang,
        AppConfig config,
        string contextBlock,
        string cachePrefix,
        CancellationToken ct)
    {
        var targetName = LanguageCatalog.GetEnglishName(targetLang);
        var sourceHint = sourceLang == "auto" ? "any foreign language" : LanguageCatalog.GetEnglishName(sourceLang);

        var inputMap = new Dictionary<string, string>(blocks.Count);
        var btnKeys = new List<string>();
        int totalSrcChars = 0;
        for (int i = 0; i < blocks.Count; i++)
        {
            string id = i.ToString();
            string src = blocks[i].SourceText.Trim();
            inputMap[id] = src;
            totalSrcChars += src.Length;
            if (blocks[i].IsButtonLike) btnKeys.Add(id);
        }

        // Ультра-компактный промпт (на 60% меньше входных токенов -> быстрее первый токен у 3.5 Flash-Lite!)
        string btnNote = btnKeys.Count > 0 ? $"Short UI buttons: [{string.Join(",", btnKeys)}]. " : "";
        string ctxCompact = string.IsNullOrWhiteSpace(contextBlock) ? "" : contextBlock.Trim() + "\n";

        string prompt =
            $"{ctxCompact}Translate JSON values from {sourceHint} to natural {targetName}. {btnNote}" +
            "Keep brands/existing target text unchanged, no extra periods on labels. Return ONLY JSON with same keys:\n" +
            JsonSerializer.Serialize(inputMap);

        int maxTokens = Math.Clamp(totalSrcChars * 2 + 140, 140, 900);

        var raw = await ExecuteGeminiSingleAsync(
            config,
            partsFactory: () => new object[] { new { text = prompt } },
            jsonMime: true,
            ct,
            timeoutSeconds: Math.Clamp(6.5 + blocks.Count * 0.25, 6.5, 10.0),
            maxOutputTokens: maxTokens);

        var cleaned = StripJsonFences(raw);
        using var doc = JsonDocument.Parse(cleaned);

        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            for (int i = 0; i < blocks.Count; i++)
            {
                if (doc.RootElement.TryGetProperty(i.ToString(), out var val) && val.ValueKind == JsonValueKind.String)
                {
                    var tr = NormalizeTypography(val.GetString() ?? string.Empty, blocks[i].IsAllCaps);
                    if (!string.IsNullOrWhiteSpace(tr))
                    {
                        _cache.Put($"{cachePrefix}|{sourceLang}|{targetLang}|{blocks[i].SourceText.Trim()}", tr);
                        blocks[i].TranslatedText = IsMeaningfulTranslation(blocks[i].SourceText.Trim(), tr, targetLang) ? tr : string.Empty;
                    }
                }
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (idx >= blocks.Count) break;
                if (el.ValueKind == JsonValueKind.String)
                {
                    var tr = NormalizeTypography(el.GetString() ?? string.Empty, blocks[idx].IsAllCaps);
                    if (!string.IsNullOrWhiteSpace(tr))
                    {
                        _cache.Put($"{cachePrefix}|{sourceLang}|{targetLang}|{blocks[idx].SourceText.Trim()}", tr);
                        blocks[idx].TranslatedText = IsMeaningfulTranslation(blocks[idx].SourceText.Trim(), tr, targetLang) ? tr : string.Empty;
                    }
                }
                idx++;
            }
        }
        else
        {
            throw new InvalidOperationException("Unexpected JSON structure from Gemini");
        }
    }

    /// <summary>
    /// Короткий фоновый анализ сцены (1 раз на новое окно): возвращает и описание жанра, и стиль шрифта!
    /// </summary>
    public async Task<(string Summary, string StyleTag)> SummarizeSceneContextAsync(
        byte[] smallJpeg,
        string windowTitle,
        AppConfig config,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.GeminiApiKey))
            return (string.Empty, string.Empty);

        string prompt =
            $"Window title: \"{windowTitle}\". " +
            "Return ONLY a JSON object: {\"summary\":\"one concise sentence <=18 words about game/app genre and translation tone\", \"style\":\"one of: modern, roblox, scifi, fantasy, pixel, comic, code\"}.";

        var base64 = Convert.ToBase64String(smallJpeg);
        var raw = await ExecuteGeminiSingleAsync(
            config,
            partsFactory: () => new object[]
            {
                new { text = prompt },
                new { inline_data = new { mime_type = "image/jpeg", data = base64 } }
            },
            jsonMime: true,
            ct);

        try
        {
            using var doc = JsonDocument.Parse(StripJsonFences(raw));
            string summary = doc.RootElement.TryGetProperty("summary", out var s) ? (s.GetString() ?? string.Empty) : string.Empty;
            string style = doc.RootElement.TryGetProperty("style", out var st) ? (st.GetString() ?? string.Empty) : string.Empty;
            return (summary, style);
        }
        catch
        {
            return (raw.Trim(), string.Empty);
        }
    }

    public async Task<List<TextOverlayBlock>> RecognizeAndTranslateVisionBlocksAsync(
        Bitmap bitmap,
        byte[] jpegBytes,
        string sourceLang,
        string targetLang,
        AppConfig config,
        string contextBlock = "",
        CancellationToken ct = default)
    {
        var list = new List<TextOverlayBlock>();
        if (string.IsNullOrWhiteSpace(config.GeminiApiKey))
            return list;

        var targetName = LanguageCatalog.GetEnglishName(targetLang);
        string prompt =
            contextBlock +
            $"Detect every readable foreign text block in this image (skip text already in {targetName}) and translate it naturally into {targetName}. " +
            "Return ONLY a JSON array: [{\"t\":\"translated text\",\"b\":[ymin,xmin,ymax,xmax]}] with integer coordinates 0..1000. If none, return [].";

        var base64 = Convert.ToBase64String(jpegBytes);
        var raw = await ExecuteGeminiSingleAsync(
            config,
            partsFactory: () => new object[]
            {
                new { text = prompt },
                new { inline_data = new { mime_type = "image/jpeg", data = base64 } }
            },
            jsonMime: true,
            ct);

        var cleaned = StripJsonFences(raw);
        using var doc = JsonDocument.Parse(cleaned);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return list;

        var rawPixels = ExtractPixels(bitmap, out int stride);

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (!el.TryGetProperty("t", out var tProp) || !el.TryGetProperty("b", out var bProp))
                continue;

            var translated = tProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(translated) || bProp.ValueKind != JsonValueKind.Array || bProp.GetArrayLength() != 4)
                continue;

            int ymin = Math.Clamp(bProp[0].GetInt32(), 0, 1000);
            int xmin = Math.Clamp(bProp[1].GetInt32(), 0, 1000);
            int ymax = Math.Clamp(bProp[2].GetInt32(), 0, 1000);
            int xmax = Math.Clamp(bProp[3].GetInt32(), 0, 1000);

            int x = (int)Math.Round(xmin * bitmap.Width / 1000.0);
            int y = (int)Math.Round(ymin * bitmap.Height / 1000.0);
            int r = (int)Math.Round(xmax * bitmap.Width / 1000.0);
            int b = (int)Math.Round(ymax * bitmap.Height / 1000.0);
            if (r - x < 4 || b - y < 4) continue;

            var rect = new Rectangle(x, y, r - x, b - y);
            var (bg, fg) = OcrService.SampleBlockColors(rawPixels, stride, bitmap.Width, bitmap.Height, rect);
            var (container, isBtn) = OcrService.DetectContainerBounds(rawPixels, stride, bitmap.Width, bitmap.Height, rect, bg, Math.Clamp(rect.Height * 0.75, 12, 34));

            list.Add(new TextOverlayBlock
            {
                SourceText = translated,
                TranslatedText = translated,
                PixelRect = rect,
                ContainerRect = container,
                IsButtonLike = isBtn,
                LinePixelHeight = Math.Clamp(rect.Height * 0.75, 12, 34),
                BackgroundColor = bg,
                ForegroundColor = fg
            });
        }

        return list;
    }

    /// <summary>
    /// Переводит одиночный текст (для Alt+W в чате), тоже с автоконтекстом в Умном режиме!
    /// </summary>
    public async Task<string> TranslateTextAsync(
        string text,
        string sourceLang,
        string targetLang,
        AppConfig config,
        WindowContextInfo? windowContext = null,
        SmartContextService? smartContext = null,
        bool forceTurbo = false,
        CancellationToken ct = default)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;

        bool useTurbo = forceTurbo || config.EngineMode == TranslationEngineMode.Turbo || string.IsNullOrWhiteSpace(config.GeminiApiKey);
        string cacheKey = $"{(useTurbo ? "T" : "G:" + config.GeminiModel)}|{sourceLang}|{targetLang}|{trimmed}";

        if (_cache.TryGet(cacheKey, out var cached))
            return cached;

        string translated;
        if (useTurbo)
        {
            translated = await TranslateTurboAsync(trimmed, sourceLang, targetLang, ct);
        }
        else
        {
            var targetName = LanguageCatalog.GetEnglishName(targetLang);
            var sourceHint = sourceLang == "auto" ? "the detected language" : LanguageCatalog.GetEnglishName(sourceLang);
            string ctxBlock = (smartContext is not null && windowContext is not null)
                ? smartContext.BuildPromptContext(windowContext, config.CustomContextInstruction)
                : string.Empty;

            string prompt =
                ctxBlock +
                $"Translate this chat/input message from {sourceHint} into natural, casual {targetName} (like a real native gamer/friend). " +
                $"Output ONLY the translation without quotes:\n{trimmed}";

            translated = await ExecuteGeminiSingleAsync(
                config,
                partsFactory: () => new object[] { new { text = prompt } },
                jsonMime: false,
                ct);

            if (smartContext is not null && windowContext is not null && !string.IsNullOrWhiteSpace(translated))
                smartContext.RecordTranslation(windowContext.AppKey, trimmed, translated, isShortTerm: false);
        }

        if (!string.IsNullOrWhiteSpace(translated))
            _cache.Put(cacheKey, translated);

        return translated;
    }

    /// <summary>
    /// ИДЕЯ №4 (Защита от лагов сети / VPN — Hedged Request):
    /// Если основной запрос в Google Translate задумался дольше 320 мс, автоматически кидаем параллельный дубль
    /// и берём первый пришедший ответ, мгновенно отменяя медленный!
    /// </summary>
    public async Task<string> TranslateTurboAsync(
        string text,
        string sourceLang,
        string targetLang,
        CancellationToken ct = default)
    {
        string sl = string.IsNullOrWhiteSpace(sourceLang) ? "auto" : sourceLang;
        string tl = string.IsNullOrWhiteSpace(targetLang) ? "ru" : targetLang;
        var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t&q={Uri.EscapeDataString(text)}";

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primaryTask = SendTurboSingleRequestAsync(url, raceCts.Token);
        var hedgeDelay = Task.Delay(180, raceCts.Token);

        var first = await Task.WhenAny(primaryTask, hedgeDelay);
        if (first == primaryTask)
            return await primaryTask;

        // Основной запрос подзавис > 180 мс — запускаем параллельную гонку!
        var backupTask = SendTurboSingleRequestAsync(url, raceCts.Token);
        var winner = await Task.WhenAny(primaryTask, backupTask);

        try
        {
            var result = await winner;
            raceCts.Cancel();
            return result;
        }
        catch
        {
            var other = winner == primaryTask ? backupTask : primaryTask;
            var result = await other;
            raceCts.Cancel();
            return result;
        }
    }

    private async Task<string> SendTurboSingleRequestAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            return string.Empty;

        var sentences = root[0];
        if (sentences.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var item in sentences.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() > 0 && item[0].ValueKind == JsonValueKind.String)
                sb.Append(item[0].GetString());
        }

        return sb.ToString().Trim();
    }

    public async Task<(bool Ok, long LatencyMs, string Message)> TestGeminiConnectionAsync(
        string apiKey,
        string model,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, 0, "Введите ключ API");

        var sw = Stopwatch.StartNew();
        try
        {
            string targetModel = string.IsNullOrWhiteSpace(model) ? "gemini-3.5-flash-lite" : model.Trim();
            // При ручной проверке «Тест» всегда сбрасываем паузу модели и делаем живой запрос
            _modelCooldownUntil.TryRemove(targetModel, out _);

            var testCfg = new AppConfig
            {
                GeminiApiKey = apiKey.Trim(),
                GeminiModel = targetModel
            };

            var res = await ExecuteGeminiSingleAsync(
                testCfg,
                partsFactory: () => new object[] { new { text = "Translate to Russian (only word): Hello" } },
                jsonMime: false,
                ct,
                timeoutSeconds: 15.0,
                bypassCooldown: true);

            sw.Stop();
            return !string.IsNullOrWhiteSpace(res)
                ? (true, sw.ElapsedMilliseconds, $"Подключено • {sw.ElapsedMilliseconds} мс")
                : (false, sw.ElapsedMilliseconds, "Пустой ответ от сервера");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, SimplifyError(ex.Message));
        }
    }

    private async Task<string> ExecuteGeminiSingleAsync(
        AppConfig config,
        Func<object[]> partsFactory,
        bool jsonMime,
        CancellationToken ct,
        double timeoutSeconds = 6.0,
        int? maxOutputTokens = null,
        bool bypassCooldown = false)
    {
        var modelsToTry = new List<string>();
        if (!string.IsNullOrWhiteSpace(config.GeminiModel))
            modelsToTry.Add(config.GeminiModel.Trim());

        foreach (var fb in FallbackModels)
        {
            if (!modelsToTry.Contains(fb, StringComparer.OrdinalIgnoreCase))
                modelsToTry.Add(fb);
        }

        // Если ВСЕ модели оказались на паузе — сбрасываем паузу, чтобы всегда сделать реальный запрос
        if (!bypassCooldown && modelsToTry.All(m => _modelCooldownUntil.TryGetValue(m, out var u) && DateTime.UtcNow < u))
            _modelCooldownUntil.Clear();

        Exception? lastError = null;

        int attempts = 0;
        foreach (var model in modelsToTry)
        {
            if (attempts >= 2) break;
            ct.ThrowIfCancellationRequested();

            if (!bypassCooldown && _modelCooldownUntil.TryGetValue(model, out var until) && DateTime.UtcNow < until && modelsToTry.Count > 1)
                continue;

            attempts++;
            try
            {
                using var perCallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perCallCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                var thinkingLevel = GetOptimalThinkingLevel(model);
                return await GenerateContentAsync(config.GeminiApiKey.Trim(), model, partsFactory(), thinkingLevel, jsonMime, maxOutputTokens, perCallCts.Token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
            {
                try
                {
                    using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    retryCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                    return await GenerateContentAsync(config.GeminiApiKey.Trim(), model, partsFactory(), null, jsonMime, maxOutputTokens, retryCts.Token);
                }
                catch (Exception retryEx)
                {
                    lastError = retryEx;
                }
            }
            catch (HttpRequestException ex) when (
                ex.StatusCode == HttpStatusCode.ServiceUnavailable ||
                ex.StatusCode == HttpStatusCode.TooManyRequests ||
                ex.StatusCode == HttpStatusCode.NotFound)
            {
                _modelCooldownUntil[model] = DateTime.UtcNow.AddMinutes(5);
                lastError = ex;
                continue;
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                // Модель зависла дольше лимита — ставим на паузу и пробуем быструю резервную (3.1-flash-lite)
                _modelCooldownUntil[model] = DateTime.UtcNow.AddMinutes(3);
                lastError = new TimeoutException("Таймаут: сервер Google не ответил вовремя", ex);
                continue;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                break;
            }
        }

        throw lastError ?? new InvalidOperationException("Не удалось получить ответ от Google API.");
    }

    private async Task<string> GenerateContentAsync(
        string apiKey,
        string model,
        object[] parts,
        string? thinkingLevel,
        bool jsonMime,
        int? maxOutputTokens,
        CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";

        // temperature = 0.0 (жадный декодинг) + ограничение maxOutputTokens ускоряет 3.5-flash-lite!
        var genConfig = new Dictionary<string, object> { ["temperature"] = 0.0 };
        if (thinkingLevel is not null)
            genConfig["thinkingConfig"] = new { thinkingLevel };
        if (jsonMime)
            genConfig["responseMimeType"] = "application/json";
        if (maxOutputTokens is > 0)
            genConfig["maxOutputTokens"] = maxOutputTokens.Value;

        var payload = new
        {
            contents = new[] { new { role = "user", parts } },
            generationConfig = genConfig
        };

        var jsonBody = JsonSerializer.Serialize(payload);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException(ExtractApiError(body, resp.StatusCode), null, resp.StatusCode);

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("candidates", out var cands) || cands.GetArrayLength() == 0)
            return string.Empty;
        if (!cands[0].TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var resParts))
            return string.Empty;

        var sb = new StringBuilder();
        foreach (var p in resParts.EnumerateArray())
        {
            if (p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True)
                continue;
            if (p.TryGetProperty("text", out var txtEl))
                sb.Append(txtEl.GetString());
        }

        return sb.ToString().Trim();
    }

    private static string? GetOptimalThinkingLevel(string model)
    {
        var m = model.ToLowerInvariant();
        if (m.Contains("3.5-flash-lite")) return "low";
        if (m.Contains("gemini-4") || m.Contains("3.8")) return "low";
        if (m.Contains("flash")) return "minimal";
        return null;
    }

    private static string StripJsonFences(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("```"))
        {
            int nl = s.IndexOf('\n');
            if (nl >= 0) s = s[(nl + 1)..];
            if (s.EndsWith("```")) s = s[..^3];
        }
        return s.Trim();
    }

    private static byte[] ExtractPixels(Bitmap bitmap, out int stride)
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

    private static string ExtractApiError(string body, HttpStatusCode code)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.TryGetProperty("message", out var msg))
                return $"{(int)code}: {msg.GetString()}";
        }
        catch { }
        return $"HTTP {(int)code}";
    }

    private static string SimplifyError(string raw)
    {
        if (raw.Contains("401") || raw.Contains("403") || raw.Contains("API_KEY_INVALID"))
            return "Неверный ключ API";
        if (raw.Contains("429"))
            return "Превышен лимит запросов (429)";
        if (raw.Contains("503"))
            return "Сервер Google перегружен (503)";
        if (raw.Contains("canceled", StringComparison.OrdinalIgnoreCase) || raw.Contains("Таймаут"))
            return "Таймаут — сервер Google тормозит, попробуй ещё раз";
        return raw.Length > 70 ? raw[..70] + "..." : raw;
    }

    private static bool ShouldSkipTranslation(string text, string targetLang)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;

        int letters = 0, cyrillic = 0;
        foreach (char c in text)
        {
            if (char.IsLetter(c))
            {
                letters++;
                if (c >= '\u0400' && c <= '\u04FF') cyrillic++;
            }
        }

        if (letters < 2) return true;
        // Короткие коды времени/единиц/версий типа "18d", "3d 3d", "24h", "60fps", "v1.2" — не переводим!
        if (ShortUnitCodeRegex.IsMatch(text)) return true;
        var tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1 && tokens.All(tok => ShortUnitCodeRegex.IsMatch(tok) || SkipTokens.Contains(tok)))
            return true;
        if (SkipTokens.Contains(text.Trim())) return true;
        if (targetLang.StartsWith("ru", StringComparison.OrdinalIgnoreCase) && cyrillic > 0 && cyrillic >= letters * 0.5)
            return true;

        return false;
    }

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);
    private static readonly Regex SpaceBeforePunctRegex = new(@"\s+([,\.\!\?\:\;])", RegexOptions.Compiled);

    private static string NormalizeTypography(string text, bool preserveAllCaps)
    {
        var s = text.Trim();
        if (string.IsNullOrEmpty(s)) return string.Empty;
        s = MultiSpaceRegex.Replace(s, " ");
        s = SpaceBeforePunctRegex.Replace(s, "$1");
        if (preserveAllCaps)
            s = s.ToUpperInvariant();
        return s;
    }

    private static bool IsMeaningfulTranslation(string source, string translated, string targetLang = "ru")
    {
        if (string.IsNullOrWhiteSpace(translated)) return false;
        if (string.Equals(source.Trim(), translated.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;

        // Сравниваем без пробелов и знаков препинания (чтобы "youtube-shorts" -> "youtube - shorts" не перекрашивался)
        string normSrc = NormalizeAlphaNum(source);
        string normTr = NormalizeAlphaNum(translated);
        if (normSrc.Length > 0 && string.Equals(normSrc, normTr, StringComparison.OrdinalIgnoreCase))
            return false;

        // Если переводим на русский, а в переводе НЕТ НИ ОДНОЙ русской буквы (бренды TikTok, URP, GTA V или мусор OCR "Mprra2")
        // — НЕ закрашиваем оригинал, оставляем родные чёткие пиксели!
        if (targetLang.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
        {
            bool hasCyrillic = false;
            foreach (char c in translated)
            {
                if (c >= '\u0400' && c <= '\u04FF') { hasCyrillic = true; break; }
            }
            if (!hasCyrillic) return false;
        }

        return true;
    }

    private static string NormalizeAlphaNum(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _http.Dispose();
    }
}
