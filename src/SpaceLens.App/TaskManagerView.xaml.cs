using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SpaceLens.Core;
using SpaceLens.Tasks;

namespace SpaceLens.App;

public partial class TaskManagerView : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly ProcessTreeBuilder builder = new();
    private readonly ProcessHistory history = new();
    private ProcessSampler sampler = new();
    private ProcessSnapshot? snapshot;
    private ProcessTree? tree;
    private bool ready, active, busy, listVisible, updatingRows;
    private int generation, context, depth = 1, selected = -1;
    private string? group;
    private readonly HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<string?> back = new(), forward = new();
    private ProcessMetric Metric => TaskMetric.SelectedIndex switch
    {
        1 => ProcessMetric.Cpu, 2 => ProcessMetric.Growth, 3 => ProcessMetric.Io,
        4 => ProcessMetric.Gpu, 5 => ProcessMetric.Dedicated, _ => ProcessMetric.Memory
    };
    private int GrowthMinutes => GrowthWindow.SelectedIndex switch { 0 => 1, 2 => 30, _ => 5 };
    public event Action<string>? ShowOnDiskRequested;

    public TaskManagerView()
    {
        InitializeComponent();
        ready = true;
        timer.Tick += async (_, _) => await RefreshAsync();
        memoryNoticeTimer.Tick += ClearMemoryNotice;
        holdGuard.Tick += VerifyHeldKey;
        TaskMap.PreviewMouseDown += (_, _) => TaskMap.Focus();
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); context++; Present(); };
        TaskMap.Selected += id =>
        {
            if (tree?.Nodes.GetValueOrDefault(id) is not { } node) return;
            selected = id;
            TaskMap.Select(id);
            TaskList.SelectedItem = node.IsGroup ? null : node;
        };
        TaskMap.Entered += id => { if (tree?.Nodes.GetValueOrDefault(id) is { IsGroup: true } node) Navigate(node.Group); };
        TaskMap.ExpandRequested += (id, detail) =>
        {
            if (tree?.Nodes.GetValueOrDefault(id) is not { IsGroup: true } node) return;
            if (detail == 1) { expanded.Remove(node.Group); collapsed.Add(node.Group); }
            else { collapsed.Remove(node.Group); expanded.Add(node.Group); }
            context++; Present();
        };
        TaskMap.ContextRequested += (id, _) => ShowProcessMenu(id, TaskMap);
        Unloaded += (_, _) => { SetActive(false); memoryNoticeTimer.Stop(); };
    }

    public void SetActive(bool value)
    {
        if (active == value) return;
        active = value; generation++;
        if (!active) ReleaseTaskView();
        timer.Stop(); searchTimer.Stop();
        UpdateGpuSession();
        if (value)
        {
            sampler = new(); // A return to this view starts a fresh CPU measurement interval.
            TaskMap.SetDark(ThemeManager.IsDark);
            timer.Start(); _ = RefreshAsync();
        }
    }
    public void SetDark(bool dark) => TaskMap.SetDark(dark);
    public async Task RefreshAsync()
    {
        if (!active || busy) return;
        int version = generation;
        var source = sampler;
        var gpu = gpuSession;
        busy = true;
        try
        {
            var (next, readings) = await Task.Run(() =>
            {
                var frame = source.Sample();
                return (frame, gpu?.Sample(frame));
            });
            if (!active || version != generation) return;
            snapshot = next;
            gpuData = ReferenceEquals(gpuSession, gpu) ? readings : null;
            history.Record(next);
            Present();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { if (active && version == generation) TaskStatus.Text = "进程读取暂不可用：" + ex.Message; }
        finally { busy = false; }
    }
    private void Present()
    {
        if (!ready || snapshot is null || heldWindow is not null) return;
        var previous = tree?.Nodes.GetValueOrDefault(selected)?.Process;
        tree = builder.Build(snapshot, Metric, TaskSearch.Text.Trim(), group, depth, expanded, collapsed, history, GrowthMinutes, gpuData);
        TaskMap.SetItems(tree.Map, HashCode.Combine(context, Metric, group, depth));
        if (pendingFocus is int focus && tree.Nodes.ContainsKey(focus))
        {
            selected = focus;
            pendingFocus = null;
        }
        var selection = tree.Nodes.GetValueOrDefault(selected);
        if (previous?.Pid == selected && previous.StartTicks != selection?.Process?.StartTicks)
            selection = null;
        selected = selection?.Id ?? -1;
        TaskMap.Select(selected);
        updatingRows = true;
        try
        {
            TaskList.ItemsSource = tree.Rows;
            TaskList.SelectedItem = selection is { IsGroup: false } ? selection : null;
        }
        finally { updatingRows = false; }
        TaskLocation.Text = group is null ? "本机进程" : "本机进程  ›  " + group;
        TaskUp.IsEnabled = group is not null;
        TaskBack.IsEnabled = back.Count > 0; TaskForward.IsEnabled = forward.Count > 0;
        TaskMapCaption.Text = group is null ? "全部程序" : group;
        string memoryStatus = snapshot.Memory is { } memory
            ? $"内存占用 {memory.UsedPercent:F1}%（{DisplayFormat.Size((long)memory.Used)} / {DisplayFormat.Size((long)memory.Total)}）"
            : "内存占用 —";
        TimeSpan coverage = Metric == ProcessMetric.Growth && tree.Rows.Count > 0
            ? tree.Rows.Max(p => p.Growth.Elapsed) : history.Coverage(GrowthMinutes);
        string duration = coverage > TimeSpan.Zero ? DisplayFormat.Duration(coverage) : "等待采样";
        TaskMetricCaption.Text = Metric switch
        {
            ProcessMetric.Cpu => "CPU · 相对占用面积",
            ProcessMetric.Growth => $"工作集正增长 · {duration}",
            ProcessMetric.Io => "进程 I/O · 读取 + 写入",
            ProcessMetric.Gpu => "GPU · 组内最高使用率",
            ProcessMetric.Dedicated => "专用显存 · 已知用量合计",
            _ => memoryStatus
        };
        TaskMetricCaption.ToolTip = Metric switch
        {
            ProcessMetric.Growth => $"近 {GrowthMinutes} 分钟内，最长有效采样跨度为 {duration}。程序方块合计各进程正增长，列表含负值与新启动项。新进程从首次读数开始比较。工作集变化本身不能证明内存泄漏。",
            ProcessMetric.Io => "已知的每秒读写字节数，包括文件、网络和设备。首次采样和读取受限时显示 —。",
            ProcessMetric.Gpu or ProcessMetric.Dedicated => GpuHelp,
            _ => TaskMetricCaption.Text
        };
        TaskEmpty.Visibility = tree.Map.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool hasCpuSample = tree.Rows.Any(p => p.CpuPercent.HasValue);
        TaskEmpty.Text = tree.Rows.Count == 0 ? "没有匹配进程" : Metric switch
        {
            ProcessMetric.Cpu => hasCpuSample ? "本次采样没有 CPU 活动，可按 F8 查看列表" : "正在等待有效 CPU 采样…",
            ProcessMetric.Growth => coverage == TimeSpan.Zero ? "正在记录内存基线，等待下次采样…" : "暂无可比较的正增长，按 F8 查看全部变化",
            ProcessMetric.Io => tree.Rows.Any(p => p.Io.HasValue) ? "本次采样没有读写活动，按 F8 查看列表" : "等待有效的进程 I/O 采样…",
            ProcessMetric.Gpu or ProcessMetric.Dedicated when gpuData is null => "正在读取 GPU 性能计数器…",
            ProcessMetric.Gpu => gpuData?.Status ?? (tree.Rows.Any(p => p.Gpu?.GpuPercent.HasValue == true)
                ? "本次采样没有 GPU 活动，按 F8 查看列表" : "暂无匹配的 GPU 读数，系统或驱动可能不支持"),
            ProcessMetric.Dedicated => gpuData?.Status ?? (tree.Rows.Any(p => p.Gpu?.DedicatedBytes.HasValue == true)
                ? "本次采样没有专用显存占用" : "暂无专用显存读数，系统或驱动可能不支持"),
            _ => "本次采样没有可显示的内存数据"
        };
        int programs = tree.Rows.Select(p => p.Group).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        string cpuStatus = hasCpuSample ? $"已知 CPU {tree.Rows.Sum(p => p.CpuPercent ?? 0):F1}%" : "CPU 等待有效采样";
        string summary = Metric switch
        {
            ProcessMetric.Growth => $"正增长合计 {DisplayFormat.Size(tree.Rows.Sum(p => p.Weight(Metric)))} · 新启动 {tree.Rows.Count(p => p.Growth.NewProcess)} 个 · 最长对比 {duration}",
            ProcessMetric.Io when tree.Rows.Any(p => p.Io.HasValue) =>
                $"已知进程 I/O    读 {DisplayFormat.Size(tree.Rows.Sum(p => p.Io?.Read ?? 0))}/s · 写 {DisplayFormat.Size(tree.Rows.Sum(p => p.Io?.Write ?? 0))}/s",
            ProcessMetric.Io => "进程 I/O 暂无有效读数",
            ProcessMetric.Gpu => gpuData?.Status ?? "GPU 取进程最忙引擎，组内取最高值",
            ProcessMetric.Dedicated => gpuData?.Status ?? (tree.Rows.Any(p => p.Gpu?.DedicatedBytes.HasValue == true)
                ? $"已知专用显存合计 {DisplayFormat.Size(tree.Rows.Sum(p => p.Gpu?.DedicatedBytes ?? 0))}" : "等待专用显存读数"),
            _ => $"{memoryStatus}    {cpuStatus}"
        };
        TaskStatus.Text = $"{tree.Rows.Count} 进程 · {programs} 程序    {summary}";
        if (snapshot.Unavailable > 0) TaskStatus.Text += $"    {snapshot.Unavailable} 项受限 / 已退出";
        TaskStatus.ToolTip = WantsGpu || Metric is ProcessMetric.Growth or ProcessMetric.Io ? TaskMetricCaption.ToolTip :
            "内存占用为整机当前已用内存比例，方块百分比为程序内存占整机总内存的比例。共享内存可能被多个进程重复计入，程序相加不等于整机占用。CPU 为采样区间内占整机算力的比例，— 表示暂时无法读取。";
        UpdateRefreshState();
    }
    private void Navigate(string? target, bool remember = true)
    {
        if (remember && !string.Equals(group, target, StringComparison.OrdinalIgnoreCase)) { back.Push(group); forward.Clear(); }
        group = target; selected = -1; context++; expanded.Clear(); collapsed.Clear(); TaskSearch.Clear(); Present();
    }
    private void BackClick(object sender, RoutedEventArgs e) { if (back.TryPop(out var target)) { forward.Push(group); Navigate(target, false); } }
    private void ForwardClick(object sender, RoutedEventArgs e) { if (forward.TryPop(out var target)) { back.Push(group); Navigate(target, false); } }
    private void RootClick(object sender, RoutedEventArgs e) => Navigate(null);
    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();
    private void LessClick(object sender, RoutedEventArgs e) { depth = 1; expanded.Clear(); collapsed.Clear(); context++; TaskDepth.Text = "1 层"; Present(); }
    private void MoreClick(object sender, RoutedEventArgs e) { depth = 2; expanded.Clear(); collapsed.Clear(); context++; TaskDepth.Text = "2 层"; Present(); }
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (!ready) return; pendingFocus = null; searchTimer.Stop(); searchTimer.Start(); }
    private void MetricChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        bool growth = Metric == ProcessMetric.Growth, io = Metric == ProcessMetric.Io;
        GrowthWindow.Visibility = GrowthColumn.Visibility = TrendColumn.Visibility = growth ? Visibility.Visible : Visibility.Collapsed;
        CpuColumn.Visibility = growth || io || WantsGpu ? Visibility.Collapsed : Visibility.Visible;
        MemoryColumn.Visibility = io || WantsGpu ? Visibility.Collapsed : Visibility.Visible;
        ReadColumn.Visibility = WriteColumn.Visibility = io ? Visibility.Visible : Visibility.Collapsed;
        GpuColumn.Visibility = DedicatedColumn.Visibility = WantsGpu ? Visibility.Visible : Visibility.Collapsed;
        bool startingGpu = active && WantsGpu && gpuSession is null;
        UpdateGpuSession();
        if (listVisible && ReferenceEquals(sender, TaskMetric)) TaskListWidth.Width = new(DefaultListWidth);
        context++;
        Present();
        if (startingGpu) _ = RefreshAsync();
    }
    private double DefaultListWidth => Metric switch { ProcessMetric.Growth => 625, ProcessMetric.Io => 480, _ => 440 };
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingRows || TaskList.SelectedItem is not ProcessNode node) return;
        selected = node.Id;
        TaskMap.Select(selected);
    }
    private void ListRightClick(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source is not null and not DataGridRow) source = VisualTreeHelper.GetParent(source);
        if (source is DataGridRow { Item: ProcessNode node }) { TaskList.SelectedItem = node; ShowProcessMenu(node.Id, TaskList); e.Handled = true; }
    }
    private void ListClick(object sender, RoutedEventArgs e)
    {
        listVisible = !listVisible;
        TaskListWidth.Width = new(listVisible ? DefaultListWidth : 0); TaskListWidth.MinWidth = listVisible ? 330 : 0;
        TaskDividerWidth.Width = new(listVisible ? 6 : 0);
        TaskListPanel.Visibility = TaskDivider.Visibility = listVisible ? Visibility.Visible : Visibility.Collapsed;
    }
    public event Action<FrameworkElement>? SettingsRequested;
    private void SettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke((FrameworkElement)sender);
    public bool HandleShortcut(KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!CanHoldTaskView() || Window.GetWindow(this) is not { IsActive: true } owner)
            {
                ReleaseTaskView();
                return false;
            }
            if (heldWindow is null)
            {
                if (e.IsRepeat) return false;
                HoldTaskView(owner);
            }
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { TaskSearch.Focus(); TaskSearch.SelectAll(); }
        else if (e.Key == Key.F5) _ = RefreshAsync();
        else if (e.Key == Key.F8) ListClick(this, new());
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Left) BackClick(this, new());
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Right) ForwardClick(this, new());
        else if (Keyboard.Modifiers == ModifierKeys.Alt && (e.SystemKey == Key.Up || e.SystemKey == Key.Home)) Navigate(null);
        else return false;
        e.Handled = true; return true;
    }
    private void ShowProcessMenu(int id, FrameworkElement target)
    {
        if (tree?.Nodes.GetValueOrDefault(id) is not { } node) return;
        BuildProcessMenu(node, target).IsOpen = true;
    }
    private ContextMenu BuildProcessMenu(ProcessNode node, FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        // Keep exactly the rows and metric visible when the user opened the menu.
        var displayedMetric = Metric;
        ProcessNode[] members = node.IsGroup
            ? tree!.Rows.Where(p => p.Group.Equals(node.Group, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [node];
        var targets = members.Select(p => p.Process!).ToArray();
        if (node.IsGroup)
        {
            var open = new MenuItem { Header = "查看此程序的进程" }; open.Click += (_, _) => Navigate(node.Group); menu.Items.Add(open);
        }
        else
        {
            var reveal = new MenuItem { Header = "打开文件所在位置" }; reveal.Click += (_, _) => RevealProcess(node); menu.Items.Add(reveal);
        }
        var disk = new MenuItem { Header = "在磁盘图中查看", IsEnabled = targets.Any(p => p.StartTicks > 0) && ShowOnDiskRequested is not null };
        disk.Click += async (_, _) => await ShowProcessOnDiskAsync(targets);
        menu.Items.Add(disk);
        var end = new MenuItem
        {
            Header = node.IsGroup ? $"结束此组进程（{targets.Length}）…" : "结束此进程…",
            IsEnabled = targets.Any(CanRequestEnd),
            ToolTip = "结束前会确认；系统关键进程和当前程序不能结束。"
        };
        end.Click += async (_, _) => await ConfirmEndAsync(members, displayedMetric, node.IsGroup);
        menu.Items.Add(end);
        var copy = new MenuItem { Header = "复制进程信息" };
        copy.Click += (_, _) => { try { Clipboard.SetText(node.Detail); } catch (COMException) { TaskStatus.Text = "剪贴板正忙，请稍后重试。"; } };
        menu.Items.Add(copy); return menu;
    }
    private async Task EndProcessesAsync(ProcessSample[] targets, Func<bool> confirm)
    {
        if (!confirm()) return;
        var outcome = await Task.Run(() => ProcessActions.EndMany(targets));
        await RefreshAsync();
        TaskStatus.Text = outcome.Failures.Count == 0 ? $"已结束 {outcome.Ended} 个进程"
            : $"已结束 {outcome.Ended} 个进程，{outcome.Failures.Count} 个未能结束";
        if (outcome.Failures.Count > 0)
            MessageBox.Show(Window.GetWindow(this), string.Join("\n", outcome.Failures), "部分进程未能结束", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private async void RevealProcess(ProcessNode node)
    {
        if (node.Process is not { } sample) return;
        try
        {
            await Task.Run(() =>
            {
                string path = ProcessActions.ExecutablePath(sample);
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            });
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        { TaskStatus.Text = "操作未完成：" + ex.Message; }
    }
}
