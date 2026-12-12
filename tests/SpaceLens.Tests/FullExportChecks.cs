using SpaceLens.Core;

internal static class FullExportChecks
{
    internal static void Run(Action<bool, string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SpaceLens-export-" + Guid.NewGuid().ToString("N"))).FullName;
        string report = Path.Combine(folder, "完整.csv"), visible = Path.Combine(folder, "列表.csv");
        try
        {
            var store = new NodeStore();
            store.Add(folder, -1, 0, 0, NodeFlags.Directory);
            int inbox = store.Add("My Inbox", 0, 0, 0, NodeFlags.Directory);
            int cache = store.Add("Cache", inbox, 0, 0, NodeFlags.Directory);
            int sub = store.Add("子目录", inbox, 0, 0, NodeFlags.Directory);
            long old = DateTime.UtcNow.AddDays(-15).Ticks;
            store.Add("outside.csv", 0, 2048, old, NodeFlags.None);
            store.Add("ignored.csv", cache, 2048, old, NodeFlags.None);
            store.Add("=formula,表.csv", sub, 2048, old, NodeFlags.None);
            store.Add("@item.csv", inbox, 2048, old, NodeFlags.None);
            store.Add("small.csv", inbox, 32, old, NodeFlags.None);
            store.Add("unrelated.png", sub, 2048, old, NodeFlags.None);
            int gone = store.Add("removed.csv", sub, 2048, old, NodeFlags.None);
            int grown = store.Add("growing.csv", sub, 2048, old, NodeFlags.None);
            for (int i = 0; i < 2200; i++) store.Add($"row-{i:D4}.csv", sub, 2048, old, NodeFlags.None);
            store.Aggregate();
            store.RemoveTree(gone);
            var filter = new QueryOptions(Search: "path:\"My Inbox\" *.csv age:>7d -cache", Category: "文档",
                MinimumBytes: 1024, Sort: "名称 A–Z", Limit: 5, MapLimit: 3);
            var preview = ViewQuery.Build(store, inbox, filter, CancellationToken.None);
            long count = FullExport.Save(report, store, inbox, filter, CancellationToken.None);
            var lines = File.ReadAllLines(report);
            check(count == 2203 && lines.Length == count + 1 && preview.MatchCount == count && preview.Rows.Count == 5,
                "完整导出按当前搜索条件遍历所有结果，不受列表与树图上限约束");
            check(lines.Any(s => s.StartsWith("\"'=formula,表.csv\"")) && lines.Any(s => s.StartsWith("\"'@item.csv\"")) &&
                !lines.Any(s => s.Contains("ignored.csv") || s.Contains("removed.csv") || s.Contains("outside.csv")),
                "完整导出保留中文和 CSV 引号，防止公式执行并排除已删除及范围外项目");

            void CompareWithView(QueryOptions options, long expected)
            {
                var view = ViewQuery.Build(store, inbox, options, CancellationToken.None);
                ViewQuery.ExportCsv(visible, store, view.Rows);
                long exported = FullExport.Save(report, store, inbox, options, CancellationToken.None);
                check(exported == expected && File.ReadLines(report).Order().SequenceEqual(File.ReadLines(visible).Order()),
                    options.Baseline is null ? "普通导出与当前目录视图一致，包含文件夹且不递归" : "完整增长导出与视图的增量及当前大小一致");
            }
            CompareWithView(new(), 4);
            var baseline = DiskSnapshot.Capture(new(store, [], 0, 0, false, TimeSpan.Zero, DateTime.UtcNow));
            store.UpdateMetadata(grown, "growing.csv", 2070, old);
            store.AdjustAncestors(sub, 22, 0, 0);
            CompareWithView(filter with { Baseline = baseline }, 1);
            check(File.ReadAllLines(report)[1].Contains(",22,") && File.ReadAllLines(report)[1].EndsWith(",2070"),
                "增长筛选以当前大小为准，CSV 分开记录增长量和当前值");

            string before = File.ReadAllText(report);
            bool cancelled = false;
            try { FullExport.Save(report, store, inbox, filter, new CancellationToken(true)); }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled && before == File.ReadAllText(report), "取消完整导出不覆盖已有报告");
            bool refused = false;
            using (File.Open(report, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { FullExport.Save(report, store, inbox, filter, CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
            }
            check(refused && File.ReadAllText(report) == before && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
                "目标被占用时，原报告保持不变且临时文件已清理");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
