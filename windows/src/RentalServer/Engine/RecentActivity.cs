namespace RentalServer.Engine;

/// <summary>One line of recent activity, e.g. "Reboot PC: PC-05 acknowledged the command."</summary>
public sealed record ActivityItem(long Id, string AtUtc, bool Ok, string Message);

/// <summary>
/// A small, thread-safe list of recent events that more than one UI must see:
/// command acks, auto idle shutdowns, backup results. The window shows them in
/// its status line; the web panel gets them in the snapshot stream.
/// </summary>
public sealed class RecentActivity
{
    private const int Capacity = 30;
    private readonly object _gate = new();
    private readonly LinkedList<ActivityItem> _items = new();
    private long _nextId = 1;

    public ActivityItem Add(bool ok, string message)
    {
        lock (_gate)
        {
            var item = new ActivityItem(_nextId++, DateTimeOffset.UtcNow.ToString("o"), ok, message);
            _items.AddLast(item);
            while (_items.Count > Capacity) _items.RemoveFirst();
            return item;
        }
    }

    /// <summary>Newest last.</summary>
    public IReadOnlyList<ActivityItem> Latest(int count)
    {
        lock (_gate)
        {
            return _items.Skip(Math.Max(0, _items.Count - count)).ToList();
        }
    }
}
