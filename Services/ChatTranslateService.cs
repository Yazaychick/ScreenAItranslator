using System.Diagnostics;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

/// <summary>
/// Перевод написанного текста прямо в активном поле ввода (Alt + W):
/// - Всегда работает через быстрый «Турбо» (~0.2-0.3 сек), чтобы в чате не было задержек.
/// - Использует пошаговый SendInput со скан-кодами + защиту от залипания Alt/меню + ретраи буфера обмена
///   (работает в Chrome, Electron/Discord/Antigravity, Telegram, Notepad и играх на любой раскладке RU/EN).
/// </summary>
public sealed class ChatTranslateService
{
    private readonly TranslationService _translator;
    private readonly SmartContextService _smartContext;
    private readonly Func<AppConfig> _getConfig;
    private readonly Action<string, bool> _showToast;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public ChatTranslateService(
        TranslationService translator,
        SmartContextService smartContext,
        Func<AppConfig> getConfig,
        Action<string, bool> showToast)
    {
        _translator = translator;
        _smartContext = smartContext;
        _getConfig = getConfig;
        _showToast = showToast;
    }

    public async Task TranslateActiveInputAsync()
    {
        if (!await _busy.WaitAsync(0))
            return;

        string? originalClipboardText = null;
        bool hadClipboardText = false;

        try
        {
            var config = _getConfig();

            // 1. Гасим активацию меню окна по Alt через краткий Ctrl пока Alt ещё зажат —
            //    иначе в Chrome/Notepad/WPF/Electron после отпускания Alt фокус улетает в MenuItem и Ctrl+C/V не работают!
            if (NativeMethods.IsKeyDown(NativeMethods.VK_MENU) ||
                NativeMethods.IsKeyDown(NativeMethods.VK_LMENU) ||
                NativeMethods.IsKeyDown(NativeMethods.VK_RMENU))
            {
                NativeMethods.SendSingleKey(NativeMethods.VK_LCONTROL, keyUp: false);
                await Task.Delay(12);
                NativeMethods.SendSingleKey(NativeMethods.VK_LCONTROL, keyUp: true);
            }

            // Ждём, пока пользователь реально отпустит Alt/Ctrl/Shift (до 450 мс)
            await WaitForModifiersReleaseAsync(450);

            // Если модификатор всё ещё зажат — отпускаем безопасно, гася меню Alt
            if (IsAnyModifierDown())
            {
                NativeMethods.SendSingleKey(NativeMethods.VK_LCONTROL, keyUp: false);
                NativeMethods.ReleaseCommonModifiers();
                NativeMethods.SendSingleKey(NativeMethods.VK_LCONTROL, keyUp: true);
            }
            await Task.Delay(35);

            // 2. Сохраняем текущий буфер обмена пользователя и кладём уникальный маркер
            string sentinel = $"__ST_SENTINEL_{Guid.NewGuid():N}__";
            (hadClipboardText, originalClipboardText) = await BackupAndSetSentinelAsync(sentinel);

            // 3. Сначала пробуем скопировать выделенный кусок текста (Ctrl+C)
            await NativeMethods.SendKeyComboAsync(NativeMethods.VK_LCONTROL, NativeMethods.VK_C);
            await Task.Delay(130);

            string captured = await ReadClipboardTextSafeAsync();

            // 4. Если ничего не было выделено (или редактор вроде VS Code скопировал целую строку с переносом без выделения)
            //    — выделяем всё поле ввода целиком (Ctrl+A -> Ctrl+C), чтобы Ctrl+V точно заменил текст на месте
            bool looksLikeUnselectedLineCopy = captured.EndsWith('\n') && !captured.TrimEnd('\r', '\n').Contains('\n');
            if (string.IsNullOrEmpty(captured) || captured == sentinel || looksLikeUnselectedLineCopy)
            {
                await NativeMethods.SendKeyComboAsync(NativeMethods.VK_LCONTROL, NativeMethods.VK_A);
                await Task.Delay(75);
                await NativeMethods.SendKeyComboAsync(NativeMethods.VK_LCONTROL, NativeMethods.VK_C);
                await Task.Delay(140);
                captured = await ReadClipboardTextSafeAsync();
            }

            if (string.IsNullOrWhiteSpace(captured) || captured == sentinel)
            {
                _showToast("Поле ввода пустое или не в фокусе", true);
                return;
            }

            var targetOption = LanguageCatalog.TargetLanguages.FirstOrDefault(l => l.Code == config.ChatTargetLang);
            var targetLabel = targetOption?.Name ?? config.ChatTargetLang.ToUpperInvariant();
            _showToast($"Перевожу → {targetLabel}...", false);

            var windowCtx = _smartContext.GetWindowContext(NativeMethods.GetForegroundWindow());

            var sw = Stopwatch.StartNew();
            // В режиме xAI Grok используем быстрый Grok API; в остальных режимах — мгновенный «Турбо» (~0.25 сек)
            bool useTurboForChat = config.EngineMode != TranslationEngineMode.XaiGrok;
            string translated = await _translator.TranslateTextAsync(
                captured,
                "auto",
                config.ChatTargetLang,
                config,
                windowCtx,
                _smartContext,
                forceTurbo: useTurboForChat);
            sw.Stop();

            if (string.IsNullOrWhiteSpace(translated))
            {
                _showToast("Не удалось перевести", true);
                return;
            }

            // 5. Подставляем перевод обратно в активное поле ввода (Ctrl+V)
            bool copied = await WriteClipboardTextSafeAsync(translated);
            if (!copied)
            {
                _showToast("Буфер обмена занят другой программой", true);
                return;
            }

            await Task.Delay(45);
            await NativeMethods.SendKeyComboAsync(NativeMethods.VK_LCONTROL, NativeMethods.VK_V);

            _showToast($"Готово • {sw.ElapsedMilliseconds} мс", false);

            // 6. Даём приложению время прочитать буфер перед восстановлением старого содержимого
            await Task.Delay(320);
        }
        catch (Exception ex)
        {
            _showToast($"Ошибка: {(ex.Message.Length > 45 ? ex.Message[..45] + "..." : ex.Message)}", true);
        }
        finally
        {
            if (hadClipboardText && originalClipboardText is not null)
                await WriteClipboardTextSafeAsync(originalClipboardText);
            _busy.Release();
        }
    }

    private static bool IsAnyModifierDown() =>
        NativeMethods.IsKeyDown(NativeMethods.VK_MENU) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_LMENU) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_RMENU) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_CONTROL) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_LCONTROL) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_SHIFT) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_LWIN) ||
        NativeMethods.IsKeyDown(NativeMethods.VK_RWIN);

    private static async Task WaitForModifiersReleaseAsync(int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!IsAnyModifierDown()) return;
            await Task.Delay(15);
        }
    }

    private static async Task<(bool HadText, string? Text)> BackupAndSetSentinelAsync(string sentinel)
    {
        bool had = false;
        string? orig = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            bool ok = false;
            await RunOnUiAsync(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        orig = System.Windows.Clipboard.GetText();
                        had = true;
                    }
                    System.Windows.Clipboard.SetDataObject(sentinel, false);
                    ok = true;
                }
                catch { }
            });
            if (ok) return (had, orig);
            await Task.Delay(25);
        }
        return (had, orig);
    }

    private static async Task<string> ReadClipboardTextSafeAsync()
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            string? result = null;
            bool ok = false;
            await RunOnUiAsync(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                        result = System.Windows.Clipboard.GetText();
                    ok = true;
                }
                catch { }
            });
            if (ok && result is not null) return result;
            await Task.Delay(25);
        }
        return string.Empty;
    }

    private static async Task<bool> WriteClipboardTextSafeAsync(string text)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            bool ok = false;
            await RunOnUiAsync(() =>
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(text, true);
                    ok = true;
                }
                catch { }
            });
            if (ok) return true;
            await Task.Delay(25);
        }
        return false;
    }

    private static Task RunOnUiAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }
}
