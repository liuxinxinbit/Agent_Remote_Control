namespace AgentAdapters.Transport;

internal sealed class StderrDiagnosticsBuffer
{
    private readonly int _capacity;
    private readonly Queue<string> _lines;
    private readonly object _gate = new();

    public StderrDiagnosticsBuffer(int capacity = 200)
    {
        _capacity = Math.Max(10, capacity);
        _lines = new Queue<string>(_capacity);
    }

    public void Add(string line)
    {
        lock (_gate)
        {
            if (_lines.Count >= _capacity)
            {
                _lines.Dequeue();
            }

            _lines.Enqueue(line);
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            return _lines.ToArray();
        }
    }
}
