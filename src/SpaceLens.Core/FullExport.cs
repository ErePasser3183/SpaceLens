using System.Text;

namespace SpaceLens.Core;

public static class FullExport
{
    // Export in traversal order. Neither the map's area budget nor the list's
    // row limit applies. Do not hold the shared store lock during disk writes.
    public static long Save(string path, NodeStore store, int root, QueryOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".spacelens-{Guid.NewGuid():N}.tmp");
        var search = string.IsNullOrWhiteSpace(options.Search) ? null : new FileSearch(options.Search);
        DiskSnapshot.Comparison? comparison;
        long revision;
        int next;
        bool inPath;
        lock (store.SyncRoot)
        {
            if (!store.IsActive(root) || !store[root].IsDirectory) throw new IOException("导出目录已变化，请刷新后重试。");
            comparison = options.Baseline?.CompareLocked(store, token);
            revision = store.Revision;
            next = store[root].FirstChild;
            inPath = search?.AcceptsDirectory(store, root) ?? true;
        }

        void EnsureUnchanged()
        {
            if (store.Revision != revision) throw new IOException("扫描结果在导出期间发生变化，请重新导出。");
        }

        var resume = new Stack<(int Next, bool InPath)>();
        const int batchSize = 256;
        var batch = new List<(DiskNode Node, string Path, long Weight)>(batchSize);
        long count = 0;
        bool created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                created = true;
                using var writer = new StreamWriter(output, new UTF8Encoding(true), 16384);
                writer.WriteLine(Header(comparison is not null));
                while (next >= 0 || resume.Count > 0)
                {
                    batch.Clear();
                    lock (store.SyncRoot)
                    {
                        EnsureUnchanged();
                        // Bound inspected nodes as well as matches for very selective filters.
                        for (int i = 0; i < batchSize; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (next < 0)
                            {
                                if (!resume.TryPop(out var saved)) break;
                                (next, inPath) = saved;
                            }
                            int id = next;
                            var node = store[id];
                            next = node.NextSibling;
                            if (options.IsFiltered && node.IsDirectory)
                            {
                                if (node.FirstChild < 0) continue;
                                if (next >= 0) resume.Push((next, inPath));
                                next = node.FirstChild;
                                inPath = search?.AcceptsDirectory(store, id) ?? true;
                                continue;
                            }
                            if (!inPath || node.Bytes < options.MinimumBytes || search?.AcceptsFile(node) == false) continue;
                            long weight = comparison?.Growth[id] ?? node.Bytes;
                            if (comparison is not null && weight <= 0) continue;
                            if (options.Category != "全部类型" && DisplayFormat.Category(node.Name) != options.Category) continue;
                            batch.Add((node, store.FullPath(id), weight));
                        }
                    }
                    foreach (var (node, fullPath, weight) in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        WriteRow(writer, node.Name, fullPath, node.IsDirectory ? "文件夹" : DisplayFormat.Category(node.Name),
                            weight, node.ModifiedTicks, node.Flags, comparison is null ? null : node.Bytes);
                        count++;
                    }
                }
            }
            lock (store.SyncRoot) EnsureUnchanged();
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            created = false;
            return count;
        }
        finally { if (created) File.Delete(temp); }
    }

    internal static string Header(bool growth) =>
        growth ? "名称,路径,类型,增长字节数,修改时间UTC,状态,当前字节数" : "名称,路径,类型,字节数,修改时间UTC,状态";

    internal static void WriteRow(TextWriter writer, string name, string fullPath, string category, long bytes,
        long modifiedTicks, NodeFlags flags, long? currentBytes)
    {
        string modified = modifiedTicks > 0 ? new DateTime(modifiedTicks, DateTimeKind.Utc).ToString("O") : "";
        writer.WriteLine($"{Csv(name)},{Csv(fullPath)},{Csv(category)},{bytes},{Csv(modified)},{Csv(flags.ToString())}" +
            (currentBytes.HasValue ? $",{currentBytes}" : ""));
    }

    private static string Csv(string value)
    {
        // Prevent spreadsheet applications from interpreting filename text as a formula.
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
