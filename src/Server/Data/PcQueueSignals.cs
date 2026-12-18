namespace Server.Data;

public enum PcQueue
{
    Commands,
    History,
    Speech
}

public sealed class PcQueueSignals
{
    private const int MaxWaitersPerQueue = 4;
    private readonly object _gate = new();
    private readonly Dictionary<(string PcId, PcQueue Queue), Signal> _signals = [];

    private sealed class Signal
    {
        public TaskCompletionSource Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters { get; set; }
    }

    public Subscription? Subscribe(string pcId, PcQueue queue)
    {
        lock (_gate)
        {
            var key = (pcId, queue);
            if (!_signals.TryGetValue(key, out Signal? signal))
            {
                signal = new Signal();
                _signals.Add(key, signal);
            }
            if (signal.Waiters >= MaxWaitersPerQueue) return null;
            signal.Waiters++;
            return new Subscription(signal.Source.Task, () => Release(key, signal));
        }
    }

    public void Notify(string pcId, PcQueue queue)
    {
        Signal? signal;
        lock (_gate)
        {
            _signals.Remove((pcId, queue), out signal);
        }
        signal?.Source.TrySetResult();
    }

    private void Release((string PcId, PcQueue Queue) key, Signal signal)
    {
        lock (_gate)
        {
            signal.Waiters--;
            if (signal.Waiters == 0 && _signals.TryGetValue(key, out Signal? active) && active == signal)
                _signals.Remove(key);
        }
    }

    public sealed class Subscription(Task signal, Action release) : IDisposable
    {
        public Task Signal { get; } = signal;
        public void Dispose() => release();
    }
}
