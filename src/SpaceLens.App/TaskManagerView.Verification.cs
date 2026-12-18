using System.IO;
using System.Text.Json;
using System.Windows;
using SpaceLens.Tasks;

namespace SpaceLens.App;

public partial class TaskManagerView
{
    internal double MapHeight => TaskMap.ActualHeight;
    internal bool IsSampling => active && timer.IsEnabled;
    internal Task WaitForMapAsync() => TaskMap.WaitForRenderAsync();
    internal async Task VerifyGrowthExampleAsync(Action<bool, string> check)
    {
        SetActive(false);
        for (int i = 0; i < 100 && busy; i++) await Task.Delay(40);
        if (listVisible) ListClick(this, new());
        Navigate(null);
        searchTimer.Stop();
        LessClick(this, new());
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        (string Name, int Baseline, int Gain)[] programs =
        [
            ("Browser", 1032, 428), ("Browser", 320, 156), ("Code", 712, 305),
            ("Studio", 530, 246), ("Photos", 640, 192), ("Terminal", 118, 96),
            ("Notebook", 232, 115), ("Player", 170, 80), ("Explorer", 340, 64),
            ("CloudDrive", 145, 48), ("Messenger", 292, 38), ("Editor", 148, -26)
        ];
        for (int step = 0; step <= 10; step++)
        {
            var samples = programs.Select((p, index) => new ProcessSample(8000 + index, start.AddMinutes(-15).UtcTicks + index,
                p.Name, (p.Baseline + p.Gain * step / 10) * 1048576L, 14d / (index + 1))
                { Io = new IoRate((index + 1) * 1048576L, (index + 4) * 262144L) }).ToArray();
            snapshot = new(samples, 0, start.AddSeconds(step * 30), new(16UL << 30, 6UL << 30));
            history.Record(snapshot);
        }
        TaskMetric.SelectedIndex = 3;
        Present();
        check(tree!.Map.Count == 11 && tree.Nodes[8000].Detail.Contains("进程 I/O") &&
            tree.Nodes[8000].ReadText.Contains("/s") && tree.Nodes[8000].WriteText.Contains("/s"), "process I/O shows separate byte rates");
        GrowthWindow.SelectedIndex = 1;
        TaskMetric.SelectedIndex = 2;
        Present();
        UpdateLayout();
        await TaskMap.WaitForRenderAsync();
        check(tree.Map.Count == 10 && tree.Map[0].Bytes == 584L * 1048576 && tree.Map[0].Children is null &&
            tree.Nodes[8011].Growth.Change < 0, "growth map groups positive deltas and keeps negative changes in the list");
        check(tree.Nodes[8000].Trend.Length == 10 && tree.Nodes[8000].Growth.Elapsed.TotalMinutes == 5 &&
            TaskMetricCaption.Text.Contains("5 分") && TaskMap.LabelledTileCount > 0, "five minute working set history yields labelled tiles and a trend");
    }

    internal async Task VerifyTasksAsync(string directory, Action<bool, string> check)
    {
        for (int attempt = 0; attempt < 100 && (snapshot is null || busy); attempt++) await Task.Delay(100);
        check(snapshot?.Processes.Any(p => p.Pid == Environment.ProcessId) == true, "live task view includes current process");
        await Task.Delay(300); await RefreshAsync(); await TaskMap.WaitForRenderAsync();
        check(tree is { Map.Count: > 0 } && TaskMap.LabelledTileCount > 0, "actual process samples populate labelled treemap");
        check(depth == 1 && TaskDepth.Text == "1 层" && TaskMap.ExpandedDirectories.Count == 0, "task manager starts at one program layer without expanded processes");
        check(snapshot!.Processes.Any(p => p.CpuPercent.HasValue), "CPU becomes available after second sample");
        check(snapshot.Memory is { Total: > 0 } && TaskMetricCaption.Text.Contains('%') && TaskStatus.Text.Contains("内存占用"), "live memory utilization appears in caption and status");
        File.WriteAllText(Path.Combine(directory, "live-sample-summary.json"), JsonSerializer.Serialize(new { count = snapshot.Processes.Count, snapshot.Unavailable, snapshot.CapturedAt }));
        check(Equals(TaskOptimizeMemory.Content, "内存优化") && TaskOptimizeMemory.TranslatePoint(new Point(), this).X > TaskLocation.TranslatePoint(new Point(), this).X,
            "memory optimization replaces pause at the right of the location bar");
        var completion = new TaskCompletionSource<MemoryOptimizationResult>();
        int optimizationCalls = 0;
        var optimization = OptimizeMemoryAsync(() => { optimizationCalls++; return completion.Task; });
        check(!TaskOptimizeMemory.IsEnabled && Equals(TaskOptimizeMemory.Content, "优化中…") && IsSampling,
            "optimization disables repeated clicks while keeping automatic sampling active");
        await OptimizeMemoryAsync(() => { optimizationCalls++; return completion.Task; });
        check(optimizationCalls == 1, "duplicate optimization is ignored");
        completion.SetResult(new(new(10000000, 2000000), new(10000000, 3000000)));
        await optimization;
        Present();
        check(TaskOptimizeMemory.IsEnabled && TaskRefreshState.Text.Contains("可用内存增加") && IsSampling,
            "optimization success restores button and retains result across refresh");
        await OptimizeMemoryAsync(() => Task.FromException<MemoryOptimizationResult>(new System.ComponentModel.Win32Exception(1223)));
        check(TaskOptimizeMemory.IsEnabled && TaskRefreshState.Text == "已取消内存优化" && IsSampling,
            "cancelled elevation restores button and leaves sampling active");
        await OptimizeMemoryAsync(() => Task.FromException<MemoryOptimizationResult>(new InvalidOperationException("test failure")));
        check(TaskOptimizeMemory.IsEnabled && TaskRefreshState.Text.Contains("test failure") && IsSampling,
            "optimization failure is visible and permits a later retry");
        await OptimizeMemoryAsync(() => Task.FromResult(new MemoryOptimizationResult(new(1000, 800), new(1000, 800))));
        check(TaskOptimizeMemory.IsEnabled && TaskRefreshState.Text.Contains("可用内存无变化") && IsSampling,
            "completed manual optimization reports no change without claiming a skip or fabricated savings");
        check(FormatMemoryResult(new(new(1000, 700), new(1000, 500))).Contains("减少") &&
            FormatMemoryResult(new(null, null)).Contains("暂无法读取"), "decreased and missing memory measurements are not fabricated savings");
        check(memoryNoticeTimer.IsEnabled, "memory notice schedules automatic dismissal");
        ClearMemoryNotice(this, EventArgs.Empty);
        check(!memoryNoticeTimer.IsEnabled && TaskRefreshState.Text.Contains("每 2 秒更新"), "expired memory notice restores live status");
        var visibleTree = tree;
        HoldTaskView(Window.GetWindow(this));
        Present();
        check(IsSampling && ReferenceEquals(visibleTree, tree) && TaskRefreshState.Text.Contains("已锁定"),
            "space hold retains displayed task tree while sampling continues");
        ReleaseTaskView();
        check(!ReferenceEquals(visibleTree, tree) && heldWindow is null && !holdGuard.IsEnabled,
            "space release publishes the latest snapshot and detaches the guard");
        HoldTaskView(Window.GetWindow(this));
        var live = snapshot;
        SetActive(false); // Freeze the fixture through the view lifecycle, not a user pause control.
        check(heldWindow is null && !holdGuard.IsEnabled, "deactivating a task view releases a held layout");
        for (int attempt = 0; attempt < 100 && busy; attempt++) await Task.Delay(50);
        snapshot = new([new(101, 1, "Browser", 8000000, 25), new(102, 2, "Browser", 2000000, 5), new(103, 3, "Editor", 4000000, 0)], 0, DateTimeOffset.Now, new(20000000, 5000000));
        Present(); await TaskMap.WaitForRenderAsync();
        check(TaskMetricCaption.Text.Contains("75.0%") && tree!.Map.Single(p => p.Name.StartsWith("Browser")).ValueText!.Contains("50.0%"), "system and program memory percentages display their respective values");
        MoreClick(this, new()); await TaskMap.WaitForRenderAsync();
        TaskList.SelectedItem = tree!.Nodes[101];
        var other = TaskMap.BoundsFor(102);
        TaskMap.HandlePrimaryClick(new Point(other.X + other.Width / 2, other.Y + other.Height / 2), 1);
        check(selected == 102 && TaskList.SelectedItem is ProcessNode { Id: 102 }, "tile click immediately replaces the previous list selection");
        var original = snapshot;
        snapshot = original with { Processes = [new(101, 1, "Browser", 1000000, 25), new(102, 2, "Browser", 9000000, 5), original.Processes[2]] };
        Present(); await TaskMap.WaitForRenderAsync();
        check(selected == 102 && TaskList.SelectedIndex == 0, "process selection follows changed rank");
        snapshot = original with { Processes = [original.Processes[0], new(102, 4, "Browser", 2000000, 5), original.Processes[2]] };
        Present(); await TaskMap.WaitForRenderAsync();
        check(selected == -1 && TaskList.SelectedItem is null, "a reused PID does not inherit the old selection");
        snapshot = original;
        Present(); await TaskMap.WaitForRenderAsync();
        var initialBrowser = tree!.Nodes.Values.Single(n => n.IsGroup && n.Group == "Browser");
        var header = new Point(TaskMap.BoundsFor(initialBrowser.Id).X + 20, TaskMap.BoundsFor(initialBrowser.Id).Y + 6);
        TaskMap.HandlePrimaryClick(header, 1); await TaskMap.WaitForRenderAsync();
        check(!TaskMap.ExpandedDirectories.Contains(initialBrowser.Id), "program header collapses its process children at two-level depth");
        Present(); await TaskMap.WaitForRenderAsync();
        check(!TaskMap.ExpandedDirectories.Contains(initialBrowser.Id), "program collapse survives snapshot refresh");
        TaskMetric.SelectedIndex = 1; await TaskMap.WaitForRenderAsync();
        check(!TaskMap.ExpandedDirectories.Contains(initialBrowser.Id), "program collapse persists when switching to CPU");
        TaskMetric.SelectedIndex = 0; await TaskMap.WaitForRenderAsync();
        var collapsedBounds = TaskMap.BoundsFor(initialBrowser.Id);
        TaskMap.HandlePrimaryClick(new Point(collapsedBounds.X + collapsedBounds.Width / 2, collapsedBounds.Y + collapsedBounds.Height / 2), 1);
        await TaskMap.WaitForRenderAsync();
        check(TaskMap.ExpandedDirectories.Contains(initialBrowser.Id), "collapsed program tile reopens without changing global depth");
        TaskMap.HandlePrimaryClick(header, 1); await TaskMap.WaitForRenderAsync();
        TaskMap.HandlePrimaryClick(header, 2); await TaskMap.WaitForRenderAsync();
        check(group == "Browser", "double clicking program header still enters original program after collapse");
        RootClick(this, new());
        LessClick(this, new()); await TaskMap.WaitForRenderAsync();
        var browser = tree!.Nodes.Values.Single(n => n.IsGroup && n.Group == "Browser");
        var groupMenu = BuildProcessMenu(browser, TaskMap);
        check(groupMenu.Items.OfType<System.Windows.Controls.MenuItem>().Any(p => Equals(p.Header, "在磁盘图中查看")),
            "task menu links a program to the disk map");
        var choices = new ProcessChoice[] { new(snapshot.Processes[0], @"C:\Mock\Browser.exe", true),
            new(snapshot.Processes[1], @"D:\Mock\Browser.exe", false) };
        var dialog = new TaskProcessDialog(choices, true) { Owner = Window.GetWindow(this) };
        try
        {
            check(!dialog.EndButton.IsEnabled && choices.All(p => !p.Selected), "group end starts with no selected target");
            dialog.SelectAll.IsChecked = true;
            dialog.SelectAll.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            check(choices[0].Selected && !choices[1].Selected && dialog.EndButton.IsEnabled &&
                choices[0].Description.Contains("PID 101") && choices[0].Description.Contains("CPU"),
                "end checklist excludes protected targets and identifies each process without executing");
        }
        finally { dialog.Close(); }
        VerifyMetricChoices(tree.Nodes[101], tree.Nodes[102], check);
        check(groupMenu.Items.OfType<System.Windows.Controls.MenuItem>().Any(p => Equals(p.Header, "结束此组进程（2）…") && p.IsEnabled), "default program tile offers termination of its displayed process group");
        var processMenu = BuildProcessMenu(tree.Nodes[101], TaskMap);
        check(processMenu.Items.OfType<System.Windows.Controls.MenuItem>().Any(p => Equals(p.Header, "结束此进程…") && p.IsEnabled), "individual process retains termination action");
        var priorStatus = TaskStatus.Text;
        bool confirmationAsked = false;
        await EndProcessesAsync([new(101, 1, "Browser", 0, 0)], () => { confirmationAsked = true; return false; });
        check(confirmationAsked && TaskStatus.Text == priorStatus, "cancelled confirmation performs no process action or refresh");
        var bounds = TaskMap.BoundsFor(browser.Id);
        var point = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        TaskMap.HandlePrimaryClick(point, 1); await TaskMap.WaitForRenderAsync();
        check(TaskMap.ExpandedDirectories.Contains(browser.Id), "clicking program expands process children");
        TaskMap.HandlePrimaryClick(point, 2); await TaskMap.WaitForRenderAsync();
        check(group == "Browser" && tree.Rows.Count == 2 && TaskUp.IsEnabled, "double click enters original program despite changed child layout");
        RootClick(this, new()); TaskSearch.Text = "102"; searchTimer.Stop(); Present();
        check(tree.Rows.Single().Id == 102, "task search filters by PID");
        var filteredMenu = BuildProcessMenu(tree.Nodes.Values.Single(n => n.IsGroup), TaskMap);
        check(filteredMenu.Items.OfType<System.Windows.Controls.MenuItem>().Any(p => Equals(p.Header, "结束此组进程（1）…")), "group action only targets processes included in filtered tile");
        check(TaskMetricCaption.Text.Contains("75.0%") && tree.Rows.Single().MemoryText.Contains("10.0%"), "filtered memory view retains whole-machine utilization and denominator");
        TaskSearch.Clear(); searchTimer.Stop(); MoreClick(this, new()); TaskMetric.SelectedIndex = 1; Present();
        await TaskMap.WaitForRenderAsync();
        check(tree.Map.Count == 1 && tree.Map[0].ValueText == "30.0%", "CPU mode renders percentage values rather than bytes");
        ListClick(this, new()); UpdateLayout();
        check(TaskListPanel.IsVisible && TaskList.Items.Count == 3, "optional process list retains zero-CPU processes");
        FocusProcess(102);
        check(tree.Rows.Single().Id == 102 && selected == 102 && TaskList.SelectedItem is ProcessNode { Id: 102 } &&
            Metric == ProcessMetric.Memory, "linked PID selection returns to memory, filters exactly and selects the row");
        TaskSearch.Clear(); searchTimer.Stop();
        TaskMetric.SelectedIndex = 4;
        gpuData = new(new Dictionary<int, ProcessGpuSample> { [101] = new(51, 400), [102] = new(19, 300) }, null);
        Present();
        check(tree.Map.Single().ValueText == "51.0%" && tree.Nodes[103].GpuText == "—" &&
            GpuColumn.Visibility == Visibility.Visible, "GPU groups display the highest member and retain unknown rows");
        TaskMetric.SelectedIndex = 5;
        gpuData = new(new Dictionary<int, ProcessGpuSample> { [101] = new(51, 400), [102] = new(19, 300) }, null);
        Present();
        check(tree.Map.Single().Bytes == 700 && tree.Nodes[103].DedicatedText == "—",
            "dedicated memory groups sum known bytes across members");
        TaskMetric.SelectedIndex = 0;
        check(gpuData is null && gpuSession is null && GpuColumn.Visibility == Visibility.Collapsed,
            "leaving the GPU metrics clears GPU data and extra columns");
        ListClick(this, new());
        check(!TaskListPanel.IsVisible, "list can be hidden to restore full map width");
        TaskMetric.SelectedIndex = 0; snapshot = live; LessClick(this, new()); Present();
        SetActive(true);
        for (int attempt = 0; attempt < 100 && busy; attempt++) await Task.Delay(50);
        check(IsSampling, "returning to active view restarts automatic sampling");
        await Task.Delay(300); await RefreshAsync();
        await TaskMap.WaitForRenderAsync();
    }

    private void VerifyMetricChoices(ProcessNode first, ProcessNode second, Action<bool, string> check)
    {
        var growing = new ProcessChoice(first.Process!, @"C:\Mock\Browser.exe", true);
        var idle = second.Process! with { CpuPercent = 0 };
        var shrinking = new ProcessChoice(idle, @"D:\Mock\Browser.exe", true);
        shrinking.SetReading(second with { CpuPercent = 0, Process = idle }, ProcessMetric.Cpu);
        check(shrinking.Description.Contains("CPU 0") && shrinking.Description.Contains("未计入方块"),
            "zero-weight task is identified in the CPU confirmation");
        shrinking.SetReading(second with { Io = new(45, 12) }, ProcessMetric.Io);
        check(shrinking.Description.Contains("I/O 读 45 B/s · 写 12 B/s") && !shrinking.Description.Contains("未计入方块"),
            "confirmation shows the captured process I/O rates");
        shrinking.SetReading(second with { Gpu = new(35, 1024) }, ProcessMetric.Gpu);
        check(shrinking.Description.Contains("GPU 35") && !shrinking.Description.Contains("未计入方块"),
            "confirmation shows the captured GPU reading");
        shrinking.SetReading(second with { Gpu = new(35, 0) }, ProcessMetric.Dedicated);
        check(shrinking.Description.Contains("专用显存 0 B") && shrinking.Description.Contains("未计入方块"),
            "confirmation identifies missing dedicated memory area");
        growing.SetReading(first with { Growth = new(80, TimeSpan.FromSeconds(8), false, "") }, ProcessMetric.Growth);
        shrinking.SetReading(second with { Growth = new(-20, TimeSpan.FromSeconds(8), false, "") }, ProcessMetric.Growth);
        var mixed = new TaskProcessDialog([growing, shrinking], true, true) { Owner = Window.GetWindow(this) };
        try
        {
            check(!mixed.EndButton.IsEnabled && mixed.SelectGrowing.Visibility == Visibility.Visible &&
                growing.Description.Contains("+80 B") && shrinking.Description.Contains("未计入方块"),
                "mixed growth dialog starts empty and identifies negative growth");
            mixed.SelectAll.IsChecked = true;
            mixed.SelectAll.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            check(growing.Selected && shrinking.Selected, "all eligible members remain selectable");
            mixed.SelectGrowing.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            check(growing.Selected && !shrinking.Selected && mixed.SelectAll.IsChecked == false && mixed.EndButton.IsEnabled,
                "growth-only action replaces previous selections with positive members only");
        }
        finally { mixed.Close(); }
        var one = new TaskProcessDialog([growing], true, true) { Owner = Window.GetWindow(this) };
        try
        {
            check(!growing.Selected && !one.EndButton.IsEnabled && one.SelectGrowing.Visibility == Visibility.Collapsed,
                "a filtered group with only one member still has no default selection");
        }
        finally { one.Close(); }
    }
}
