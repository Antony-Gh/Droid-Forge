namespace DroidForge.Application.Services;

public enum LiveLogSeverity
{
    Debug = 0,
    Information,
    Warning,
    Error,
}

public sealed record LiveLogEntry(
    DateTimeOffset Timestamp,
    LiveLogSeverity Severity,
    string Source,
    string Message);

/// <summary>Bounded in-memory buffer of structured application log entries for Advanced Mode and live diagnostics.</summary>
public interface ILiveLogBuffer
{
    IReadOnlyList<LiveLogEntry> Entries { get; }

    event EventHandler<LiveLogEntry>? EntryAdded;

    event EventHandler? Cleared;

    void Append(LiveLogEntry entry);

    void Clear();
}

public sealed class LiveLogBuffer(int capacity = 500) : ILiveLogBuffer
{
    private readonly int _capacity = Math.Max(50, capacity);
    private readonly Lock _sync = new();
    private readonly LinkedList<LiveLogEntry> _entries = new();

    public IReadOnlyList<LiveLogEntry> Entries
    {
        get
        {
            lock (_sync)
            {
                return _entries.ToArray();
            }
        }
    }

    public event EventHandler<LiveLogEntry>? EntryAdded;

    public event EventHandler? Cleared;

    public void Append(LiveLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_sync)
        {
            _entries.AddFirst(entry);
            while (_entries.Count > _capacity)
            {
                _entries.RemoveLast();
            }
        }

        EntryAdded?.Invoke(this, entry);
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
        }

        Cleared?.Invoke(this, EventArgs.Empty);
    }
}
