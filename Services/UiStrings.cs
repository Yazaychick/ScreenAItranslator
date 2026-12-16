namespace ScreenTranslator.Services;

/// <summary>
/// Локализация системных текстов приложения (трей, уведомления, рамка выделения, подсказки оверлея).
/// Поддерживает: ru, en, uk, de, es, zh.
/// </summary>
public static class UiStrings
{
    public static readonly (string Code, string Name)[] SupportedUiLanguages =
    [
        ("ru", "Русский"),
        ("en", "English"),
        ("uk", "Українська"),
        ("de", "Deutsch"),
        ("es", "Español"),
        ("zh", "中文")
    ];

    public static string Normalize(string? code)
    {
        var c = (code ?? "ru").Trim().ToLowerInvariant();
        if (c.StartsWith("en")) return "en";
        if (c.StartsWith("uk")) return "uk";
        if (c.StartsWith("de")) return "de";
        if (c.StartsWith("es")) return "es";
        if (c.StartsWith("zh")) return "zh";
        return "ru";
    }

    public static string Get(string? lang, string key) => (Normalize(lang), key) switch
    {
        // Трей
        ("en", "tray_translate_area") => "Translate area",
        ("uk", "tray_translate_area") => "Перекласти область",
        ("de", "tray_translate_area") => "Bereich übersetzen",
        ("es", "tray_translate_area") => "Traducir área",
        ("zh", "tray_translate_area") => "翻译区域",
        (_, "tray_translate_area") => "Перевести область",

        ("en", "tray_translate_chat") => "Translate my text",
        ("uk", "tray_translate_chat") => "Перекласти мій текст",
        ("de", "tray_translate_chat") => "Meinen Text übersetzen",
        ("es", "tray_translate_chat") => "Traducir mi texto",
        ("zh", "tray_translate_chat") => "翻译我的输入",
        (_, "tray_translate_chat") => "Перевести мой текст",

        ("en", "tray_copy_text") => "Copy text from screen",
        ("uk", "tray_copy_text") => "Копіювати текст з екрана",
        ("de", "tray_copy_text") => "Text vom Bildschirm kopieren",
        ("es", "tray_copy_text") => "Copiar texto de la pantalla",
        ("zh", "tray_copy_text") => "复制屏幕文字",
        (_, "tray_copy_text") => "Копировать текст с экрана",

        ("en", "tray_mode_turbo") => "Mode: ⚡ Turbo (max speed)",
        ("uk", "tray_mode_turbo") => "Режим: ⚡ Турбо (макс. швидкість)",
        ("de", "tray_mode_turbo") => "Modus: ⚡ Turbo (max. Tempo)",
        ("es", "tray_mode_turbo") => "Modo: ⚡ Turbo (máx. velocidad)",
        ("zh", "tray_mode_turbo") => "模式：⚡ 极速（最快）",
        (_, "tray_mode_turbo") => "Режим: ⚡ Турбо (макс. скорость)",

        ("en", "tray_mode_smart") => "Mode: ✦ Smart (Gemini AI)",
        ("uk", "tray_mode_smart") => "Режим: ✦ Розумний (Gemini ШІ)",
        ("de", "tray_mode_smart") => "Modus: ✦ Smart (Gemini KI)",
        ("es", "tray_mode_smart") => "Modo: ✦ Inteligente (Gemini IA)",
        ("zh", "tray_mode_smart") => "模式：✦ 智能（Gemini AI）",
        (_, "tray_mode_smart") => "Режим: ✦ Умный (Gemini ИИ)",

        ("en", "tray_mode_grok") => "Mode: 𝕏 xAI Grok (Vision + Text)",
        ("uk", "tray_mode_grok") => "Режим: 𝕏 xAI Grok (Зір + Текст)",
        ("de", "tray_mode_grok") => "Modus: 𝕏 xAI Grok (Vision + Text)",
        ("es", "tray_mode_grok") => "Modo: 𝕏 xAI Grok (Visión + Texto)",
        ("zh", "tray_mode_grok") => "模式：𝕏 xAI Grok（视觉 + 文本）",
        (_, "tray_mode_grok") => "Режим: 𝕏 xAI Grok (ИИ + Vision)",

        ("en", "tray_settings") => "Settings...",
        ("uk", "tray_settings") => "Налаштування...",
        ("de", "tray_settings") => "Einstellungen...",
        ("es", "tray_settings") => "Configuración...",
        ("zh", "tray_settings") => "设置...",
        (_, "tray_settings") => "Настройки...",

        ("en", "tray_exit") => "Exit",
        ("uk", "tray_exit") => "Вихід",
        ("de", "tray_exit") => "Beenden",
        ("es", "tray_exit") => "Salir",
        ("zh", "tray_exit") => "退出",
        (_, "tray_exit") => "Выход",

        // Уведомления
        ("en", "toast_ready") => "ScreenTranslator ready",
        ("uk", "toast_ready") => "ScreenTranslator готовий",
        ("de", "toast_ready") => "ScreenTranslator bereit",
        ("es", "toast_ready") => "ScreenTranslator listo",
        ("zh", "toast_ready") => "ScreenTranslator 已就绪",
        (_, "toast_ready") => "ScreenTranslator готов",

        ("en", "toast_saved") => "Settings saved",
        ("uk", "toast_saved") => "Налаштування збережено",
        ("de", "toast_saved") => "Einstellungen gespeichert",
        ("es", "toast_saved") => "Configuración guardada",
        ("zh", "toast_saved") => "设置已保存",
        (_, "toast_saved") => "Настройки сохранены",

        ("en", "toast_copied") => "Copied",
        ("uk", "toast_copied") => "Скопійовано",
        ("de", "toast_copied") => "Kopiert",
        ("es", "toast_copied") => "Copiado",
        ("zh", "toast_copied") => "已复制",
        (_, "toast_copied") => "Скопировано",

        ("en", "toast_no_text") => "No text found in area",
        ("uk", "toast_no_text") => "Текст в області не знайдено",
        ("de", "toast_no_text") => "Kein Text im Bereich gefunden",
        ("es", "toast_no_text") => "No se encontró texto",
        ("zh", "toast_no_text") => "区域内未找到文字",
        (_, "toast_no_text") => "Текст в области не найден",

        ("en", "toast_mode_turbo") => "Mode: ⚡ Turbo",
        ("uk", "toast_mode_turbo") => "Режим: ⚡ Турбо",
        ("de", "toast_mode_turbo") => "Modus: ⚡ Turbo",
        ("es", "toast_mode_turbo") => "Modo: ⚡ Turbo",
        ("zh", "toast_mode_turbo") => "模式：⚡ 极速",
        (_, "toast_mode_turbo") => "Режим: ⚡ Турбо",

        ("en", "toast_mode_smart") => "Mode: ✦ Smart (Gemini)",
        ("uk", "toast_mode_smart") => "Режим: ✦ Розумний (Gemini)",
        ("de", "toast_mode_smart") => "Modus: ✦ Smart (Gemini)",
        ("es", "toast_mode_smart") => "Modo: ✦ Inteligente (Gemini)",
        ("zh", "toast_mode_smart") => "模式：✦ 智能 (Gemini)",
        (_, "toast_mode_smart") => "Режим: ✦ Умный (Gemini)",

        ("en", "toast_mode_grok") => "Mode: 𝕏 xAI Grok",
        ("uk", "toast_mode_grok") => "Режим: 𝕏 xAI Grok",
        ("de", "toast_mode_grok") => "Modus: 𝕏 xAI Grok",
        ("es", "toast_mode_grok") => "Modo: 𝕏 xAI Grok",
        ("zh", "toast_mode_grok") => "模式：𝕏 xAI Grok",
        (_, "toast_mode_grok") => "Режим: 𝕏 xAI Grok",

        // Рамка выделения
        ("en", "select_translate") => "Select area to translate",
        ("uk", "select_translate") => "Виділіть область тексту для перекладу",
        ("de", "select_translate") => "Bereich zum Übersetzen auswählen",
        ("es", "select_translate") => "Selecciona el área a traducir",
        ("zh", "select_translate") => "框选要翻译的文字区域",
        (_, "select_translate") => "Выделите область текста для перевода",

        ("en", "select_copy") => "Select area to copy text",
        ("uk", "select_copy") => "Виділіть область — текст скопіюється в буфер",
        ("de", "select_copy") => "Bereich auswählen, um Text zu kopieren",
        ("es", "select_copy") => "Selecciona el área para copiar texto",
        ("zh", "select_copy") => "框选要复制的文字区域",
        (_, "select_copy") => "Выделите область — текст скопируется в буфер",

        ("en", "select_cancel") => "   •   RMB or Esc — cancel",
        ("uk", "select_cancel") => "   •   ПКМ або Esc — скасувати",
        ("de", "select_cancel") => "   •   Rechtsklick / Esc — Abbrechen",
        ("es", "select_cancel") => "   •   Clic der. o Esc — cancelar",
        ("zh", "select_cancel") => "   •   右键或 Esc 取消",
        (_, "select_cancel") => "   •   ПКМ или Esc — отмена",

        _ => key
    };
}
