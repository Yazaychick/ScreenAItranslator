using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed record WindowContextInfo(string AppKey, string ProcessName, string WindowTitle, string CategoryHint);

/// <summary>
/// Автоматический контекст для «Умного» режима Gemini:
/// 1. Мгновенно определяет название окна/процесса (Telegram, Discord, Steam, Roblox, игра и т.д.).
/// 2. Ведёт отдельную мини-память последних 4 реплик + мини-словарь терминов для каждого окна.
/// 3. Один раз в фоне тихо определяет жанр/стиль шрифта и сцену нового окна.
/// </summary>
public sealed class SmartContextService
{
    private const int MaxDialogueHistory = 4;
    private const int MaxGlossaryEntries = 14;

    private static readonly HashSet<string> ChatProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord", "Telegram", "Slack", "Teams", "ms-teams", "WhatsApp", "Signal", "Viber", "Skype"
    };

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "browser"
    };

    private readonly object _lock = new();
    private readonly Dictionary<string, Queue<(string Src, string Dst)>> _dialogueByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string>> _glossaryByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _visualSummaryByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FontStyleProfile> _aiStyleByApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _summaryInFlight = new(StringComparer.OrdinalIgnoreCase);

    public WindowContextInfo GetWindowContext(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            hwnd = NativeMethods.GetForegroundWindow();

        string title = NativeMethods.GetWindowTitle(hwnd);
        string procName = string.Empty;

        try
        {
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid > 0)
                {
                    using var p = Process.GetProcessById((int)pid);
                    procName = p.ProcessName;
                }
            }
        }
        catch { }

        string category;
        if (ChatProcesses.Contains(procName))
            category = "Chat/messenger: use natural casual Russian (informal 'ты'), preserve slang/memes.";
        else if (BrowserProcesses.Contains(procName))
            category = "Web page/video: translate naturally matching the page topic and title.";
        else if (!string.IsNullOrWhiteSpace(procName))
            category = "Desktop app or video game: use natural Russian game/UI localization, keep standard gaming abbreviations (HP, MP, DPS, XP, FPS) and keep button labels concise.";
        else
            category = "Screen text: translate naturally and concisely.";

        string key = !string.IsNullOrWhiteSpace(procName)
            ? (BrowserProcesses.Contains(procName) && !string.IsNullOrWhiteSpace(title)
                ? $"{procName}:{Truncate(title, 40)}"
                : procName)
            : (string.IsNullOrWhiteSpace(title) ? "global" : Truncate(title, 40));

        return new WindowContextInfo(key, procName, Truncate(title, 90), category);
    }

    public FontStyleProfile? GetAiDetectedStyle(string appKey) =>
        _aiStyleByApp.TryGetValue(appKey, out var style) ? style : null;

    public string BuildPromptContext(WindowContextInfo info, string? customInstruction)
    {
        var sb = new StringBuilder();
        sb.AppendLine("CONTEXT:");

        if (!string.IsNullOrWhiteSpace(info.WindowTitle) || !string.IsNullOrWhiteSpace(info.ProcessName))
            sb.AppendLine($"- Active app/window: \"{info.WindowTitle}\" (process: {info.ProcessName})");

        sb.AppendLine($"- Tone rule: {info.CategoryHint}");

        if (_visualSummaryByApp.TryGetValue(info.AppKey, out var visualSummary) && !string.IsNullOrWhiteSpace(visualSummary))
            sb.AppendLine($"- Visual scene context: {visualSummary}");

        if (!string.IsNullOrWhiteSpace(customInstruction))
            sb.AppendLine($"- User instruction: {customInstruction.Trim()}");

        List<(string Src, string Dst)> recent;
        List<KeyValuePair<string, string>> glossary;
        lock (_lock)
        {
            recent = _dialogueByApp.TryGetValue(info.AppKey, out var q)
                ? q.ToList()
                : new List<(string, string)>();
            glossary = _glossaryByApp.TryGetValue(info.AppKey, out var g)
                ? g.Take(MaxGlossaryEntries).ToList()
                : new List<KeyValuePair<string, string>>();
        }

        if (glossary.Count > 0)
        {
            sb.Append("- Consistent terms used in this app: ");
            sb.AppendLine(string.Join("; ", glossary.Select(kv => $"{kv.Key}={kv.Value}")));
        }

        if (recent.Count > 0)
        {
            sb.AppendLine("- Recent lines in this window (keep gender/tone/names consistent):");
            foreach (var (src, dst) in recent)
                sb.AppendLine($"  \"{Truncate(src, 80)}\" -> \"{Truncate(dst, 80)}\"");
        }

        return sb.ToString();
    }

    public void RecordTranslation(string appKey, string source, string translated, bool isShortTerm)
    {
        var src = source.Trim();
        var dst = translated.Trim();
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst)) return;

        lock (_lock)
        {
            if (isShortTerm && src.Length >= 3 && src.Length <= 26 && dst.Length <= 32)
            {
                if (!_glossaryByApp.TryGetValue(appKey, out var g))
                {
                    g = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _glossaryByApp[appKey] = g;
                }
                if (g.Count < MaxGlossaryEntries && !g.ContainsKey(src))
                    g[src] = dst;
            }

            if (src.Length >= 8)
            {
                if (!_dialogueByApp.TryGetValue(appKey, out var q))
                {
                    q = new Queue<(string, string)>(MaxDialogueHistory + 1);
                    _dialogueByApp[appKey] = q;
                }
                q.Enqueue((src, dst));
                while (q.Count > MaxDialogueHistory)
                    q.Dequeue();
            }
        }
    }

    public void EnsureBackgroundSceneSummary(
        WindowContextInfo info,
        byte[] smallJpeg,
        AppConfig config,
        TranslationService translator)
    {
        if (string.IsNullOrWhiteSpace(config.GeminiApiKey)) return;
        if (_visualSummaryByApp.ContainsKey(info.AppKey)) return;
        if (!_summaryInFlight.TryAdd(info.AppKey, 1)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var (summary, styleTag) = await translator.SummarizeSceneContextAsync(smallJpeg, info.WindowTitle, config, cts.Token);
                if (!string.IsNullOrWhiteSpace(summary))
                    _visualSummaryByApp[info.AppKey] = Truncate(summary.Replace('\n', ' ').Trim(), 180);

                var parsedStyle = FontStyleService.ParseStyleTag(styleTag);
                if (parsedStyle is not null)
                    _aiStyleByApp[info.AppKey] = parsedStyle.Value;
            }
            catch { }
            finally
            {
                _summaryInFlight.TryRemove(info.AppKey, out _);
            }
        });
    }

    public void Reset()
    {
        lock (_lock)
        {
            _dialogueByApp.Clear();
            _glossaryByApp.Clear();
        }
        _visualSummaryByApp.Clear();
        _aiStyleByApp.Clear();
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];
}
