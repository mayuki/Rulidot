using System.Collections.Concurrent;

namespace Rulidot.Audio;

/// <summary>
/// A thread that runs what is posted to it in order: where a sink opens and closes its device, away from the kernel's
/// thread (which only posts) and from the device's (which only renders).
/// </summary>
internal sealed class ControlThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly Thread _thread;
    private readonly Action<string> _log;

    public ControlThread(string name, Action<string> log)
    {
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = name };
        _thread.Start();
    }

    private void Run()
    {
        foreach (var action in _work.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _log($"[audio] {ex.Message}");
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> on the thread, after what was posted before; nothing once disposed.</summary>
    public void Post(Action action)
    {
        try
        {
            _work.TryAdd(action);
        }
        catch (InvalidOperationException)
        {
            // (disposed)
        }
    }

    /// <summary>Posts <paramref name="action"/> after <paramref name="delay"/>.</summary>
    public void PostAfter(TimeSpan delay, Action action)
        // (Task.Delay's timer is rooted while it waits; a Timer nobody holds may be collected first)
        => _ = Task.Delay(delay).ContinueWith(_ => Post(action), TaskScheduler.Default);

    /// <summary>Runs what was posted, then ends the thread.</summary>
    public void Dispose()
    {
        _work.CompleteAdding();
        // A driver may still be inside Start after the timeout. Leave its
        // queued close intact so it can finish when the driver returns.
        if (Thread.CurrentThread != _thread && _thread.Join(TimeSpan.FromSeconds(5)))
            _work.Dispose();
    }
}
