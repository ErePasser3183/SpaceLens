namespace SpaceLens.Core;

public sealed record DiskChange(string Path, long? Before, long? After);
public sealed record DiskChangeGroup(long Count, long Bytes, IReadOnlyList<DiskChange> Rows);
public sealed record DiskChangeReport(DiskChangeGroup Added, DiskChangeGroup Grown, DiskChangeGroup Shrunk, DiskChangeGroup Deleted);

public sealed partial class DiskSnapshot
{
    private sealed class ChangeGroupBuilder
    {
        private const int Limit = 2000;
        private readonly PriorityQueue<(int Id, long? Before, long? After), long> largest = new();
        private long count, total;

        public void Add(int id, long? before, long? after)
        {
            long bytes = Math.Abs(after.GetValueOrDefault() - before.GetValueOrDefault());
            count++;
            total += bytes;
            if (largest.Count < Limit) largest.Enqueue((id, before, after), bytes);
            else if (largest.TryPeek(out _, out long min) && bytes > min) largest.DequeueEnqueue((id, before, after), bytes);
        }

        public DiskChangeGroup Finish(Func<int, string> getPath, CancellationToken token)
        {
            var rows = new DiskChange[largest.Count];
            for (int i = rows.Length - 1; i >= 0; i--)
            {
                token.ThrowIfCancellationRequested();
                var (id, before, after) = largest.Dequeue();
                rows[i] = new DiskChange(getPath(id), before, after);
            }
            return new DiskChangeGroup(count, total, rows);
        }
    }

    private string SnapshotPath(int id)
    {
        var parts = new Stack<string>();
        for (; id > 0; id = entries[id].Parent) parts.Push(entries[id].Name);
        return Path.Combine(Root, string.Join(Path.DirectorySeparatorChar, parts));
    }

    public DiskChangeReport GetChanges(NodeStore store, int root, CancellationToken token = default)
    {
        const byte seen = 1, skip = 2;
        int oldRoot;
        byte[] marks;
        DiskChangeGroup added, grown, shrunk;
        lock (store.SyncRoot)
        {
            token.ThrowIfCancellationRequested();
            if (!store.IsActive(root) || !store[root].IsDirectory) throw new ArgumentException("请选择有效目录。", nameof(root));
            var previous = CompareLocked(store, token).Previous;
            oldRoot = previous[root];
            if (oldRoot == Excluded)
            {
                var empty = new DiskChangeGroup(0, 0, []);
                return new DiskChangeReport(empty, empty, empty, empty);
            }

            var additions = new ChangeGroupBuilder();
            var increases = new ChangeGroupBuilder();
            var decreases = new ChangeGroupBuilder();
            marks = oldRoot == Missing ? [] : new byte[entries.Length];
            var pending = new Stack<int>();
            pending.Push(root);
            while (pending.TryPop(out int parent))
            {
                foreach (int id in store.Children(parent))
                {
                    token.ThrowIfCancellationRequested();
                    var node = store[id];
                    int prior = previous[id];
                    if (prior == Excluded)
                    {
                        // A known file or folder can become inaccessible or turn into a
                        // reparse point. Its previous contents must not appear as deletions.
                        int blocked = FindEntry(previous[parent], node.Name);
                        if (blocked >= 0) marks[blocked] = skip;
                    }
                    else if (node.IsDirectory) pending.Push(id);
                    else if (prior == Missing) additions.Add(id, null, node.Bytes);
                    else
                    {
                        marks[prior] = seen;
                        long before = entries[prior].Bytes;
                        if (node.Bytes > before) increases.Add(id, before, node.Bytes);
                        else if (node.Bytes < before) decreases.Add(id, before, node.Bytes);
                    }
                }
            }
            added = additions.Finish(store.FullPath, token);
            grown = increases.Finish(store.FullPath, token);
            shrunk = decreases.Finish(store.FullPath, token);
        }

        // The remaining work only needs immutable snapshot data. Propagate exclusion
        // and subtree boundaries in parent-first order, outside the live store lock.
        var deleted = new ChangeGroupBuilder();
        if (oldRoot >= 0)
        {
            for (int i = oldRoot + 1; i < entries.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var entry = ref entries[i];
                if (entry.Parent < oldRoot || marks[entry.Parent] == skip || entry.Bytes == Unknown)
                    marks[i] = skip;
                else if (!entry.Directory && marks[i] == 0)
                    deleted.Add(i, entry.Bytes, null);
            }
        }
        return new DiskChangeReport(added, grown, shrunk, deleted.Finish(SnapshotPath, token));
    }
}
