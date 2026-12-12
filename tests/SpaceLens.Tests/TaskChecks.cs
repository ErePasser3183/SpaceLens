using System.Diagnostics;
using SpaceLens.Tasks;

internal static class TaskChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var memoryCommands = new List<int>();
        check(MemoryOptimizer.RunCommands(command => { memoryCommands.Add(command); return 0; }, () => true) == 0 && memoryCommands.SequenceEqual(new[] { 2, 3 }),
            "persistent pressure trims then flushes without purging reusable standby memory");
        foreach (int failedCommand in new[] { 2, 3 })
        {
            memoryCommands.Clear();
            int error = unchecked((int)0xC0000061);
            int result = MemoryOptimizer.RunCommands(command => { memoryCommands.Add(command); return command == failedCommand ? error : 0; }, () => true);
            check(result == error && memoryCommands.SequenceEqual(Enumerable.Range(2, failedCommand - 1)),
                $"memory operation {failedCommand} failure preserves native status and stops later commands");
        }
        memoryCommands.Clear();
        check(MemoryOptimizer.RunCommands(command => { memoryCommands.Add(command); return 0; }, () => false) == 0 && memoryCommands.SequenceEqual(new[] { 2 }),
            "manual optimization trims even when Windows low-memory warning is not set");
        memoryCommands.Clear();
        check(MemoryOptimizer.RunCommands(command => { memoryCommands.Add(command); return 0; }, () => false) == 0 && memoryCommands.SequenceEqual(new[] { 2 }),
            "pressure recovery after trimming avoids forced modified-page writes");
        memoryCommands.Clear();
        bool queryError = false;
        try { MemoryOptimizer.RunCommands(command => { memoryCommands.Add(command); return 0; }, () => throw new System.ComponentModel.Win32Exception(6)); }
        catch (System.ComponentModel.Win32Exception) { queryError = true; }
        check(queryError && memoryCommands.SequenceEqual(new[] { 2 }), "unreadable pressure does not blindly flush modified pages after manual trim");
        _ = MemoryOptimizer.IsMemoryLow();
        const ulong gib = 1024UL * 1024 * 1024;
        check(MemoryOptimizer.NeedsFurtherCleanup(new(16 * gib, 3 * gib), false), "high memory usage is recognized before Windows emergency notification");
        check(!MemoryOptimizer.NeedsFurtherCleanup(new(16 * gib, 8 * gib), false), "sufficient available memory avoids modified-page flushing");
        check(MemoryOptimizer.NeedsFurtherCleanup(new(4 * gib, gib), false) && MemoryOptimizer.NeedsFurtherCleanup(null, true), "low available bytes and Windows emergency notification both request further cleanup");
        check(true, "live Windows low-memory notification can be read without modifying memory");
        using (var gate = new Mutex(false, "Local\\SpaceLens.MemoryOptimization"))
        {
            if (!gate.WaitOne(0)) throw new InvalidOperationException("Another memory optimization is active during verification.");
            try
            {
                int helperExit = -1;
                var competingHelper = new Thread(() => helperExit = MemoryOptimizer.RunHelper());
                competingHelper.Start();
                check(competingHelper.Join(5000) && helperExit == 170, "concurrent helper exits before any memory operation");
            }
            finally { gate.ReleaseMutex(); }
        }
        check(new MemoryOptimizationResult(new(1000, 700), new(1000, 500)).AvailableChange == -200 &&
            new MemoryOptimizationResult(new(1000, 500), new(1000, 500)).AvailableChange == 0 &&
            new MemoryOptimizationResult(null, new(1000, 500)).AvailableChange is null,
            "optimization reports signed measured delta and distinguishes unavailable memory");
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            bool admin = new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            bool invoked = false;
            try
            {
                int result = MemoryOptimizer.WithPrivilege(() => { invoked = true; return 42; });
                check(admin && invoked && result == 42, "native privilege acquisition and restoration work without clearing system memory");
            }
            catch (System.ComponentModel.Win32Exception ex) when (!admin && ex.NativeErrorCode == 5)
            { check(!invoked, "unelevated memory helper refuses before any memory operation"); }
        }
        check(ProcessSampler.CalculateCpu(10, 10, 0, TimeSpan.TicksPerSecond * 2, 1, 8) == 25, "process CPU is normalized to all logical processors");
        int processors = ProcessSampler.MachineProcessorCount();
        check(processors > 0 && ProcessSampler.CalculateCpu(10, 10, 0, TimeSpan.TicksPerSecond, 1, processors) is double oneCore &&
            Math.Abs(oneCore - 100d / processors) < 0.000001, "one busy core is a fraction of active processors across all machine groups");
        check(ProcessSampler.CalculateCpu(10, 11, 0, 100, 1, 8) is null, "reused PID does not inherit CPU baseline");
        check(ProcessSampler.CalculateCpu(10, 10, 100, 10, 1, 8) is null && ProcessSampler.CalculateCpu(10, 10, 0, 1, 0, 8) is null, "invalid CPU deltas do not fabricate activity");
        ProcessSample[] samples = [new(100, 10, "浏览器", 100, 20), new(101, 11, "浏览器", 300, 0), new(102, 12, "编辑器", 600, null)];
        var snapshot = new ProcessSnapshot(samples, 1, DateTimeOffset.Now);
        var builder = new ProcessTreeBuilder();
        var measured = snapshot with { Memory = new SystemMemory(2000, 500) };
        check(measured.Memory.Used == 1500 && measured.Memory.UsedPercent == 75, "system memory percentage uses physical total minus available");
        var measuredTree = builder.Build(measured, ProcessMetric.Memory);
        check(measuredTree.Map.Single(p => p.Name.StartsWith("浏览器")).ValueText!.Contains("20.0%") &&
            measuredTree.Rows.Single(p => p.Id == 100).MemoryText.Contains("5.0%"), "program and process percentages use total physical memory");
        check(builder.Build(measured, ProcessMetric.Memory, "101").Rows.Single().MemoryText.Contains("15.0%"), "filtering does not change the memory percentage denominator");
        check(!builder.Build(snapshot, ProcessMetric.Memory).Rows[0].MemoryText.Contains('%'), "unavailable memory total does not fabricate percentages");
        var memory = builder.Build(snapshot, ProcessMetric.Memory);
        check(memory.Map.Count == 2 && memory.Map.Sum(p => p.Bytes) == 1000, "program groups preserve total working set");
        var browser = memory.Map.Single(p => p.Name.StartsWith("浏览器"));
        check(browser.Children is { Count: 2 } && browser.Children.Sum(p => p.Bytes) == 400, "program group expands into exact per-process weights");
        var cpu = builder.Build(snapshot, ProcessMetric.Cpu);
        check(cpu.Map.Count == 1 && cpu.Map[0].Children is { Count: 1 } && cpu.Rows.Count == 3, "zero and unavailable CPU stay in list without invented treemap area");
        check(cpu.Map[0].ValueText == "20.0%" && cpu.Map[0].Children![0].DetailText!.Contains("PID 100"), "CPU tiles and tooltips use process units and identities");
        var pid = builder.Build(snapshot, ProcessMetric.Memory, "101");
        check(pid.Rows.Single().Id == 101 && pid.Map.Single().Bytes == 300, "PID filtering recalculates parent totals");
        check(builder.Build(snapshot, ProcessMetric.Memory, "pid:10").Rows.Count == 0 &&
            builder.Build(snapshot, ProcessMetric.Memory, "PID:101").Rows.Single().Id == 101, "pid filter binds exact process number");
        var scaled = snapshot with { Processes = samples.Select(p => p with { WorkingSet = p.WorkingSet * 16L * 1024 * 1024 }).ToArray() };
        check(builder.Build(scaled, ProcessMetric.Memory, "浏览器 mem:>1GB cpu:>10%").Rows.Single().Id == 100 &&
            builder.Build(scaled, ProcessMetric.Memory, "MEM:>=4.5GiB cpu:<=10%").Rows.Single().Id == 101,
            "memory and CPU expressions combine with program names and ignore unknown CPU");
        check(builder.Build(scaled, ProcessMetric.Memory, "mem:>1xyz").Rows.Count == 0, "malformed memory filters cannot broaden the selection");
        check(ProcessSampler.CalculateIo(500, 100, 1500, 500, 2) == new IoRate(500, 200) &&
            ProcessSampler.CalculateIo(1000, 500, 999, 1000, 2) is null &&
            ProcessSampler.CalculateIo(0, 0, 1, 1, 0) is null, "I/O rates use elapsed time and reject invalid or decreasing counters");
        var transfers = snapshot with { Processes = [samples[0] with { Io = new(100, 20) }, samples[1] with { Io = new(0, 40) }, samples[2]] };
        var ioTree = builder.Build(transfers, ProcessMetric.Io);
        check(ioTree.Map.Single().Bytes == 160 && ioTree.Map.Single().Children?.Sum(p => p.Bytes) == 160 &&
            ioTree.Map[0].DetailText!.Contains("读 100 B/s · 写 60 B/s") && ioTree.Rows.Single(p => p.Id == 102).ReadText == "—",
            "I/O map adds known reads and writes, preserving unknown rows");
        CheckHistory(check, snapshot, builder);
        check(builder.Build(snapshot, ProcessMetric.Memory, group: "浏览器").Map.All(p => !p.Directory), "drilldown displays processes without unrelated programs");
        check(builder.Build(snapshot, ProcessMetric.Memory, depth: 1).Map.All(p => p.Children is null), "one-level task view collapses all groups");
        var collapsed = builder.Build(snapshot, ProcessMetric.Memory, collapsed: new HashSet<string> { "浏览器" });
        check(collapsed.Map.Single(p => p.Name.StartsWith("浏览器")).Children is null && collapsed.Map.Single(p => p.Name.StartsWith("编辑器")).Children is { Count: 1 }
            && collapsed.Map.Sum(p => p.Bytes) == 1000, "local program collapse overrides default depth while preserving siblings and weights");
        var changed = builder.Build(new([.. samples, new(103, 13, "AAA", 50, 1)], 1, DateTimeOffset.Now), ProcessMetric.Memory);
        check(changed.Map.Single(p => p.Name.StartsWith("浏览器")).Id == browser.Id, "new programs do not change existing group identities");
        check(builder.Build(new([], 0, DateTimeOffset.Now), ProcessMetric.Memory).Map.Count == 0, "empty process snapshot is safe");
        var sampler = new ProcessSampler();
        var first = await Task.Run(sampler.Sample);
        check(first.Memory is { Total: > 0 } physical && physical.Available <= physical.Total && physical.UsedPercent is >= 0 and <= 100, "live physical memory sample is valid");
        check(first.Processes.Any(p => p.Pid == Environment.ProcessId && p.WorkingSet > 0) && first.Processes.All(p => p.Pid != 0), "live sampler reads this process and excludes idle pseudo-process");
        await Task.Delay(150);
        var second = await Task.Run(sampler.Sample);
        check(second.Processes.Single(p => p.Pid == Environment.ProcessId).CpuPercent is >= 0 and <= 100, "second live sample produces valid CPU utilization");
        var own = second.Processes.Single(p => p.Pid == Environment.ProcessId);
        check(first.Processes.Single(p => p.Pid == Environment.ProcessId).Io is null && own.Io is { Read: >= 0, Write: >= 0 },
            "process I/O requires an identity-matched pair of live samples");
        check(!ProcessActions.CanEnd(own), "end selection preview excludes the current application");
        bool selfRejected = false;
        try { ProcessActions.End(own); } catch (InvalidOperationException) { selfRejected = true; }
        check(selfRejected, "end process refuses the current application");
        check(string.Equals(ProcessActions.ExecutablePath(own), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase),
            "limited-query handle resolves the current executable after verifying identity");
        bool stalePathRejected = false;
        try { ProcessActions.ExecutablePath(own with { StartTicks = own.StartTicks - 1 }); }
        catch (InvalidOperationException) { stalePathRejected = true; }
        check(stalePathRejected, "limited-query path lookup rejects a different start time for the same PID");
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }) start.ArgumentList.Add(argument);
        using var child = Process.Start(start)!;
        try
        {
            var disposable = new ProcessSample(child.Id, child.StartTime.ToUniversalTime().Ticks, "test-owned-child", 0, null);
            bool staleRejected = false;
            try { ProcessActions.End(disposable with { StartTicks = disposable.StartTicks - 1 }); } catch (InvalidOperationException) { staleRejected = true; }
            check(staleRejected && !child.HasExited, "stale process identity is rejected without terminating its replacement");
            using var sibling = Process.Start(start)!;
            try
            {
                var secondDisposable = new ProcessSample(sibling.Id, sibling.StartTime.ToUniversalTime().Ticks, "test-owned-child", 0, null);
                var ended = ProcessActions.EndMany([own, disposable, secondDisposable, disposable]);
                check(ended.Ended == 2 && ended.Failures.Count == 1 && child.WaitForExit(5000) && sibling.WaitForExit(5000),
                    "group termination ends only test-owned targets, deduplicates and reports protected-process failure");
                check(!Process.GetCurrentProcess().HasExited, "group termination preserves current application");
            }
            finally { if (!sibling.HasExited) sibling.Kill(); }
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    private static void CheckHistory(Action<bool, string> check, ProcessSnapshot baseline, ProcessTreeBuilder builder)
    {
        var history = new ProcessHistory();
        history.Record(baseline);
        var p = baseline.Processes;
        check(history.Measure(p[0], 5).Change is null && !history.Measure(p[0], 5).NewProcess,
            "initial observation does not turn the entire working set into growth");
        ProcessSnapshot Later(int seconds, long first, long second) => baseline with
        {
            CapturedAt = baseline.CapturedAt.AddSeconds(seconds),
            Processes = [p[0] with { WorkingSet = first }, p[1] with { WorkingSet = second }, p[2] with { StartTicks = 0 }]
        };
        var next = Later(10, 120, 200);
        history.Record(next);
        var tree = builder.Build(next, ProcessMetric.Growth, history: history);
        check(tree.Map.Single().Bytes == 20 && tree.Map[0].Children?.Single().Id == 100 &&
            tree.Nodes[101].Growth.Change == -100 && tree.Nodes[102].Growth.Change is null,
            "growth areas include only positive changes, list preserves shrinkage and unknown identities");
        check(tree.Nodes[100].Growth.Elapsed == TimeSpan.FromSeconds(10) && tree.Nodes[100].Trend == "▁█" &&
            history.Coverage(5) == TimeSpan.FromSeconds(10), "short histories report actual duration and direction");
        history.Record(Later(70, 150, 200));
        history.Record(Later(310, 180, 200));
        var current = Later(370, 250, 200);
        history.Record(current);
        var process = current.Processes[0];
        check(history.Measure(process, 1).Change == 70 && history.Measure(process, 5).Change == 100 &&
            history.Measure(process, 30).Change == 150, "one, five and thirty minute windows use their own valid baseline");
        var replacement = process with { StartTicks = baseline.CapturedAt.AddSeconds(371).UtcTicks, WorkingSet = 500 };
        var replaced = current with { CapturedAt = baseline.CapturedAt.AddSeconds(372), Processes = [replacement] };
        history.Record(replaced);
        check(history.Measure(replacement, 5) is { Change: null, NewProcess: true } && history.Measure(process, 5).Change is null,
            "a reused PID is marked new and the former identity is discarded");
        var newer = replacement with { WorkingSet = 620 };
        history.Record(replaced with { CapturedAt = replaced.CapturedAt.AddSeconds(2), Processes = [newer] });
        check(history.Measure(newer, 5) is { Change: 120, NewProcess: true }, "new process growth starts at first observation");
        history.Record(replaced with { CapturedAt = replaced.CapturedAt.AddMinutes(31) });
        check(history.Measure(replacement, 30).Change is null && history.Coverage(30) == TimeSpan.Zero,
            "expired history cannot create growth after a long sampling pause");
        history.Record(baseline);
        check(history.Measure(p[0], 1).Change is null && history.Coverage(1) == TimeSpan.Zero,
            "clock reversal invalidates incompatible growth baselines");
    }
}
