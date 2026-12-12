using SpaceLens.Core;

internal static class DiskGrowthChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "SpaceLens-growth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            CheckOrderingAndSearch(folder, check);
            CheckGrowth(folder, check);
            CheckChanges(folder, check);
            CheckDirectoryUpdates(folder, check);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static NodeStore NewStore(string root)
    {
        var store = new NodeStore();
        store.Add(root, -1, 0, 0, NodeFlags.Directory);
        return store;
    }

    private static ScanResult Result(NodeStore store) => new(store, [], 0, 0, false, TimeSpan.Zero, DateTime.UtcNow);

    private static ViewResult Query(NodeStore store, QueryOptions options, int root = 0) =>
        ViewQuery.Build(store, root, options, CancellationToken.None);

    private static void CheckOrderingAndSearch(string folder, Action<bool, string> check)
    {
        var store = NewStore(folder);
        check(store.StorageBytes <= 4096, "空目录仅分配小型首块");
        for (int i = 1; i <= 2100; i++) store.Add($"z{i:D4}.bin", 0, i + 1, i, NodeFlags.None);
        int tiny = store.Add("a.txt", 0, 1, 3000, NodeFlags.None);
        store.Aggregate();
        foreach (string sort in new[] { "名称 A–Z", "修改时间 ↓" })
        {
            var view = Query(store, new QueryOptions(Sort: sort, MapLimit: 1));
            check(view.Rows.Count == 2000 && view.Rows[0].Id == tiny && view.MatchCount == 2101,
                $"{sort} 在全部结果中选前 2000 项，保留最小文件");
            check(view.Map[0].Name == "z2100.bin" && view.Map.Sum(x => x.Bytes) == store[0].Bytes,
                $"{sort} 不改变树图大小排序及总量");
        }

        var files = NewStore(folder);
        long old = DateTime.UtcNow.AddDays(-190).Ticks, recent = DateTime.UtcNow.AddDays(-1).Ticks;
        const long gib = 1L << 30;
        int downloads = files.Add("Downloads", 0, 0, old, NodeFlags.Directory);
        int cache = files.Add("Cache", downloads, 0, old, NodeFlags.Directory);
        int archive = files.Add("归档 视频", downloads, 0, old, NodeFlags.Directory);
        files.Add("old.MP4", downloads, gib + 1, old, NodeFlags.None);
        files.Add("old-cache.mp4", downloads, gib + 1, old, NodeFlags.None);
        files.Add("old.mp4", cache, gib + 1, old, NodeFlags.None);
        files.Add("recent.mp4", downloads, gib + 1, recent, NodeFlags.None);
        files.Add("edge.mp4", downloads, gib, old, NodeFlags.None);
        files.Add("old.mp4.zip", downloads, gib + 1, old, NodeFlags.None);
        files.Add("elsewhere.mp4", 0, gib + 1, old, NodeFlags.None);
        files.Add("片段 测试.mp4", archive, 100, old, NodeFlags.None);
        files.Aggregate();
        var combined = Query(files, new QueryOptions(Search: "*.mp4 >1GB age:>180d -cache path:Downloads"));
        check(combined.MatchCount == 1 && combined.Rows[0].Name == "old.MP4", "通配符、大小、时间、路径、排除条件可同时生效");
        check(Query(files, new QueryOptions(Search: "path:\"归档 视频\" \"片段 测试\"")).MatchBytes == 100, "带空格的中文路径及文件名搜索");
        check(Query(files, new QueryOptions(Search: "edge.* >=1GiB <1.1GB")).MatchBytes == gib, "大于等于及小数大小边界");
        check(Query(files, new QueryOptions(Search: "age:<2d", Category: "视频")).MatchCount == 1, "时间条件兼容分类筛选");
    }

    private static void CheckGrowth(string folder, Action<bool, string> check)
    {
        var before = NewStore(folder);
        int removed = before.Add("removed.tmp", 0, 2, 0, NodeFlags.None);
        int dir = before.Add("Videos", 0, 0, 0, NodeFlags.Directory);
        before.Add("a.mp4", dir, 100, 0, NodeFlags.None);
        before.Add("b.mp4", dir, 200, 0, NodeFlags.None);
        before.Add("unchanged.bin", 0, 77, 0, NodeFlags.None);
        before.Add("denied", 0, 0, 0, NodeFlags.Directory | NodeFlags.Unreadable);
        before.Add("link", 0, 0, 0, NodeFlags.Directory | NodeFlags.Link);
        before.Aggregate();
        before.RemoveTree(removed);
        var baseline = DiskSnapshot.Capture(Result(before));
        check(baseline.Count == before.Count - 1 && baseline.Growth(before, 0) == 0, "快照跳过已移除项目，原扫描与自身无增长");
        try { DiskSnapshot.Capture(Result(before) with { Cancelled = true }); check(false, "不能保存部分扫描"); }
        catch (InvalidOperationException) { check(true, "拒绝保存部分扫描"); }

        string path = Path.Combine(folder, "baseline.bin");
        baseline.Save(path);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { baseline.Save(path, cancelled.Token); check(false, "取消保存"); }
        catch (OperationCanceledException) { check(true, "取消保存不覆盖已有快照"); }
        var loaded = DiskSnapshot.Load(path);
        check(loaded.MatchesRoot(folder + Path.DirectorySeparatorChar) && loaded.CreatedUtc == baseline.CreatedUtc
            && loaded.Count == baseline.Count, "本地快照往返保留根路径、时间及数量");

        var now = NewStore(folder);
        now.Add("unchanged.bin", 0, 77, 0, NodeFlags.None);
        int current = now.Add("VIDEOS", 0, 0, 0, NodeFlags.Directory);
        int grown = now.Add("A.mp4", current, 150, 0, NodeFlags.None);
        now.Add("b.mp4", current, 5, 0, NodeFlags.None);
        now.Add("added.mov", current, 10, 0, NodeFlags.None);
        int fresh = now.Add("new", 0, 0, 0, NodeFlags.Directory);
        now.Add("new.bin", fresh, 20, 0, NodeFlags.None);
        foreach (string name in new[] { "denied", "link", "new-denied" })
        {
            int unknown = now.Add(name, 0, 0, 0, NodeFlags.Directory);
            now.Add("unknown.bin", unknown, 250, 0, NodeFlags.None);
            if (name == "new-denied") now.MarkUnreadable(unknown);
        }
        now.Aggregate();
        var options = new QueryOptions(Baseline: loaded);
        var growth = Query(now, options);
        check(growth.MatchBytes == 80 && growth.MatchCount == 2 && loaded.Growth(now, 0) == 80,
            "增长按路径累加新增和变大文件，忽略缩小、旧链接及两次扫描中的不可读分支");
        check(growth.Map[0].Id == current && growth.Map[0].Bytes == 60 &&
            growth.Map[0].Children!.Sum(x => x.Bytes) == 60 && growth.Rows[0].CurrentBytes == 165,
            "增长树图保留层级，列表区分增量和当前大小");
        var detail = Query(now, options, current).Map[0].DetailText;
        check(detail is not null && detail.Contains("100 B") && detail.Contains("150 B") && detail.Contains("+50 B"),
            "增长提示包含上次、当前及增量");
        var filtered = Query(now, options with { Search = "*.mp4", MinimumBytes = 140 });
        check(filtered.MatchBytes == 50 && filtered.Rows.Single().Id == grown, "增长筛选按当前文件大小匹配，以增长量显示");
        string report = Path.Combine(folder, "growth.csv");
        ViewQuery.ExportCsv(report, now, filtered.Rows);
        check(File.ReadAllText(report).Contains("增长字节数") && File.ReadAllText(report).Contains("当前字节数"), "增长导出标明两种大小");
        now.UpdateMetadata(grown, "A.mp4", 175, 0);
        now.AdjustAncestors(current, 25, 0, 0);
        check(Query(now, options).MatchBytes == 105, "实时变动使增长缓存失效");
        now.RemoveTree(fresh);
        check(loaded.Growth(now, 0) == 85 && loaded.Growth(now.Compact(), 0) == 85, "删除和压缩后重新匹配增长路径");
        try { Query(NewStore(Path.Combine(folder, "other")), options); check(false, "根路径不符"); }
        catch (ArgumentException) { check(true, "不同根路径不得比较"); }
        var damaged = File.ReadAllBytes(path);
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        try { DiskSnapshot.Load(path); check(false, "校验损坏快照"); }
        catch (InvalidDataException) { check(true, "损坏快照被拒绝"); }
    }

    private static void CheckChanges(string folder, Action<bool, string> check)
    {
        var before = NewStore(folder);
        int area = before.Add("area", 0, 0, 0, NodeFlags.Directory);
        int moved = before.Add("old", area, 0, 0, NodeFlags.Directory);
        before.Add("item.dat", moved, 2, 0, NodeFlags.None);
        before.Add("gone.txt", area, 0, 0, NodeFlags.None);
        before.Add("grow.txt", area, 10, 0, NodeFlags.None);
        before.Add("shrink.txt", area, 20, 0, NodeFlags.None);
        before.Add("old-unreadable", area, 0, 0, NodeFlags.Directory | NodeFlags.Unreadable);
        int hidden = before.Add("now-unreadable", area, 0, 0, NodeFlags.Directory);
        before.Add("secret.txt", hidden, 100, 0, NodeFlags.None);
        int link = before.Add("junction", area, 0, 0, NodeFlags.Directory);
        before.Add("another.txt", link, 80, 0, NodeFlags.None);
        int outside = before.Add("outside", 0, 0, 0, NodeFlags.Directory);
        before.Add("unrelated.txt", outside, 99, 0, NodeFlags.None);
        before.Aggregate();

        var now = NewStore(folder);
        int next = now.Add("area", 0, 0, 0, NodeFlags.Directory);
        int renamed = now.Add("new", next, 0, 0, NodeFlags.Directory);
        now.Add("item.dat", renamed, 2, 0, NodeFlags.None);
        now.Add("empty", next, 0, 0, NodeFlags.None);
        now.Add("grow.txt", next, 17, 0, NodeFlags.None);
        now.Add("shrink.txt", next, 5, 0, NodeFlags.None);
        now.Add("junction", next, 0, 0, NodeFlags.Directory | NodeFlags.Link);
        now.Add("now-unreadable", next, 0, 0, NodeFlags.Directory | NodeFlags.Unreadable);
        int revealed = now.Add("old-unreadable", next, 0, 0, NodeFlags.Directory);
        now.Add("existing.txt", revealed, 200, 0, NodeFlags.None);
        for (int i = 1; i <= 2100; i++) now.Add($"added-{i}", 0, i, 0, NodeFlags.None);
        now.Aggregate();

        var baseline = DiskSnapshot.Capture(Result(before));
        var scoped = baseline.GetChanges(now, next);
        check(scoped.Added.Count == 2 && scoped.Added.Bytes == 2 && scoped.Added.Rows[1].After == 0
            && scoped.Added.Rows[1].Before is null, "变化清单仅统计当前目录内新增文件，含零字节文件");
        check(scoped.Deleted.Count == 2 && scoped.Deleted.Bytes == 2 && scoped.Deleted.Rows[0].After is null &&
            scoped.Deleted.Rows[0].Path == Path.Combine(folder, "area", "old", "item.dat"),
            "变化清单重建旧路径，目录改名按新增与删除，不误报不可读或链接目录");
        check(scoped.Grown.Count == 1 && scoped.Grown.Bytes == 7 && scoped.Shrunk.Count == 1 &&
            scoped.Shrunk.Bytes == 15 && scoped.Shrunk.Rows[0].Before == 20 && scoped.Shrunk.Rows[0].After == 5,
            "变化清单分别汇总变大与缩小的绝对变化量");
        var all = baseline.GetChanges(now, 0);
        check(all.Added.Count == 2102 && all.Added.Bytes == 2100L * 2101 / 2 + 2 && all.Added.Rows.Count == 2000 &&
            all.Added.Rows[0].After == 2100 && all.Added.Rows[^1].After == 101 && all.Deleted.Bytes == 101,
            "变化清单全量统计且仅保留各类变化量最大的 2000 项");
        check(baseline.GetChanges(now, renamed).Deleted.Count == 0, "新增子目录内不显示其他路径的删除");
        using var stopped = new ScanControl();
        stopped.Cancel();
        var partial = new DiskScanner().Scan(folder, stopped);
        check(baseline.GetChanges(partial.Store, 0).Deleted.Count == 0, "未完成扫描不能产生删除记录");
        var inaccessible = NewStore(folder);
        inaccessible.MarkUnreadable(0);
        check(baseline.GetChanges(inaccessible, 0).Deleted.Count == 0, "根目录读取失败时不将整个快照误报为删除");
    }

    private static void CheckDirectoryUpdates(string folder, Action<bool, string> check)
    {
        string root = Directory.CreateDirectory(Path.Combine(folder, "live")).FullName;
        using var control = new ScanControl();
        var store = new DiskScanner().Scan(root, control).Store;
        string child = Directory.CreateDirectory(Path.Combine(root, "child")).FullName;
        Directory.SetLastWriteTimeUtc(child, DateTime.UtcNow.AddDays(-7));
        void Apply(string path) => LiveUpdate.Read(store, new ChangeBatch([new(path, true)], false), control).Apply(store);
        Apply(child);
        int id = store.FindPath(child);
        check(store[id].ModifiedTicks == Directory.GetLastWriteTimeUtc(child).Ticks, "实时导入的目录保留修改时间");
        string file = Path.Combine(child, "demo.bin");
        File.WriteAllText(file, "demo");
        Directory.SetLastWriteTimeUtc(child, DateTime.UtcNow.AddDays(-1));
        Apply(file);
        check(store[id].ModifiedTicks == Directory.GetLastWriteTimeUtc(child).Ticks, "只有文件创建通知时也刷新父目录修改时间");
    }
}
