using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace RecycleBinWidget;

/// <summary>
/// Где виджет живёт относительно других окон.
/// </summary>
internal enum WidgetLayer
{
    /// <summary>
    /// Закреплён на рабочем столе: всегда под остальными окнами.
    /// </summary>
    Desktop,

    /// <summary>
    /// Обычное окно: поднимается при клике.
    /// </summary>
    Normal,

    /// <summary>
    /// Всегда поверх всех окон.
    /// </summary>
    TopMost,
}

/// <summary>
/// Настройки виджета, которые переживают перезапуск: позиция окна и слой.
/// </summary>
internal sealed class WidgetSettings
{
    public int? Left { get; set; }

    public int? Top { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<WidgetLayer>))]
    public WidgetLayer Layer { get; set; } = WidgetLayer.Desktop;

    /// <summary>
    /// Ненадолго показывать спрятанный или закрытый окнами виджет, когда в корзину что-то попадает.
    /// </summary>
    public bool PeekOnDelete { get; set; } = true;

    /// <summary>
    /// Звуковые эффекты виджета.
    /// </summary>
    public bool Sound { get; set; } = true;

    /// <summary>
    /// Сезонное оформление: снег зимой, гирлянда под Новый год, цветок весной и так далее.
    /// </summary>
    public bool Seasonal { get; set; } = true;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RecycleBinWidget",
        "settings.json");

    public static WidgetSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<WidgetSettings>(File.ReadAllText(FilePath)) ?? new WidgetSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Битый или недоступный файл — начинаем с настроек по умолчанию.
        }

        return new WidgetSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Не сохранилось — не повод ронять виджет.
        }
    }
}

/// <summary>
/// Автозапуск через HKCU\...\Run — без прав администратора.
/// </summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RecycleBinWidget";

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" {Program.StartupArg}");
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Текущая тема Windows для приложений.
/// </summary>
internal static class Theme
{
    public static bool IsDark
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
    }
}
