using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class MainWindow
{
    private DiskSnapshot? baseline;
    private bool growth, snapshotBusy;
    private NodeStore? displayedStore;
    private readonly CancellationTokenSource lifetime = new();
    private bool CurrentDisplay => result is not null && ReferenceEquals(result.Store, displayedStore);
    private bool CanCapture => !snapshotBusy && !starting && scanControl is null && result is { Cancelled: false };
    private const string SnapshotFilter = "SpaceLens 磁盘快照|*.slspace";

    private void SetMetric(bool useGrowth)
    {
        growth = useGrowth;
        foreach (var button in new[] { GrowthButton, CurrentSizeButton })
        {
            bool active = (button == GrowthButton) == growth;
            button.SetResourceReference(BackgroundProperty, active ? "Selected" : "WindowBg");
            button.SetResourceReference(ForegroundProperty, active ? "SelectedInk" : "Muted");
        }
    }

    private async void CurrentSizeClick(object sender, RoutedEventArgs e)
    {
        if (!growth) return;
        SetMetric(false);
        await UpdateViewAsync();
    }

    private async void GrowthClick(object sender, RoutedEventArgs e)
    {
        if (!CanCapture) { Notify("完整扫描一个目录后即可查看增长"); return; }
        if (baseline is null && !await SnapshotAsync()) return;
        SetMetric(true);
        await UpdateViewAsync();
    }

    private static MenuItem Option(string title, Action run, bool enabled = true)
    {
        var entry = new MenuItem { Header = title, IsEnabled = enabled };
        entry.Click += (_, _) => run();
        return entry;
    }

    private void SnapshotClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SnapshotButton, Placement = PlacementMode.Bottom };
        string status = baseline is null ? "完整扫描后自动记录起点" : $"对比起点  {baseline.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        menu.Items.Add(new MenuItem { Header = status, IsEnabled = false, FontSize = 12 });
        menu.Items.Add(Option("查看文件变化…", async () => await ShowChangesAsync(), CanCapture && baseline is not null));
        menu.Items.Add(new Separator());
        menu.Items.Add(Option("将当前结果设为起点", async () =>
        {
            if (!await SnapshotAsync()) return;
            Notify("已更新对比起点");
            if (growth) await UpdateViewAsync();
        }, CanCapture));
        menu.Items.Add(Option("保存当前快照…", async () =>
        {
            var dialog = new SaveFileDialog { Filter = SnapshotFilter, FileName = $"SpaceLens-{DateTime.Now:yyyyMMdd-HHmmss}.slspace", DefaultExt = ".slspace" };
            if (dialog.ShowDialog(this) == true && await SnapshotAsync(save: dialog.FileName)) Notify("已保存快照");
        }, CanCapture));
        menu.Items.Add(Option("载入快照并对比…", async () =>
        {
            var dialog = new OpenFileDialog { Filter = SnapshotFilter, Title = "选择同一磁盘或目录的快照" };
            if (dialog.ShowDialog(this) != true || !await SnapshotAsync(load: dialog.FileName)) return;
            SetMetric(true);
            await UpdateViewAsync();
        }, CanCapture));
        menu.IsOpen = true;
    }

    private async Task ShowChangesAsync()
    {
        if (!CanCapture || result is not { } scan || baseline is not { } snap) return;
        if (liveBusy || deleting) { Notify("正在应用变化，请稍后重试"); return; }
        int folder = current;
        if (!scan.Store.IsActive(folder) || !scan.Store[folder].IsDirectory) { Notify("目录已发生变化，请重新选择"); return; }
        string here = scan.Store.FullPath(folder);
        var token = lifetime.Token;
        DiskChangeReport changes;
        snapshotBusy = true;
        try
        {
            changes = await Task.Run(() => snap.GetChanges(scan.Store, folder, token), token);
        }
        catch (OperationCanceledException) { return; }
        catch (ArgumentException ex) { Notify("无法比较：" + ex.Message); return; }
        finally { snapshotBusy = false; }
        if (closing || scan.Store != result?.Store || folder != current) return;
        var window = new ChangesWindow(here, snap.CreatedUtc, changes) { Owner = this };
        window.ShowDialog();
        if (window.SelectedPath is { } path) await LocateOnDiskAsync(path);
    }

    private CancellationTokenSource? exportControl;

    private async Task ExportAllAsync()
    {
        if (!CurrentDisplay || result is null || exportControl is not null || viewCancellation is not null || liveBusy || deleting || snapshotBusy)
        { Notify("正在整理文件，请稍后重试"); return; }
        var dialog = new SaveFileDialog { Title = "导出所有匹配项（按遍历顺序）", Filter = "CSV 报告|*.csv", FileName = $"SpaceLens-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (dialog.ShowDialog(this) != true || !CurrentDisplay || result is null || liveBusy || deleting || snapshotBusy) return;
        var store = result.Store;
        int root = current;
        var options = Options();
        using var control = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        exportControl = control;
        snapshotBusy = true;
        ExportButton.Content = "取消导出";
        try
        {
            long count = await Task.Run(() => FullExport.Save(dialog.FileName, store, root, options, control.Token), control.Token);
            Notify($"已导出全部 {count:N0} 项到 {dialog.FileName}");
        }
        catch (OperationCanceledException) { Notify("已取消导出"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Notify("导出失败：" + ex.Message); }
        finally { snapshotBusy = false; exportControl = null; ExportButton.Content = "导出"; }
    }

    // Initial scans haven't started applying watcher batches yet. During manual capture, keep
    // accepting notifications but leave the store unchanged until the snapshot has been copied.
    private async Task<bool> SnapshotAsync(string? save = null, string? load = null, bool initial = false)
    {
        if (result is not { Cancelled: false } scan || snapshotBusy || closing) return false;
        if (!initial && (!CanCapture || deleting || liveBusy)) { Notify("正在整理文件变化，请稍后重试"); return false; }
        var token = initial ? scanControl!.Token : lifetime.Token;
        snapshotBusy = true;
        try
        {
            if (!initial) Notify(load is not null ? "正在载入快照…" : "正在创建快照…");
            var next = await Task.Run(() =>
            {
                var snap = load is null ? DiskSnapshot.Capture(scan, token) : DiskSnapshot.Load(load, token);
                if (save is not null) snap.Save(save, token);
                return snap;
            }, token);
            if (closing || !ReferenceEquals(scan.Store, result?.Store)) return false;
            if (!next.MatchesRoot(scan.Store[0].Name)) { Notify("快照与当前扫描目录不一致，请先扫描快照对应的目录"); return false; }
            if (save is null) baseline = next;
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException or OverflowException)
        { Notify("快照操作未完成：" + ex.Message); return false; }
        finally { snapshotBusy = false; }
    }

    private string? DescribeFile(MapItem tile)
    {
        if (!CurrentDisplay || displayedStore is not { } store || !store.IsActive(tile.Id)) return null;
        var node = store[tile.Id];
        var label = tile.DetailText ?? $"{tile.Name}\n{DisplayFormat.Size(node.Bytes)}";
        if (node.IsDirectory) label += $"  ·  {node.Files:N0} 个文件  ·  {node.Folders:N0} 个文件夹";
        if (node.Parent >= 0 && store[node.Parent].Bytes > 0)
            label += $"\n占上一级 {node.Bytes / (double)store[node.Parent].Bytes:P1}";
        if (node.ModifiedTicks > 0) label += $"\n修改于 {new DateTime(node.ModifiedTicks, DateTimeKind.Utc).ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        return label + "\n" + store.FullPath(tile.Id);
    }

    private void ShowMetricCaption(NodeStore store, ViewResult next)
    {
        string here = store.FullPath(current);
        if (!PathBox.IsKeyboardFocusWithin) PathBox.Text = here;
        FileList.Columns[1].Header = growth ? "增长量" : "大小";
        string total = DisplayFormat.Size(next.MatchBytes);
        MapRootName.Text = growth
            ? $"{here}  ·  增长合计 +{total}"
            : $"{here}  ·  {DisplayFormat.Size(store[current].Bytes)}";
        MapCaption.Text = growth && baseline is not null
            ? $"起点 {baseline.CreatedUtc.ToLocalTime():MM-dd HH:mm:ss}  ·  仅增长项"
            : next.Filtered ? "筛选结果" : "";
        MapCaption.ToolTip = growth ? "同路径文件的正增长之和。新路径按新增计算，减少量不抵扣，跳过不可读项目。" : null;
        ListCaption.Text = next.MatchCount > next.Rows.Count
            ? $"{next.MatchCount:N0} 项 · 前 {next.Rows.Count:N0} 项"
            : $"{next.MatchCount:N0} 项 · {(growth ? "+" : "")}{total}";
        EmptyHeading.Text = growth ? "暂无增长" : next.MatchCount > 0 ? "零字节项目" : "无结果";
        EmptyText.Text = growth ? "文件新增或变大后会在这里显示，也可以载入较早的快照" : "";
    }
}
