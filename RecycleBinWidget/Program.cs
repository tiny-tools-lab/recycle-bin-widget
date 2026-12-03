using System.Runtime.InteropServices;

namespace RecycleBinWidget;

internal static class Program
{
    private const string MutexName = @"Local\RecycleBinWidget.Singleton";
    private const string ShowEventName = @"Local\RecycleBinWidget.Show";

    /// <summary>
    /// С этим ключом виджет запускается из автозагрузки: тихо встаёт на своё место, не перекрывая окна.
    /// </summary>
    public const string StartupArg = "--startup";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--configure", StringComparer.OrdinalIgnoreCase))
            return Configure(args);

        // Виджет уже работает (возможно, спрятан или закрыт окнами) — просим его показаться.
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            SummonRunningInstance();
            return 0;
        }

        var fromStartup = args.Contains(StartupArg, StringComparer.OrdinalIgnoreCase);
        Log.Info($"Запуск {Application.ProductVersion}, {Environment.OSVersion}, {RuntimeInformation.OSArchitecture}, " +
                 $"из автозагрузки: {fromStartup}, папка: {AppContext.BaseDirectory}");

        try
        {
            ApplicationConfiguration.Initialize();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => Fail(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Fail(e.ExceptionObject as Exception);

            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            Application.Run(new WidgetContext(showEvent, summonOnStart: !fromStartup));
            Log.Info("Виджет закрыт");
            return 0;
        }
        catch (Exception ex)
        {
            Fail(ex);
            return 1;
        }
    }

    private static void SummonRunningInstance()
    {
        // Право вывести окно на передний план есть у нас (нас только что запустил пользователь) — отдаём его виджету.
        AllowSetForegroundWindow(AsfwAny);
        if (EventWaitHandle.TryOpenExisting(ShowEventName, out var showEvent))
        {
            using (showEvent)
                showEvent.Set();
        }
    }

    /// <summary>
    /// Неожиданная ошибка: записываем в журнал и говорим об этом, вместо того чтобы молча исчезнуть.
    /// </summary>
    private static void Fail(Exception? ex)
    {
        Log.Error("Необработанная ошибка", ex);
        MessageBox.Show(
            $"Виджет корзины столкнулся с ошибкой и будет закрыт:\n{ex?.Message}\n\nПодробности в файле:\n{Log.FilePath}",
            "Виджет корзины",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        Environment.Exit(1);
    }

    /// <summary>
    /// Применяет настройки без запуска виджета — так их передаёт установщик:
    /// <c>--configure --layer=desktop|normal|topmost --peek=true|false --sound=true|false --autostart=true|false</c>.
    /// Ключи, которых нет в командной строке, не трогаются.
    /// </summary>
    private static int Configure(string[] args)
    {
        var settings = WidgetSettings.Load();
        var exitCode = 0;

        foreach (var arg in args)
        {
            var parts = arg.Split('=', 2);
            if (parts.Length != 2)
                continue;

            var key = parts[0].ToLowerInvariant();
            var value = parts[1];
            var ok = key switch
            {
                "--layer" => TryApply<WidgetLayer>(value, v => settings.Layer = v),
                "--peek" => TryApply<bool>(value, v => settings.PeekOnDelete = v),
                "--sound" => TryApply<bool>(value, v => settings.Sound = v),
                "--autostart" => TryApply<bool>(value, Autostart.Set),
                _ => false,
            };
            if (!ok)
                exitCode = 2;
        }

        settings.Save();
        Log.Info($"Настройки от установщика: {string.Join(' ', args)}, код {exitCode}");
        return exitCode;
    }

    private static bool TryApply<T>(string value, Action<T> apply)
    {
        if (typeof(T) == typeof(bool) && bool.TryParse(value, out var flag))
        {
            apply((T)(object)flag);
            return true;
        }

        if (typeof(T).IsEnum && Enum.TryParse(typeof(T), value, ignoreCase: true, out var parsed))
        {
            apply((T)parsed!);
            return true;
        }

        return false;
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}

/// <summary>
/// Держит виджет живым. Окно, закреплённое на рабочем столе, Windows уничтожает вместе с ним,
/// когда перезапускается Проводник, — тогда через пару секунд создаём окно заново.
/// Ещё слушает сигнал от повторного запуска (ярлык, меню «Пуск») и показывает виджет.
/// </summary>
internal sealed class WidgetContext : ApplicationContext
{
    private const int RespawnDelayMs = 2000;

    private readonly RegisteredWaitHandle _showWait;
    private WidgetForm? _form;

    public WidgetContext(EventWaitHandle showEvent, bool summonOnStart)
    {
        _showWait = ThreadPool.RegisterWaitForSingleObject(
            showEvent,
            (_, _) => OnShowRequested(),
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);

        Spawn(summonOnStart);
    }

    private void OnShowRequested()
    {
        var form = _form;
        if (form is null || form.IsDisposed || !form.IsHandleCreated)
            return;

        Log.Info("Повторный запуск — показываем виджет");
        form.BeginInvoke(form.Summon);
    }

    private void Spawn(bool summon)
    {
        var form = new WidgetForm();
        _form = form;
        form.Exited += (_, _) =>
        {
            _showWait.Unregister(null);
            ExitThread();
        };
        form.Lost += (_, _) =>
        {
            Log.Info("Окно виджета уничтожено извне, создаём заново");
            var timer = new System.Windows.Forms.Timer { Interval = RespawnDelayMs };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                form.Dispose();
                Spawn(summon: false);
            };
            timer.Start();
        };
        form.Show();
        if (summon)
            form.Summon();
    }
}
