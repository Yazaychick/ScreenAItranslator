using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using ScreenTranslator.Models;

namespace ScreenTranslator.Services;

public sealed class ConfigService
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegistryName = "ScreenTranslator";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigPath { get; }

    public ConfigService()
    {
        var baseDir = AppContext.BaseDirectory;
        var portablePath = Path.Combine(baseDir, "config.json");

        if (CanWriteToDirectory(baseDir))
        {
            ConfigPath = portablePath;
        }
        else
        {
            var appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ScreenTranslator");
            Directory.CreateDirectory(appDataDir);
            ConfigPath = Path.Combine(appDataDir, "config.json");
        }
    }

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg is not null)
                {
                    cfg.UiLanguage = UiStrings.Normalize(cfg.UiLanguage);
                    cfg.ScreenHotkey ??= HotkeyBinding.DefaultScreenHotkey;
                    cfg.ChatHotkey ??= HotkeyBinding.DefaultChatHotkey;
                    cfg.CopyTextHotkey ??= HotkeyBinding.DefaultCopyTextHotkey;
                    cfg.FontSize = Math.Clamp(cfg.FontSize, 12, 28);
                    cfg.OverlayOpacity = Math.Clamp(cfg.OverlayOpacity, 0.35, 0.96);
                    if (string.IsNullOrWhiteSpace(cfg.GeminiModel) || cfg.GeminiModel.Contains("gemini-3-flash", StringComparison.OrdinalIgnoreCase))
                        cfg.GeminiModel = "gemini-3.5-flash-lite";
                    if (string.IsNullOrWhiteSpace(cfg.XaiModel) || cfg.XaiModel.StartsWith("grok-2", StringComparison.OrdinalIgnoreCase))
                        cfg.XaiModel = "grok-4.20-non-reasoning";
                    cfg.XaiApiKey ??= string.Empty;
                    cfg.StartWithWindows = IsAutostartEnabled();
                    return cfg;
                }
            }
        }
        catch
        {
            // Повреждённый конфиг — вернём дефолтный
        }

        var defaultCfg = new AppConfig
        {
            StartWithWindows = IsAutostartEnabled()
        };
        Save(defaultCfg);
        return defaultCfg;
    }

    public void Save(AppConfig config)
    {
        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigPath, json);
        ApplyAutostart(config.StartWithWindows);
    }

    public static bool IsAutostartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return key?.GetValue(AppRegistryName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyAutostart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null) return;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                    key.SetValue(AppRegistryName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(AppRegistryName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Игнорируем отказ прав доступа к реестру
        }
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".probe_{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
