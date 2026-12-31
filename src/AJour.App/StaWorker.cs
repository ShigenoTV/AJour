using System.Collections.Concurrent;

namespace AJour.App;

/// <summary>
/// Thread STA unique où vivent tous les objets COM (WMI, Windows Update). L'interface reste ainsi
/// fluide pendant une recherche de plusieurs minutes. Task.Run ne convient pas : ses threads sont MTA.
/// </summary>
internal sealed class StaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = [];

    public StaWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in _queue.GetConsumingEnumerable()) work();
        })
        { IsBackground = true, Name = "COM (STA)" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public Task<T> Run<T>(Func<T> work)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { completion.SetResult(work()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task;
    }

    public void Dispose() => _queue.CompleteAdding();
}
