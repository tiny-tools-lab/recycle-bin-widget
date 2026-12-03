using System.Runtime.InteropServices;

namespace RecycleBinWidget;

/// <summary>
/// Короткие понятные названия папок для подсказки «откуда удалён»:
/// вместо <c>C:\Users\имя\Desktop</c> — «Рабочий стол».
/// </summary>
internal static class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    private static readonly Lazy<(string Path, string Title)[]> Folders = new(() =>
    {
        var list = new List<(string, string)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Рабочий стол"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Документы"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Изображения"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Музыка"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Видео"),
        };
        if (Downloads() is { } downloads)
            list.Add((downloads, "Загрузки"));
        list.Add((Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Папка пользователя"));

        // Сначала самые длинные пути: «Документы» внутри папки пользователя должны победить её саму.
        return list.Where(x => x.Item1.Length > 0).OrderByDescending(x => x.Item1.Length).ToArray();
    });

    /// <summary>
    /// Папка, из которой удалён объект, в коротком виде: «Рабочий стол», «Загрузки\Фото» или полный путь.
    /// </summary>
    public static string? Describe(string? originPath)
    {
        var folder = originPath is null ? null : Path.GetDirectoryName(originPath);
        if (string.IsNullOrEmpty(folder))
            return null;

        foreach (var (path, title) in Folders.Value)
        {
            if (string.Equals(folder, path, StringComparison.OrdinalIgnoreCase))
                return title;
            if (folder.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
                return title + folder[path.Length..];
        }

        return folder;
    }

    private static string? Downloads()
    {
        try
        {
            if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out var ptr) != 0)
                return null;
            try
            {
                return Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
