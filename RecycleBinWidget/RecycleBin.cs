using System.Runtime.InteropServices;
using System.Text;

namespace RecycleBinWidget;

/// <summary>
/// Сводка по корзине: сколько объектов и сколько байт они занимают.
/// </summary>
internal readonly record struct BinSummary(long Count, long Bytes);

/// <summary>
/// Объект из корзины в том виде, в каком его показывает виджет.
/// </summary>
/// <param name="Id">Путь к файлу внутри $Recycle.Bin — уникален для каждого объекта.</param>
/// <param name="Name">Исходное имя файла или папки.</param>
/// <param name="Ext">Расширение в нижнем регистре без точки; у папок пустое.</param>
/// <param name="Size">Размер в байтах (у папок может быть 0).</param>
/// <param name="Folder">Объект — папка.</param>
/// <param name="Deleted">Когда объект попал в корзину (UTC).</param>
/// <param name="Origin">Полный путь, откуда объект удалили; <c>null</c>, если его не удалось узнать.</param>
internal sealed record BinItem(string Id, string Name, string Ext, long Size, bool Folder, DateTime Deleted, string? Origin = null);

/// <summary>
/// Результат действия над объектами корзины (восстановление или удаление навсегда).
/// </summary>
/// <param name="Done">Объекты, с которыми всё получилось.</param>
/// <param name="Error">Текст первой ошибки, если что-то не получилось.</param>
internal sealed record BinActionResult(IReadOnlyList<string> Done, string? Error);

/// <summary>
/// Результат очистки корзины.
/// </summary>
internal readonly record struct EmptyResult(bool Ok, string? Error);

/// <summary>
/// Результат отправки файлов в корзину.
/// </summary>
/// <param name="Count">Сколько объектов отдано Проводнику на удаление.</param>
/// <param name="Cancelled">Пользователь отменил удаление в диалоге Проводника.</param>
/// <param name="Error">Текст ошибки, если Проводник не справился.</param>
internal readonly record struct RecycleResult(int Count, bool Cancelled, string? Error);

/// <summary>
/// Доступ к корзине Windows через Shell API.
/// </summary>
internal static class RecycleBin
{
    private const int CsidlBitBucket = 10;
    private const uint SherbNoConfirmation = 0x1;
    private const uint SherbNoProgressUi = 0x2;
    private const uint SherbNoSound = 0x4;
    private const int EUnexpected = unchecked((int)0x8000FFFF);

    /// <summary>
    /// Сколько объектов максимум просматриваем, чтобы найти самые свежие.
    /// </summary>
    private const int MaxScan = 5000;

    /// <summary>
    /// Быстрый запрос итогов по всем дискам. Дёшев, можно вызывать по таймеру.
    /// </summary>
    public static BinSummary Query()
    {
        var info = new ShQueryRbInfo { CbSize = Marshal.SizeOf<ShQueryRbInfo>() };
        var hr = SHQueryRecycleBin(null, ref info);
        return hr == 0 ? new BinSummary(info.NumItems, info.Size) : default;
    }

    /// <summary>
    /// Читает самые недавно удалённые объекты (новые первыми).
    /// </summary>
    public static Task<IReadOnlyList<BinItem>> ReadNewestAsync(int take) =>
        Sta.Run(() => ReadNewest(take));

    /// <summary>
    /// Безвозвратно очищает корзину на всех дисках без диалогов и звука Проводника.
    /// </summary>
    public static Task<EmptyResult> EmptyAsync() =>
        Sta.Run(() =>
        {
            var hr = SHEmptyRecycleBin(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);

            // E_UNEXPECTED Windows возвращает, когда корзина уже пуста.
            if (hr == 0 || hr == EUnexpected)
                return new EmptyResult(true, null);

            var message = Marshal.GetExceptionForHR(hr)?.Message ?? $"HRESULT 0x{hr:X8}";
            return new EmptyResult(false, message);
        });

    /// <summary>
    /// Отправляет файлы и папки в корзину — так же, как клавиша Delete в Проводнике: удаление можно отменить.
    /// Если корзины на диске нет (сетевая папка, флешка) или файл в неё не влезает, Проводник сам предупредит,
    /// что удалит безвозвратно, и даст отказаться.
    /// </summary>
    public static Task<RecycleResult> SendToBinAsync(IReadOnlyList<string> paths, IntPtr owner) =>
        Sta.Run(() =>
        {
            var op = new ShFileOpStruct
            {
                Hwnd = owner,
                Func = FoDelete,
                From = string.Join('\0', paths) + "\0\0",
                Flags = FofAllowUndo | FofNoConfirmation | FofWantNukeWarning,
            };
            var code = SHFileOperation(ref op);
            if (op.AnyOperationsAborted)
                return new RecycleResult(0, true, null);
            if (code != 0)
                return new RecycleResult(0, false, $"Проводник вернул ошибку 0x{code:X}");
            return new RecycleResult(paths.Count, false, null);
        });

    private static IReadOnlyList<BinItem> ReadNewest(int take)
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application")
            ?? throw new InvalidOperationException("Shell.Application недоступен.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic folderItems = shell.NameSpace(CsidlBitBucket).Items();
            int count = Math.Min((int)folderItems.Count, MaxScan);
            var list = new List<BinItem>(count);

            for (var i = 0; i < count; i++)
            {
                dynamic? item = folderItems.Item(i);
                if (item is null)
                    continue;

                string path = item.Path ?? "";
                string name = item.Name ?? "";
                var isFolder = Directory.Exists(path);
                var ext = isFolder ? "" : Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

                // При скрытых расширениях Name приходит без них — возвращаем, чтобы было понятно, что за файл.
                if (ext.Length > 0 && !name.EndsWith("." + ext, StringComparison.OrdinalIgnoreCase))
                    name = $"{name}.{ext}";

                var size = ToLong(Safe(() => (object?)item.ExtendedProperty("System.Size")));
                // Shell отдаёт время удаления в UTC, но без пометки (Kind = Unspecified) —
                // без неё странице оно уходит как местное, и «только что» превращается в «3 часа назад».
                var deleted = Safe(() => (object?)item.ExtendedProperty("System.Recycle.DateDeleted")) is DateTime d
                    ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
                    : DateTime.MinValue;

                list.Add(new BinItem(path, name, ext, size, isFolder, deleted));
            }

            // Откуда удалили, читаем только для тех, кого покажем: это по файлу на объект.
            return list
                .OrderByDescending(x => x.Deleted)
                .Take(take)
                .Select(x => x with { Origin = OriginOf(x.Id) })
                .ToList();
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>
    /// Возвращает объекты из корзины туда, откуда их удалили — как «Восстановить» в Проводнике.
    /// Если на старом месте уже есть объект с таким именем, восстановленный получит имя «имя (2)».
    /// </summary>
    public static Task<BinActionResult> RestoreAsync(IReadOnlyList<string> ids) =>
        Task.Run(() => ForEachItem(ids, "восстановить", (id, origin) =>
        {
            var folder = Directory.Exists(id);
            var target = FreePath(origin);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (folder)
                Directory.Move(id, target);
            else
                File.Move(id, target);

            File.Delete(InfoPath(id));
            Notify(folder ? ShcneRmDir : ShcneDelete, id);
            Notify(folder ? ShcneMkDir : ShcneCreate, target);
        }));

    /// <summary>
    /// Удаляет объекты из корзины безвозвратно, остальное содержимое корзины не трогает.
    /// </summary>
    public static Task<BinActionResult> PurgeAsync(IReadOnlyList<string> ids) =>
        Task.Run(() => ForEachItem(ids, "удалить", (id, _) =>
        {
            var folder = Directory.Exists(id);
            if (folder)
            {
                foreach (var entry in new DirectoryInfo(id).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                Directory.Delete(id, recursive: true);
            }
            else if (File.Exists(id))
            {
                File.SetAttributes(id, FileAttributes.Normal);
                File.Delete(id);
            }

            File.Delete(InfoPath(id));
            Notify(folder ? ShcneRmDir : ShcneDelete, id);
        }));

    /// <summary>
    /// Исходный путь объекта корзины. Его хранит служебный файл <c>$I…</c> рядом с самим объектом <c>$R…</c>.
    /// </summary>
    public static string? OriginOf(string id)
    {
        try
        {
            var data = File.ReadAllBytes(InfoPath(id));
            if (data.Length < 24)
                return null;

            // Формат $I: версия (8 байт), размер (8), время удаления (8), затем путь в UTF-16.
            // Версия 2 (Windows 10+) хранит длину пути, версия 1 — поле фиксированной длины в 260 символов.
            var version = BitConverter.ToInt64(data, 0);
            string path;
            if (version == 2 && data.Length >= 28)
            {
                var chars = BitConverter.ToInt32(data, 24);
                if (chars <= 0 || 28 + (long)chars * 2 > data.Length)
                    return null;
                path = Encoding.Unicode.GetString(data, 28, chars * 2);
            }
            else if (version == 1)
            {
                path = Encoding.Unicode.GetString(data, 24, Math.Min(520, data.Length - 24));
            }
            else
            {
                return null;
            }

            path = path.Split('\0')[0];
            return Path.IsPathFullyQualified(path) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Проверяет, что путь указывает на объект внутри корзины: <c>X:\$Recycle.Bin\SID\$R…</c>.
    /// Только с такими путями разрешено работать странице.
    /// </summary>
    public static bool IsBinItem(string id)
    {
        try
        {
            var full = Path.GetFullPath(id);
            var name = Path.GetFileName(full);
            var sidDir = Path.GetDirectoryName(full);
            var binDir = sidDir is null ? null : Path.GetDirectoryName(sidDir);
            var root = binDir is null ? null : Path.GetDirectoryName(binDir);
            return name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)
                && name.Length > 2
                && string.Equals(Path.GetFileName(binDir), "$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                && root is not null
                && string.Equals(root, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase)
                && string.Equals(full, id, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static BinActionResult ForEachItem(IReadOnlyList<string> ids, string verb, Action<string, string> action)
    {
        var done = new List<string>();
        string? error = null;
        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!IsBinItem(id) || (!File.Exists(id) && !Directory.Exists(id)))
                {
                    error ??= "Этого уже нет в корзине";
                    continue;
                }

                var origin = OriginOf(id);
                if (origin is null)
                {
                    error ??= "Не удалось узнать, откуда удалён объект";
                    continue;
                }

                action(id, origin);
                done.Add(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error($"Не удалось {verb} {id}", ex);
                error ??= ex.Message;
            }
        }

        if (done.Count > 0)
            SHUpdateRecycleBinIcon();
        return new BinActionResult(done, error);
    }

    /// <summary>
    /// <c>$R…</c> → <c>$I…</c> в той же папке.
    /// </summary>
    private static string InfoPath(string id) =>
        Path.Combine(Path.GetDirectoryName(id)!, "$I" + Path.GetFileName(id)[2..]);

    /// <summary>
    /// Свободное имя на месте исходного: «отчёт.docx» → «отчёт (2).docx», если старое занято.
    /// </summary>
    private static string FreePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    /// <summary>
    /// Сообщает Проводнику об изменении, чтобы открытые окна (и сама корзина) обновились сразу.
    /// </summary>
    private static void Notify(int eventId, string path)
    {
        var ptr = Marshal.StringToHGlobalUni(path);
        try
        {
            SHChangeNotify(eventId, ShcnfPathW, ptr, IntPtr.Zero);
            var parent = Path.GetDirectoryName(path);
            if (parent is not null)
            {
                var parentPtr = Marshal.StringToHGlobalUni(parent);
                try
                {
                    SHChangeNotify(ShcneUpdateDir, ShcnfPathW, parentPtr, IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeHGlobal(parentPtr);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static object? Safe(Func<object?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    private static long ToLong(object? value)
    {
        try
        {
            return value is null ? 0 : Convert.ToInt64(value);
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int CbSize;
        public long Size;
        public long NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);

    private const uint FoDelete = 0x0003;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofWantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;

        [MarshalAs(UnmanagedType.Bool)]
        public bool AnyOperationsAborted;

        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const int ShcneCreate = 0x00000002;
    private const int ShcneDelete = 0x00000004;
    private const int ShcneMkDir = 0x00000008;
    private const int ShcneRmDir = 0x00000010;
    private const int ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll")]
    private static extern void SHUpdateRecycleBinIcon();
}
