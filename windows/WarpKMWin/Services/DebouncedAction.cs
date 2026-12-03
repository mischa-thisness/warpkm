using System.Windows.Threading;

namespace WarpKMWin.Services;

/// <summary>
/// Coalesces a burst of requests into one run of an action on the dispatcher thread: the action
/// runs once the requests have stopped for <c>delay</c>, or at once on <see cref="Flush"/>.
/// The flyout uses it so that slider ticks, canvas drags and typing write config.json once
/// instead of on every change (PERF-3). Call it from the dispatcher thread only.
/// </summary>
public sealed class DebouncedAction
{
    private readonly DispatcherTimer _timer;
    private readonly Action _action;

    public DebouncedAction(Dispatcher dispatcher, TimeSpan delay, Action action)
    {
        _action = action;
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = delay };
        _timer.Tick += (_, _) => Flush();
    }

    /// <summary>True while a request is waiting to run.</summary>
    public bool IsPending { get; private set; }

    /// <summary>Schedules the action, restarting the delay if a request is already waiting.</summary>
    public void Request()
    {
        IsPending = true;
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>Drops a waiting request without running the action.</summary>
    public void Cancel()
    {
        _timer.Stop();
        IsPending = false;
    }

    /// <summary>Runs the action now if a request is waiting; does nothing otherwise.</summary>
    public void Flush()
    {
        _timer.Stop();
        if (!IsPending) return;
        IsPending = false;
        _action();
    }
}
