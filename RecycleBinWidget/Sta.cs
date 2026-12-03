namespace RecycleBinWidget;

/// <summary>
/// Запуск кода в отдельном STA-потоке: Shell COM-объекты требуют однопоточный апартамент,
/// а UI-поток виджета занимать долгими операциями нельзя.
/// </summary>
internal static class Sta
{
    public static Task<T> Run<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(work());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "RecycleBin STA",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
