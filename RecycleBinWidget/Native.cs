using System.Runtime.InteropServices;

namespace RecycleBinWidget;

/// <summary>
/// Обёртки над WinAPI, которых нет в WinForms.
/// </summary>
internal static class Native
{
    public const uint SiidRecycler = 31;
    public const uint SiidRecyclerFull = 32;

    private const uint ShgsiIcon = 0x100;
    private const uint ShgsiSmallIcon = 0x1;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int GwlpHwndParent = -8;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private const int QunsBusy = 2;
    private const int QunsRunningD3DFullScreen = 3;
    private const int QunsPresentationMode = 4;

    /// <summary>
    /// Поднимает окно поверх всех (или снимает это), не забирая фокус у текущего окна.
    /// </summary>
    public static void SetTopMost(IntPtr hwnd, bool topMost) =>
        SetWindowPos(hwnd, topMost ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);

    /// <summary>
    /// Пользователю сейчас не до виджета: полноэкранное приложение, игра или режим презентации.
    /// </summary>
    public static bool IsUserBusy() =>
        SHQueryUserNotificationState(out var state) == 0
        && state is QunsBusy or QunsRunningD3DFullScreen or QunsPresentationMode;

    public const int WmWindowPosChanging = 0x0046;

    /// <summary>
    /// Окно, с которым сейчас работает пользователь.
    /// </summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>
    /// Окно принадлежит этому процессу (сам виджет, его меню в трее и т. п.).
    /// </summary>
    public static bool IsOwnWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero
        && GetWindowThreadProcessId(hwnd, out var pid) != 0
        && pid == (uint)Environment.ProcessId;

    /// <summary>
    /// Окно рабочего стола (Progman) — оно всегда в самом низу Z-порядка.
    /// </summary>
    public static IntPtr FindDesktopWindow() => FindWindow("Progman", null);

    /// <summary>
    /// Владелец окна. Окно всегда рисуется над своим владельцем и сворачивается вместе с ним.
    /// </summary>
    public static IntPtr GetOwner(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GwlpHwndParent) : GetWindowLong32(hwnd, GwlpHwndParent);

    public static void SetOwner(IntPtr hwnd, IntPtr owner)
    {
        if (IntPtr.Size == 8)
            SetWindowLongPtr64(hwnd, GwlpHwndParent, owner);
        else
            SetWindowLong32(hwnd, GwlpHwndParent, owner);
    }

    /// <summary>
    /// Отправляет окно в самый низ — сразу над рабочим столом-владельцем.
    /// </summary>
    public static void SendToBottom(IntPtr hwnd) =>
        SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);

    /// <summary>
    /// Подменяет в WM_WINDOWPOSCHANGING любое изменение Z-порядка на «в самый низ»:
    /// клик по виджету или активация не вытаскивают его поверх других окон.
    /// </summary>
    public static void KeepAtBottom(IntPtr windowPos)
    {
        var pos = Marshal.PtrToStructure<WindowPos>(windowPos);
        if ((pos.Flags & SwpNoZOrder) != 0)
            return;

        pos.HwndInsertAfter = HwndBottom;
        Marshal.StructureToPtr(pos, windowPos, fDeleteOld: false);
    }

    /// <summary>
    /// Системная иконка корзины (пустой или полной) — та же, что на рабочем столе.
    /// </summary>
    public static Icon? LoadStockIcon(uint siid)
    {
        var info = new ShStockIconInfo { CbSize = (uint)Marshal.SizeOf<ShStockIconInfo>(), SzPath = "" };
        if (SHGetStockIconInfo(siid, ShgsiIcon | ShgsiSmallIcon, ref info) != 0 || info.HIcon == IntPtr.Zero)
            return null;

        try
        {
            using var borrowed = Icon.FromHandle(info.HIcon);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(info.HIcon);
        }
    }

    /// <summary>
    /// Скругляет углы окна средствами DWM (Windows 11; на Windows 10 просто ничего не делает).
    /// </summary>
    public static void RoundCorners(IntPtr hwnd)
    {
        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    /// <summary>
    /// Зажата ли сейчас основная кнопка мыши — с учётом поменянных местами кнопок.
    /// </summary>
    public static bool IsPrimaryMouseDown()
    {
        var key = SystemInformation.MouseButtonsSwapped ? VkRButton : VkLButton;
        return (GetAsyncKeyState(key) & 0x8000) != 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShStockIconInfo
    {
        public uint CbSize;
        public IntPtr HIcon;
        public int SysImageIndex;
        public int Icon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string SzPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd;
        public IntPtr HwndInsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong32(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(uint siid, uint uFlags, ref ShStockIconInfo psii);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
