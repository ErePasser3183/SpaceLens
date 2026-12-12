using SpaceLens.Tasks;

internal static class GpuChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string adapter = "pid_11_luid_0x00000000_0x0000f1dd_phys_0";
        const string other = "pid_11_luid_0x00000000_0x0000f1de_phys_0";
        const string first = adapter + "_eng_0_engtype_3D";
        var active = new Dictionary<int, long> { [11] = 100, [22] = 110 };
        var empty = new Dictionary<int, long>();
        var warm = ProcessGpuSampler.Aggregate(active, empty, [(first, 20)], [(adapter, 600)]);
        check(warm.Processes[11] == new ProcessGpuSample(null, 600) && warm.Status is not null,
            "GPU 首次采样仅显示已读取的专用显存");

        var sample = ProcessGpuSampler.Aggregate(active, active,
            [(first, 31), (first + "#1", 12), (adapter + "_eng_1_engtype_Copy", 22), (other + "_eng_0_engtype_3D", 37)],
            [(adapter, 600), (other, 100)]);
        check(sample.Processes[11] == new ProcessGpuSample(43, 700) && sample.Status is null,
            "GPU 按物理引擎合并重复实例，取最忙引擎并累计不同适配器专用显存");
        check(!sample.Processes.ContainsKey(22), "GPU 无计数器的进程不补零");

        var invalid = ProcessGpuSampler.Aggregate(active, active,
            [("not-a-counter", 12), (first.Replace("pid_11", "pid_33"), 77), (first, double.NaN), (first, -5)],
            [(adapter, double.PositiveInfinity), (adapter, -7)]);
        check(invalid.Processes.Count == 0 && invalid.Status is not null, "GPU 拒绝无效计数和已退出进程");
        var reused = ProcessGpuSampler.Aggregate(active, new Dictionary<int, long> { [11] = 90 }, [(first, 90)], []);
        check(reused.Processes.Count == 0, "GPU 不继承复用 PID 的引擎基线");
        var zero = ProcessGpuSampler.Aggregate(active, active, [(first, 0)], []);
        check(zero.Processes[11] == new ProcessGpuSample(0, null) && zero.Status is not null,
            "GPU 区分实测零负载和不可用显存");
    }
}
