using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RecycleBinWidget;

/// <summary>
/// Окно-виджет без рамки: внутри WebView2 с анимированной корзиной, рядом иконка в трее.
/// Окно следит за настоящей корзиной Windows и очищает её по команде со страницы.
/// </summary>
internal sealed class WidgetForm : Form
{
    private const int WidthDip = 300;
    private const int MarginDip = 24;
    private const int PileSize = 10;

    /// <summary>
    /// Сколько объектов максимум отдаём в список «всё содержимое корзины», который открывается по счётчику.
    /// </summary>
    private const int ListLimit = 1000;
    private const string HostName = "widget.local";

    private const int WsExToolWindow = 0x00000080;
    private const int CsDropShadow = 0x00020000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly NotifyIcon _tray = new();
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _dragTimer = new() { Interval = 10 };

    /// <summary>
    /// Сколько виджет ещё показывается после того, как анимация падения закончилась.
    /// </summary>
    private readonly System.Windows.Forms.Timer _peekLinger = new() { Interval = 1500 };

    /// <summary>
    /// Страховка: если страница не сообщит о конце анимации, прячем виджет всё равно.
    /// </summary>
    private readonly System.Windows.Forms.Timer _peekGuard = new() { Interval = 8000 };
    private readonly WidgetSettings _settings = WidgetSettings.Load();
    private readonly Icon _iconEmpty;
    private readonly Icon _iconFull;

    private BinSummary? _lastSummary;
    private bool _webReady;
    private bool _emptying;
    private bool _refreshing;
    private bool _exiting;
    private bool _closed;
    private bool _cleanedUp;
    private bool _pinnedToDesktop;
    private bool _peeking;
    private bool _peekWasVisible;

    /// <summary>
    /// Виджет вызвали ярлыком: он поверх всех, пока не щёлкнут в другое окно, потом возвращается на свой слой.
    /// </summary>
    private bool _summoned;

    /// <summary>
    /// Показать виджет, как только загрузится страница: пока WebView2 стартует, он сам забирает и отдаёт фокус.
    /// </summary>
    private bool _summonWhenReady;

    /// <summary>
    /// Пока виджет вызван ярлыком, следим, не перешёл ли пользователь в другое окно.
    /// </summary>
    private readonly System.Windows.Forms.Timer _summonWatch = new() { Interval = 250 };
    private IntPtr _summonForeground;
    private IntPtr _defaultOwner;
    private int _heightDip = 500;
    private Point _dragCursorStart;
    private Point _dragWindowStart;

    /// <summary>
    /// Виджет закрыт насовсем: пользователь выбрал «Выход» или Windows завершает сеанс.
    /// </summary>
    public event EventHandler? Exited;

    /// <summary>
    /// Окно уничтожено извне — так бывает, когда перезапускается Проводник
    /// и вместе с рабочим столом уносит закреплённые на нём окна.
    /// </summary>
    public event EventHandler? Lost;

    public WidgetForm()
    {
        Text = "Корзина";
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.IsDark ? Color.FromArgb(0x1e, 0x21, 0x25) : Color.FromArgb(0xff, 0xfa, 0xf2);

        _iconEmpty = Native.LoadStockIcon(Native.SiidRecycler) ?? SystemIcons.Application;
        _iconFull = Native.LoadStockIcon(Native.SiidRecyclerFull) ?? _iconEmpty;
        Icon = _iconFull;

        _web.DefaultBackgroundColor = BackColor;
        Controls.Add(_web);

        ApplySize();
        Location = InitialLocation();
        BuildTray();

        _pollTimer.Tick += async (_, _) => await RefreshAsync(force: false);
        _dragTimer.Tick += (_, _) => OnDragTick();
        _peekLinger.Tick += (_, _) => EndPeek();
        _peekGuard.Tick += (_, _) => EndPeek();
        _summonWatch.Tick += (_, _) => OnSummonWatchTick();
    }

    /// <summary>
    /// Выглядывающий виджет не должен уводить фокус у окна, в котором вы работаете.
    /// </summary>
    protected override bool ShowWithoutActivation => _peeking;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExToolWindow;   // не показываться в Alt+Tab
            cp.ClassStyle |= CsDropShadow;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.RoundCorners(Handle);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            CancelPeek();
            EndSummon();
        }

        // WinForms при показе окна заново выставляет ему своего владельца (окно для ShowInTaskbar = false),
        // поэтому слой применяем после того, как показ полностью отработал.
        if (Visible && IsHandleCreated)
            BeginInvoke(ApplyLayer);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WmWindowPosChanging && _pinnedToDesktop)
            Native.KeepAtBottom(m.LParam);

        base.WndProc(ref m);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        base.OnHandleDestroyed(e);
        if (_closed || RecreatingHandle)
            return;

        Cleanup();
        Lost?.Invoke(this, EventArgs.Empty);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            await InitWebAsync();
            _pollTimer.Start();
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            Log.Error("Не найден WebView2 Runtime", ex);
            MessageBox.Show(
                "Для виджета нужен Microsoft Edge WebView2 Runtime.\nУстановите его с сайта Microsoft и запустите виджет снова.",
                "Виджет корзины",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            ExitApp();
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось запустить WebView2", ex);
            MessageBox.Show(
                $"Не удалось запустить движок отображения виджета (WebView2):\n{ex.Message}\n\nПодробности в файле:\n{Log.FilePath}",
                "Виджет корзины",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            ExitApp();
        }
    }

    /// <summary>
    /// Показывает виджет поверх всех окон и делает активным — так он отвечает на запуск с ярлыка,
    /// даже если спрятан в трей или закрыт окнами. Переход в другое окно вернёт его на свой слой.
    /// </summary>
    public void Summon()
    {
        if (_closed)
            return;

        if (!_webReady)
        {
            _summonWhenReady = true;
            return;
        }

        CancelPeek();
        _summoned = true;
        _pinnedToDesktop = false;   // иначе WndProc не даст подняться наверх
        if (!Visible)
            Show();

        Native.SetTopMost(Handle, true);
        Activate();

        // Windows может не отдать фокус (если пользователь уже работает в другом окне),
        // поэтому конец показа ловим по смене активного окна, а не по Deactivate.
        _summonForeground = Native.ForegroundWindow();
        _summonWatch.Start();
    }

    private void OnSummonWatchTick()
    {
        var foreground = Native.ForegroundWindow();
        if (foreground == _summonForeground || foreground == IntPtr.Zero)
            return;

        if (Native.IsOwnWindow(foreground))
        {
            _summonForeground = foreground;
            return;
        }

        EndSummon();
        ApplyLayer();
    }

    private void EndSummon()
    {
        _summonWatch.Stop();
        _summoned = false;
        _summonWhenReady = false;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplySize();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Alt+F4 прячет виджет в трей, выйти можно только из меню трея.
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        SavePosition();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true;
        Cleanup();
        base.OnFormClosed(e);
        Exited?.Invoke(this, EventArgs.Empty);
    }

    private void Cleanup()
    {
        if (_cleanedUp)
            return;

        _cleanedUp = true;
        _tray.Visible = false;
        _tray.Dispose();
        _pollTimer.Dispose();
        _dragTimer.Dispose();
        _peekLinger.Dispose();
        _peekGuard.Dispose();
        _summonWatch.Dispose();
    }

    /// <summary>
    /// Применяет слой из настроек. «На рабочем столе» — владельцем окна становится рабочий стол,
    /// поэтому виджет не прячется по Win+D, а WndProc держит его под остальными окнами.
    /// </summary>
    private void ApplyLayer()
    {
        // Пока виджет выглядывает или вызван ярлыком, он временно поверх всех; слой вернётся в EndPeek / OnDeactivate.
        if (!IsHandleCreated || _closed || _peeking || _summoned)
            return;

        var desktopWindow = Native.FindDesktopWindow();
        var currentOwner = Native.GetOwner(Handle);
        if (_defaultOwner == IntPtr.Zero && currentOwner != desktopWindow)
            _defaultOwner = currentOwner;

        var layer = _settings.Layer;
        TopMost = layer == WidgetLayer.TopMost;

        // Выглядывание меняет «поверх всех» в обход WinForms, поэтому выставляем флаг и напрямую.
        Native.SetTopMost(Handle, layer == WidgetLayer.TopMost);

        var desktop = layer == WidgetLayer.Desktop ? desktopWindow : IntPtr.Zero;
        _pinnedToDesktop = desktop != IntPtr.Zero;
        Native.SetOwner(Handle, _pinnedToDesktop ? desktop : _defaultOwner);
        if (_pinnedToDesktop)
            Native.SendToBottom(Handle);
    }

    private async Task InitWebAsync()
    {
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RecycleBinWidget",
            "WebView2");
        var env = await CoreWebView2Environment.CreateAsync(browserExecutableFolder: null, userDataFolder: dataDir);
        await _web.EnsureCoreWebView2Async(env);
        Log.Info($"WebView2 {env.BrowserVersionString} готов");

        var core = _web.CoreWebView2;
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
#if !DEBUG
        settings.AreDevToolsEnabled = false;
#endif

        core.SetVirtualHostNameToFolderMapping(
            HostName,
            Path.Combine(AppContext.BaseDirectory, "web"),
            CoreWebView2HostResourceAccessKind.DenyCors);

        // Страница виджета — единственное, что здесь можно открыть.
        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith($"https://{HostName}/", StringComparison.OrdinalIgnoreCase))
                args.Cancel = true;
        };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.WebMessageReceived += OnWebMessage;

        _web.Source = new Uri($"https://{HostName}/index.html");
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "ready":
                    if (!_webReady)
                        Log.Info("Страница виджета загружена");
                    _webReady = true;
                    PostConfig();
                    if (_summonWhenReady)
                    {
                        _summonWhenReady = false;
                        Summon();
                    }

                    await RefreshAsync(force: true);
                    break;
                case "sound":
                    _settings.Sound = root.GetProperty("on").GetBoolean();
                    _settings.Save();
                    break;
                case "size":
                    _heightDip = (int)Math.Ceiling(root.GetProperty("h").GetDouble());
                    ApplySize();
                    break;
                case "drag-start":
                    StartDrag();
                    break;
                case "empty":
                    await EmptyAsync();
                    break;
                case "hide":
                    Hide();
                    break;
                case "settled":
                    if (_peeking)
                    {
                        _peekLinger.Stop();
                        _peekLinger.Start();
                    }

                    break;
                case "open-bin":
                    OpenBinInExplorer();
                    break;
                case "recycle":
                    await RecycleDroppedAsync(DroppedPaths(e));
                    break;
                case "restore":
                case "purge":
                    await BinActionAsync(root);
                    break;
                case "reveal":
                    RevealOrigin(root.GetProperty("id").GetString() ?? "");
                    break;
                case "list":
                    await ListAsync(root.GetProperty("rid").GetInt32());
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Debug.WriteLine($"Непонятное сообщение от страницы: {ex.Message}");
        }
    }

    /// <summary>
    /// Отправляет странице актуальное состояние корзины, если оно изменилось (или если просят принудительно).
    /// </summary>
    private async Task RefreshAsync(bool force)
    {
        if (!_webReady || _emptying || _refreshing)
            return;

        var summary = RecycleBin.Query();
        if (!force && summary == _lastSummary)
            return;

        _refreshing = true;
        try
        {
            var items = await RecycleBin.ReadNewestAsync(PileSize);
            var grew = _lastSummary is { } previous && summary.Count > previous.Count;
            _lastSummary = summary;

            // Показываем виджет до отправки состояния, чтобы анимация падения шла уже на экране.
            if (grew && ShouldPeek())
                StartPeek();

            Post(new
            {
                type = "state",
                count = summary.Count,
                bytes = summary.Bytes,
                items = items.Select(ToPage),
            });
            UpdateTray(summary);
        }
        catch (Exception ex)
        {
            // Ошибка Shell COM не должна ронять виджет: попробуем на следующем тике.
            Debug.WriteLine($"Не удалось прочитать корзину: {ex}");
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// Объект корзины в том виде, в каком его ждёт страница.
    /// </summary>
    private static object ToPage(BinItem i) => new
    {
        id = i.Id,
        name = i.Name,
        ext = i.Ext,
        size = i.Size,
        folder = i.Folder,
        deleted = i.Deleted == DateTime.MinValue ? (DateTime?)null : i.Deleted,
        from = KnownFolders.Describe(i.Origin),
    };

    /// <summary>
    /// Всё содержимое корзины (самые новые первыми, не больше <see cref="ListLimit"/>) для списка по клику на счётчик.
    /// </summary>
    private async Task ListAsync(int rid)
    {
        try
        {
            var items = await RecycleBin.ReadNewestAsync(ListLimit);
            var summary = RecycleBin.Query();
            Post(new { type = "reply", rid, ok = true, total = summary.Count, bytes = summary.Bytes, items = items.Select(ToPage) });
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось прочитать содержимое корзины для списка", ex);
            Post(new { type = "reply", rid, ok = false, error = "Не получилось прочитать корзину" });
        }
    }

    private async Task EmptyAsync()
    {
        if (_emptying)
            return;

        _emptying = true;
        var started = Stopwatch.StartNew();
        EmptyResult result;
        try
        {
            var work = RecycleBin.EmptyAsync();
            var progress = ReportEmptyingAsync(work);
            try
            {
                result = await work;
            }
            finally
            {
                await progress;
            }
        }
        catch (Exception ex)
        {
            result = new EmptyResult(false, ex.Message);
        }
        finally
        {
            _emptying = false;
        }

        if (result.Ok)
            Log.Info($"Корзина очищена за {started.Elapsed.TotalSeconds:0.0} с");
        else
            Log.Error($"Не удалось очистить корзину: {result.Error}");
        Post(new { type = "emptied", ok = result.Ok, error = result.Error });
        await RefreshAsync(force: true);
    }

    /// <summary>
    /// Пока корзина очищается, раз в полсекунды сообщает странице, сколько ещё осталось.
    /// Большая корзина очищается долго, и без этого анимация на странице выглядит зависшей.
    /// </summary>
    private async Task ReportEmptyingAsync(Task work)
    {
        while (await Task.WhenAny(work, Task.Delay(500)) != work)
        {
            try
            {
                // Подсчёт на большой корзине небыстрый — не держим им поток окна.
                var left = await Task.Run(RecycleBin.Query);
                if (!work.IsCompleted)
                    Post(new { type = "emptying", count = left.Count, bytes = left.Bytes });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Не удалось узнать, сколько осталось очистить: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Пути файлов, которые бросили на виджет: страница передаёт их как объекты File.
    /// То, что уже лежит в корзине, не трогаем — повторное удаление оттуда было бы безвозвратным.
    /// </summary>
    private static List<string> DroppedPaths(CoreWebView2WebMessageReceivedEventArgs e)
    {
        var paths = new List<string>();
        if (e.AdditionalObjects is not { } objects)
            return paths;

        foreach (var obj in objects)
        {
            if (obj is not CoreWebView2File { Path: { Length: > 0 } path })
                continue;

            var full = Path.GetFullPath(path);
            if (full.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Path.GetPathRoot(full)?.TrimEnd('\\') == full.TrimEnd('\\'))
                continue;   // целый диск в корзину не отправить
            if (File.Exists(full) || Directory.Exists(full))
                paths.Add(full);
        }

        return paths;
    }

    private async Task RecycleDroppedAsync(List<string> paths)
    {
        if (paths.Count == 0)
        {
            Post(new { type = "recycled", ok = true, count = 0, error = "Эти объекты нельзя отправить в корзину" });
            return;
        }

        Log.Info($"Перетащено в корзину, объектов: {paths.Count}");
        RecycleResult result;
        try
        {
            result = await RecycleBin.SendToBinAsync(paths, Handle);
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось отправить файлы в корзину", ex);
            result = new RecycleResult(0, false, ex.Message);
        }

        if (result.Error is not null)
            Log.Error($"Не удалось отправить файлы в корзину: {result.Error}");

        Post(new
        {
            type = "recycled",
            ok = result.Error is null,
            count = result.Count,
            error = result.Cancelled ? "Удаление отменено" : result.Error,
            undo = result.Count > 0 ? await FindRecycledAsync(paths) : [],
        });
        await RefreshAsync(force: true);
    }

    /// <summary>
    /// Находит в корзине только что брошенные файлы, чтобы их можно было вернуть кнопкой «Вернуть».
    /// </summary>
    private static async Task<IReadOnlyList<string>> FindRecycledAsync(List<string> paths)
    {
        try
        {
            var dropped = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            var newest = await RecycleBin.ReadNewestAsync(paths.Count + 20);
            return newest.Where(i => i.Origin is not null && dropped.Remove(i.Origin)).Select(i => i.Id).ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось найти брошенные файлы в корзине", ex);
            return [];
        }
    }

    /// <summary>
    /// Восстановление или удаление навсегда отдельных объектов: из меню мусора или кнопкой «Вернуть».
    /// Страница ждёт ответ с тем же <c>rid</c>, чтобы проиграть анимацию только для получившихся объектов.
    /// </summary>
    private async Task BinActionAsync(JsonElement root)
    {
        var type = root.GetProperty("type").GetString();
        var rid = root.GetProperty("rid").GetInt32();
        var ids = root.GetProperty("ids").EnumerateArray()
            .Select(x => x.GetString() ?? "")
            .Where(RecycleBin.IsBinItem)
            .ToList();

        BinActionResult result;
        try
        {
            result = type == "restore" ? await RecycleBin.RestoreAsync(ids) : await RecycleBin.PurgeAsync(ids);
        }
        catch (Exception ex)
        {
            Log.Error($"Не удалось выполнить «{type}»", ex);
            result = new BinActionResult([], ex.Message);
        }

        Log.Info($"{(type == "restore" ? "Восстановлено" : "Удалено навсегда")}: {result.Done.Count} из {ids.Count}");
        Post(new { type = "reply", rid, ok = result.Done.Count > 0, ids = result.Done, error = result.Error });
        await RefreshAsync(force: true);
    }

    /// <summary>
    /// Открывает папку, откуда удалили объект. Если её уже нет — ближайшую существующую выше.
    /// </summary>
    private static void RevealOrigin(string id)
    {
        if (!RecycleBin.IsBinItem(id) || RecycleBin.OriginOf(id) is not { } origin)
            return;

        var folder = Path.GetDirectoryName(origin);
        while (folder is not null && !Directory.Exists(folder))
            folder = Path.GetDirectoryName(folder);
        if (folder is not null)
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void PostConfig() =>
        Post(new { type = "config", sound = _settings.Sound, seasonal = _settings.Seasonal });

    private void Post(object message)
    {
        if (_web.CoreWebView2 is { } core)
            core.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    /* ---------- размер и положение окна ---------- */

    private int Scale(int dip) => (int)Math.Round(dip * DeviceDpi / 96.0);

    private void ApplySize()
    {
        ClientSize = new Size(Scale(WidthDip), Scale(_heightDip));
        KeepOnScreen();
    }

    private Point InitialLocation()
    {
        if (_settings is { Left: int left, Top: int top })
        {
            var saved = new Rectangle(left, top, Width, Height);
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(saved)))
                return saved.Location;
        }

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        return new Point(area.Right - Width - Scale(MarginDip), area.Bottom - Height - Scale(MarginDip));
    }

    private void KeepOnScreen()
    {
        var area = Screen.FromRectangle(Bounds).WorkingArea;
        var x = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
        var y = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        if (x != Left || y != Top)
            Location = new Point(x, y);
    }

    private void SavePosition()
    {
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    /// <summary>
    /// Перетаскивание: страница сообщает о нажатии, а дальше окно само следует за курсором,
    /// пока кнопка мыши зажата. Так не нужно гонять каждое движение мыши через WebView2.
    /// </summary>
    private void StartDrag()
    {
        _dragCursorStart = Cursor.Position;
        _dragWindowStart = Location;
        _dragTimer.Start();
    }

    private void OnDragTick()
    {
        if (!Native.IsPrimaryMouseDown())
        {
            _dragTimer.Stop();
            KeepOnScreen();
            SavePosition();
            return;
        }

        var cursor = Cursor.Position;
        Location = new Point(
            _dragWindowStart.X + cursor.X - _dragCursorStart.X,
            _dragWindowStart.Y + cursor.Y - _dragCursorStart.Y);
    }

    /* ---------- трей ---------- */

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Показать / скрыть", null, (_, _) => ToggleVisible());
        menu.Items.Add("Открыть корзину", null, (_, _) => OpenBinInExplorer());
        menu.Items.Add(new ToolStripSeparator());

        var layerMenu = new ToolStripMenuItem("Расположение");
        (WidgetLayer Layer, string Title)[] layers =
        [
            (WidgetLayer.Desktop, "На рабочем столе (за окнами)"),
            (WidgetLayer.Normal, "Как обычное окно"),
            (WidgetLayer.TopMost, "Поверх всех окон"),
        ];
        foreach (var (layer, title) in layers)
        {
            var item = new ToolStripMenuItem(title) { Checked = _settings.Layer == layer, Tag = layer };
            item.Click += (_, _) =>
            {
                _settings.Layer = layer;
                _settings.Save();
                ApplyLayer();
                foreach (ToolStripMenuItem other in layerMenu.DropDownItems)
                    other.Checked = (WidgetLayer)other.Tag! == layer;
            };
            layerMenu.DropDownItems.Add(item);
        }

        menu.Items.Add(layerMenu);

        var peek = new ToolStripMenuItem("Показывать при удалении") { CheckOnClick = true, Checked = _settings.PeekOnDelete };
        peek.CheckedChanged += (_, _) =>
        {
            _settings.PeekOnDelete = peek.Checked;
            _settings.Save();
        };
        menu.Items.Add(peek);

        var seasonal = new ToolStripMenuItem("Сезонное оформление") { CheckOnClick = true, Checked = _settings.Seasonal };
        seasonal.CheckedChanged += (_, _) =>
        {
            _settings.Seasonal = seasonal.Checked;
            _settings.Save();
            PostConfig();
        };
        menu.Items.Add(seasonal);

        var autostart = new ToolStripMenuItem("Запускать вместе с Windows") { CheckOnClick = true, Checked = Autostart.IsEnabled };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);
        menu.Items.Add(autostart);

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());

        _tray.ContextMenuStrip = menu;
        _tray.Icon = _iconEmpty;
        _tray.Text = "Корзина";
        _tray.Visible = true;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ToggleVisible();
        };
    }

    private void UpdateTray(BinSummary summary)
    {
        _tray.Icon = summary.Count > 0 ? _iconFull : _iconEmpty;
        _tray.Text = summary.Count > 0
            ? $"Корзина: {summary.Count} {Plural(summary.Count)} · {FormatBytes(summary.Bytes)}"
            : "Корзина пуста";
    }

    /* ---------- «выглядывание» при удалении ---------- */

    private bool ShouldPeek() =>
        _settings.PeekOnDelete
        && !_summoned
        && (!Visible || _settings.Layer != WidgetLayer.TopMost)
        && !Native.IsUserBusy();

    /// <summary>
    /// Временно показывает виджет поверх всех окон без фокуса, чтобы было видно, как мусор падает в корзину.
    /// </summary>
    private void StartPeek()
    {
        if (!_peeking)
        {
            _peekWasVisible = Visible;
            _peeking = true;
            _pinnedToDesktop = false;   // иначе WndProc не даст подняться наверх
            if (!Visible)
                Show();
            Native.SetTopMost(Handle, true);
        }

        _peekLinger.Stop();
        _peekGuard.Stop();
        _peekGuard.Start();
    }

    /// <summary>
    /// Возвращает виджет туда, где он был: обратно в трей или на свой слой.
    /// </summary>
    private void EndPeek()
    {
        _peekLinger.Stop();
        if (!_peeking)
            return;

        // Пока курсор над виджетом, не прячем — вдруг его как раз хотят нажать.
        if (Bounds.Contains(Cursor.Position))
        {
            _peekLinger.Start();
            return;
        }

        _peekGuard.Stop();
        _peeking = false;
        Native.SetTopMost(Handle, false);
        if (_peekWasVisible)
            ApplyLayer();
        else
            Hide();
    }

    /// <summary>
    /// Выглядывание прервано: виджет спрятали вручную или пользователь решил оставить его на экране.
    /// </summary>
    private void CancelPeek()
    {
        if (!_peeking)
            return;

        _peekLinger.Stop();
        _peekGuard.Stop();
        _peeking = false;
        Native.SetTopMost(Handle, false);
    }

    private void ToggleVisible()
    {
        // Клик по трею, пока виджет выглянул, — значит, его хотят оставить.
        if (Visible && !_peeking)
        {
            Hide();
            return;
        }

        Summon();
    }

    private static void OpenBinInExplorer() =>
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });

    private void ExitApp()
    {
        _exiting = true;
        Close();
    }

    /* ---------- форматирование для подсказки в трее ---------- */

    private static string FormatBytes(long bytes)
    {
        const double mb = 1024 * 1024;
        const double gb = mb * 1024;
        if (bytes <= 0)
            return "0 Б";
        if (bytes >= gb)
            return (bytes / gb).ToString("0.0", Ru) + " ГБ";
        if (bytes >= mb)
        {
            var m = bytes / mb;
            return (m < 10 ? m.ToString("0.0", Ru) : Math.Round(m).ToString(Ru)) + " МБ";
        }

        return Math.Max(1, Math.Round(bytes / 1024.0)).ToString(Ru) + " КБ";
    }

    private static string Plural(long n)
    {
        var m10 = n % 10;
        var m100 = n % 100;
        if (m10 == 1 && m100 != 11)
            return "объект";
        if (m10 is >= 2 and <= 4 && (m100 < 12 || m100 > 14))
            return "объекта";
        return "объектов";
    }
}
