namespace Clip;

// UI-thread owned. The caller supplies a conservative decoded allocation cost.
internal sealed class BoundedLruCache<TKey, TValue>(int maxEntries, long maxBytes) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Bytes)>> entries = new();
    private readonly LinkedList<(TKey Key, TValue Value, long Bytes)> recent = new();
    internal int Count => entries.Count;
    internal long Bytes { get; private set; }

    internal bool TryGet(TKey key, out TValue value)
    {
        if (!entries.TryGetValue(key, out var node)) { value = default!; return false; }
        recent.Remove(node); recent.AddFirst(node);
        value = node.Value.Value;
        return true;
    }
    internal void Add(TKey key, TValue value, long bytes)
    {
        if (entries.Remove(key, out var old)) { recent.Remove(old); Bytes -= old.Value.Bytes; }
        if (bytes < 0 || bytes > maxBytes || maxEntries < 1) return;
        while (entries.Count >= maxEntries || Bytes > maxBytes - bytes)
        {
            var last = recent.Last!;
            entries.Remove(last.Value.Key); recent.RemoveLast(); Bytes -= last.Value.Bytes;
        }
        entries.Add(key, recent.AddFirst((key, value, bytes))); Bytes += bytes;
    }
    internal void Clear() { entries.Clear(); recent.Clear(); Bytes = 0; }
}
