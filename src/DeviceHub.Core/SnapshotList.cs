using System.Collections;

namespace DeviceHub.Core;

// The hub loop adds and removes devices while the window, the lamp timer and the
// input threads walk through them. Every change makes a new array, so a loop that
// is already running keeps the one it started with.
public sealed class SnapshotList<T> : IReadOnlyList<T>
{
    private readonly object _gate = new();
    private volatile T[] _items = [];

    public int Count => _items.Length;
    public T this[int index] => _items[index];

    public void Add(T item)
    {
        lock (_gate)
            _items = [.. _items, item];
    }

    public bool Remove(T item)
    {
        lock (_gate)
        {
            var index = Array.IndexOf(_items, item);
            if (index < 0)
                return false;
            _items = [.. _items[..index], .. _items[(index + 1)..]];
            return true;
        }
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
