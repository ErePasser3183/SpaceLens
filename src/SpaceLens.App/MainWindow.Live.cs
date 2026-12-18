using System.IO;
using System.Windows;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class MainWindow
{
    private void StartLive(string path)
    {
        if (!liveEnabled || closing || liveChanges is not null) return;
        try { liveChanges = new LiveChanges(path); liveTimer.Start(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        { Notify("实时监控不可用：" + ex.Message); }
    }
    private void StopLive()
    {
        liveTimer.Stop(); liveControl?.Cancel(); liveChanges?.Dispose(); liveChanges = null;
    }
    private async Task UpdateLiveAsync(bool force = false)
    {
        if (closing || starting || scanControl is not null || liveBusy || snapshotBusy || liveChanges is null || result is null) return;
        var monitor = liveChanges; var original = result;
        if (monitor.Failure is { } failure)
        { StopLive(); StateMetric.Text = "实时监控中断"; Notify("实时监控中断，可重新扫描恢复：" + failure); return; }
        var batch = monitor.TakeReady(force);
        if (batch is null) return;
        liveBusy = true;
        using var control = new ScanControl(); liveControl = control;
        bool lowImpact = LowImpactCheck.IsChecked == true;
        try
        {
            if (batch.Rescan) StateMetric.Text = "正在校准";
            var patch = await Task.Run(() => LiveUpdate.Read(original.Store, batch, control, lowImpact), control.Token);
            if (closing || monitor != liveChanges || result != original || control.Token.IsCancellationRequested) return;
            await ApplyDiskChangesAsync(original, patch);
            // Commit the live batch before compacting. Capture navigation again after the
            // await, so cancelling the watcher or browsing during compaction never loses it.
            if (closing || monitor != liveChanges || result?.Store != original.Store || deleting) return;
            var store = original.Store;
            if (store.RemovedCount >= 8192 && store.RemovedCount > store.Count / 4)
            {
                var before = result;
                var compacted = await Task.Run(() => { lock (store.SyncRoot) return store.Compact(); });
                if (closing || monitor != liveChanges || control.Token.IsCancellationRequested || deleting || !ReferenceEquals(result, before)) return;
                await ApplyDiskChangesAsync(before, new LiveUpdate([], [], 0, 0, before with { Store = compacted }));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            if (!closing && monitor == liveChanges)
            {
                StateMetric.Text = "实时更新失败"; Notify("实时更新暂未完成：" + ex.Message);
                // Do not hammer an inaccessible/disconnected root with an endless full-scan retry.
                if (batch.Rescan) StopLive();
            }
        }
        finally { if (liveControl == control) liveControl = null; liveBusy = false; }
    }

    private async Task ApplyDiskChangesAsync(ScanResult original, LiveUpdate patch)
    {
        // Resolve locations rather than reusing IDs after a replacement or subtree import.
        var store = original.Store;
        string here = store.FullPath(current);
        string? selection = store.IsActive(selected) ? store.FullPath(selected) : null;
        string[] back = backHistory.Where(store.IsActive).Select(store.FullPath).ToArray();
        string[] forward = forwardHistory.Where(store.IsActive).Select(store.FullPath).ToArray();
        var expanded = expandedDepths.Where(pair => store.IsActive(pair.Key)).Select(pair => (Path: store.FullPath(pair.Key), pair.Value)).ToArray();
        bool viewPending = viewCancellation is not null;
        viewCancellation?.Cancel(); viewVersion++;
        bool changed;
        if (patch.Replacement is { Cancelled: false } replacement)
        {
            result = replacement;
            changed = true;
        }
        else
        {
            changed = patch.Apply(store);
            result = original with { IssueCount = original.IssueCount + patch.IssueCount, SkippedLinks = store.LinkCount,
                Issues = original.Issues.Concat(patch.Issues).Take(200).ToArray() };
        }
        store = result.Store;
        bool Navigable(int id) => store.IsActive(id) && store[id].IsDirectory && !store[id].Flags.HasFlag(NodeFlags.Link);
        if (expanded.Length > 0 || expandedDepths.Count > 0)
        {
            var restored = new Dictionary<int, DirectoryDetail>();
            foreach (var item in expanded)
            {
                int id = store.FindPath(item.Path);
                if (Navigable(id)) restored[id] = item.Value;
            }
            if (restored.Count != expandedDepths.Count ||
                restored.Any(pair => !expandedDepths.TryGetValue(pair.Key, out var old) || old != pair.Value))
            {
                expandedDepths = restored;
                expansionVersion++;
                RefreshPreviewSettings();
            }
        }
        current = 0;
        while (true)
        {
            int id = store.FindPath(here);
            if (Navigable(id)) { current = id; break; }
            if (Path.GetDirectoryName(here) is not { } parent) break;
            here = parent;
        }
        selected = selection is null ? -1 : store.FindPath(selection);
        Restore(backHistory, back); Restore(forwardHistory, forward);
        BackButton.IsEnabled = backHistory.Count > 0; ForwardButton.IsEnabled = forwardHistory.Count > 0;
        SizeMetric.Text = DisplayFormat.Size(store[0].Bytes); FilesMetric.Text = store[0].Files.ToString("N0");
        FoldersMetric.Text = $"{store[0].Folders:N0} 个文件夹";
        if (liveChanges is not null) StateMetric.Text = result.IssueCount > 0 ? "实时 · 有跳过" : "实时更新";
        IssuesButton.Content = $"{result.IssueCount:N0} 项异常";
        LinkMetric.Text = $"跳过 {store.LinkCount:N0} 个链接 / 重解析点";
        if (changed || viewPending)
        {
            TimeMetric.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
            await UpdateViewAsync();
        }
        void Restore(Stack<int> history, IEnumerable<string> paths)
        {
            history.Clear();
            foreach (string path in paths.Reverse()) { int id = store.FindPath(path); if (Navigable(id)) history.Push(id); }
        }
    }
}
