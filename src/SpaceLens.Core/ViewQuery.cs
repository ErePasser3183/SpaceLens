using System.Text;

namespace SpaceLens.Core;

public sealed record ViewItem(int Id, string Name, long Bytes, bool Directory, string Category, string RelativePath,
    long ModifiedTicks, NodeFlags Flags, long? CurrentBytes = null);
public sealed record MapItem(int Id, string Name, long Bytes, bool Directory, string Category, IReadOnlyList<MapItem>? Children = null,
    string? ValueText = null, string? DetailText = null);
public readonly record struct DirectoryDetail(int Depth, int Revision);
public sealed record ViewResult(IReadOnlyList<ViewItem> Rows, IReadOnlyList<MapItem> Map, long MatchCount, long MatchBytes, bool Filtered);
public sealed record QueryOptions(string Search = "", string Category = "全部类型", long MinimumBytes = 0,
    bool LargestFiles = false, string Sort = "大小 ↓", int Limit = 2000, int MapDepth = 3, int MapLimit = 6000,
    IReadOnlyDictionary<int, DirectoryDetail>? ExpandedDepths = null, DiskSnapshot? Baseline = null)
{
    public bool IsFiltered => Search.Length > 0 || Category != "全部类型" || MinimumBytes > 0 || LargestFiles;
}

public static class ViewQuery
{
    public static ViewResult Build(NodeStore store, int root, QueryOptions options, CancellationToken token)
    {
        lock (store.SyncRoot) return BuildLocked(store, root, options, token);
    }
    private static ViewResult BuildLocked(NodeStore store, int root, QueryOptions options, CancellationToken token)
    {
        var comparison = options.Baseline?.CompareLocked(store, token);
        long Weight(int id) => comparison?.Growth[id] ?? store[id].Bytes;
        var search = string.IsNullOrWhiteSpace(options.Search) ? null : new FileSearch(options.Search);
        var best = new PriorityQueue<int, long>();
        // The map always uses the largest values. For other sorts select the first N
        // from ALL matches using a second bounded heap, with its worst row at the head.
        bool byName = options.Sort == "名称 A–Z";
        int CompareRows(int a, int b)
        {
            int order = byName ? 0 : store[b].ModifiedTicks.CompareTo(store[a].ModifiedTicks);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(store[a].Name, store[b].Name);
            return order != 0 ? order : a.CompareTo(b);
        }
        var list = (byName || options.Sort == "修改时间 ↓") && options.Limit > 0
            ? new PriorityQueue<int, int>(Comparer<int>.Create((a, b) => CompareRows(b, a))) : null;
        int retained = list is null ? Math.Max(options.Limit, options.MapLimit) : options.MapLimit;
        long count = 0, matchedBytes = 0;
        var pending = new Stack<int>();
        pending.Push(root);
        bool recursive = options.IsFiltered;
        while (pending.TryPop(out int parent))
        {
            bool inPath = search?.AcceptsDirectory(store, parent) ?? true;
            foreach (int id in store.Children(parent))
            {
                token.ThrowIfCancellationRequested();
                var node = store[id];
                if (recursive && node.IsDirectory) { pending.Push(id); continue; }
                if (!inPath || node.Bytes < options.MinimumBytes || (search is not null && !search.AcceptsFile(node))) continue;
                long bytes = comparison?.Growth[id] ?? node.Bytes;
                if (comparison is not null && bytes <= 0) continue;
                if (options.Category != "全部类型" && DisplayFormat.Category(node.Name) != options.Category) continue;
                count++; matchedBytes += bytes;
                // A bounded heap prevents folders with millions of children from allocating a million UI rows.
                if (best.Count < retained) best.Enqueue(id, bytes);
                else if (best.TryPeek(out _, out long smallest) && bytes > smallest) best.DequeueEnqueue(id, bytes);
                if (list is not null)
                {
                    if (list.Count < options.Limit) list.Enqueue(id, id);
                    else if (CompareRows(id, list.Peek()) < 0) list.DequeueEnqueue(id, id);
                }
            }
            if (!recursive) break;
        }
        var ids = best.UnorderedItems.Select(x => x.Element).OrderByDescending(Weight).ThenBy(id => store[id].Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var map = MakeMap(store, ids.Take(options.MapLimit), matchedBytes, token, recursive ? 1 : Math.Clamp(options.MapDepth, 1, 15),
            options.MapLimit, recursive ? null : options.ExpandedDepths, options.Baseline, comparison);
        string prefix = store.FullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var rowIds = list is null ? ids.Take(options.Limit) : list.UnorderedItems.Select(x => x.Element).Order(Comparer<int>.Create(CompareRows));
        var rows = rowIds.Select(id =>
        {
            var n = store[id];
            string relative = recursive ? store.FullPath(id)[prefix.Length..] : n.Name;
            return new ViewItem(id, n.Name, Weight(id), n.IsDirectory, n.IsDirectory ? "文件夹" : DisplayFormat.Category(n.Name),
                relative, n.ModifiedTicks, n.Flags, comparison is null ? null : n.Bytes);
        });
        return new ViewResult(rows.ToArray(), map, count, matchedBytes, recursive);
    }

    private static List<MapItem> MakeMap(NodeStore store, IEnumerable<int> ids, long total, CancellationToken token, int depth, int itemLimit,
        IReadOnlyDictionary<int, DirectoryDetail>? expandedDepths, DiskSnapshot? baseline, DiskSnapshot.Comparison? comparison,
        int level = 1, int inheritedRevision = -1)
    {
        var result = new List<MapItem>();
        long shown = 0;
        foreach (int id in ids)
        {
            token.ThrowIfCancellationRequested();
            var n = store[id];
            long bytes = comparison?.Growth[id] ?? n.Bytes;
            if (bytes <= 0) continue;
            IReadOnlyList<MapItem>? children = null;
            int localDepth = depth, revision = inheritedRevision;
            // A newer parent click supersedes older descendant expansions. A later child click
            // may open that child again, without disturbing other branches or the global depth.
            if (expandedDepths is not null && expandedDepths.TryGetValue(id, out var detail) && detail.Revision > inheritedRevision)
            { localDepth = detail.Depth; revision = detail.Revision; }
            localDepth = Math.Clamp(localDepth, 1, 16 - level);
            if (localDepth > 1 && n.IsDirectory)
            {
                // Allocate breadth by projected area at every level. A global traversal budget must
                // not silently collapse later siblings to a different depth.
                int childLimit = Math.Clamp((int)Math.Ceiling(itemLimit * (double)bytes / Math.Max(1, total)), 1, Math.Max(1, itemLimit));
                var top = new PriorityQueue<int, long>();
                foreach (int child in store.Children(id))
                {
                    token.ThrowIfCancellationRequested();
                    long weight = comparison?.Growth[child] ?? store[child].Bytes;
                    if (weight <= 0) continue;
                    if (top.Count < childLimit) top.Enqueue(child, weight);
                    else if (top.TryPeek(out _, out long min) && weight > min) top.DequeueEnqueue(child, weight);
                }
                children = MakeMap(store, top.UnorderedItems.OrderByDescending(x => x.Priority).Select(x => x.Element),
                    bytes, token, localDepth - 1, childLimit, expandedDepths, baseline, comparison, level + 1, revision);
            }
            result.Add(new MapItem(id, n.Name, bytes, n.IsDirectory, n.IsDirectory ? "文件夹" : DisplayFormat.Category(n.Name), children,
                ValueText: comparison is null ? null : "+" + DisplayFormat.Size(bytes),
                DetailText: comparison is null ? null : baseline!.Detail(comparison, id, n)));
            shown += bytes;
        }
        // An invisible spacer preserves the exact total. Never invent a labelled folder for omitted entries.
        if (total > shown) result.Add(new MapItem(-1, "", total - shown, false, "其他"));
        return result;
    }

    public static void ExportCsv(string path, NodeStore store, IEnumerable<ViewItem> rows)
    {
        // Snapshot paths before writing; live deletion/renaming may occur while the export is saved.
        (ViewItem Row, string Path)[] snapshot;
        lock (store.SyncRoot) snapshot = rows.Where(row => store.IsActive(row.Id)).Select(row => (row, store.FullPath(row.Id))).ToArray();
        using var writer = new StreamWriter(path, false, new UTF8Encoding(true));
        bool growth = snapshot.Length > 0 && snapshot[0].Row.CurrentBytes.HasValue;
        writer.WriteLine(FullExport.Header(growth));
        foreach (var (row, fullPath) in snapshot)
            FullExport.WriteRow(writer, row.Name, fullPath, row.Category, row.Bytes, row.ModifiedTicks, row.Flags, growth ? row.CurrentBytes : null);
    }
}
