using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpaceLens.Tasks;

public sealed record ProcessGpuSample(double? GpuPercent, long? DedicatedBytes);
public sealed record GpuSnapshot(IReadOnlyDictionary<int, ProcessGpuSample> Processes, string? Status);

// One background owner per active GPU view. PDH needs two collections to report a rate.
// No query, counter, timer or worker is created until the first explicit sample.
public sealed class ProcessGpuSampler : IDisposable
{
    private const string Unavailable = "当前设备未提供可用的 GPU 计数器";
    private readonly object gate = new();
    private QueryHandle? query;
    private nint engine, memory;
    private bool unavailable, disposed;
    private Dictionary<int, long> previous = [];

    public GpuSnapshot Sample(ProcessSnapshot snapshot)
    {
        lock (gate)
        {
            if (disposed || unavailable || !OperatingSystem.IsWindows()) return Empty();
            try
            {
                if (query is null)
                {
                    if (PdhOpenQuery(null, 0, out query) != 0) return Disable();
                    if (PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", 0, out engine) != 0) engine = 0;
                    if (PdhAddEnglishCounter(query, @"\GPU Process Memory(*)\Dedicated Usage", 0, out memory) != 0) memory = 0;
                    if (engine == 0 && memory == 0) return Disable();
                }
                if (PdhCollectQueryData(query) != 0)
                {
                    previous.Clear();
                    return Empty();
                }
                var starts = new Dictionary<int, long>(snapshot.Processes.Count);
                foreach (var process in snapshot.Processes)
                    if (process.StartTicks > 0) starts[process.Pid] = process.StartTicks;
                var result = Aggregate(starts, previous, Read(engine), Read(memory));
                previous = starts;
                return result;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return Disable();
            }
        }
    }

    private static GpuSnapshot Empty() => new(new Dictionary<int, ProcessGpuSample>(), Unavailable);
    private GpuSnapshot Disable()
    {
        unavailable = true;
        query?.Dispose();
        return Empty();
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            query?.Dispose();
            previous.Clear();
        }
    }

    internal static GpuSnapshot Aggregate(IReadOnlyDictionary<int, long> current, IReadOnlyDictionary<int, long> previous,
        IEnumerable<(string Name, double Value)> engines, IEnumerable<(string Name, double Value)> memory)
    {
        var values = new Dictionary<int, ProcessGpuSample>();
        var totals = new Dictionary<(int Pid, string Engine), double>();
        foreach (var (name, value) in engines)
        {
            if (!double.IsFinite(value) || value < 0 || !TryInstance(name, out int pid, out int adapter) ||
                !current.TryGetValue(pid, out long start) || start <= 0 || previous.GetValueOrDefault(pid) != start) continue;
            // The adapter LUID, physical index and engine number identify an engine.
            // Duplicate instances of that engine contribute to the same utilization.
            int type = name.IndexOf("_engtype_", adapter, StringComparison.OrdinalIgnoreCase);
            if (type < 0 || !name.AsSpan(adapter, type - adapter).Contains("_eng_", StringComparison.OrdinalIgnoreCase)) continue;
            var key = (pid, name[adapter..type]);
            totals[key] = Math.Min(100, totals.GetValueOrDefault(key) + value);
        }

        // Independent engines may run simultaneously. Show the busiest one per process.
        foreach (var ((pid, _), value) in totals)
            if (!values.TryGetValue(pid, out var old) || old.GpuPercent < value)
                values[pid] = new(value, null);

        foreach (var (name, value) in memory)
        {
            if (!double.IsFinite(value) || value < 0 || value >= long.MaxValue || !TryInstance(name, out int pid, out _) ||
                current.GetValueOrDefault(pid) <= 0) continue;
            var old = values.GetValueOrDefault(pid);
            long bytes = (long)value, total = old?.DedicatedBytes ?? 0;
            if (bytes <= long.MaxValue - total) values[pid] = new(old?.GpuPercent, total + bytes);
        }

        bool hasGpu = totals.Count > 0, hasMemory = values.Values.Any(x => x.DedicatedBytes.HasValue);
        string? status = (hasGpu, hasMemory) switch
        {
            (true, true) => null,
            (true, false) => "当前设备未提供专用显存数据",
            _ when previous.Count == 0 => "正在采样 GPU…",
            (false, true) => "当前设备未提供 GPU 利用率",
            _ => Unavailable
        };
        return new(values, status);
    }

    private static bool TryInstance(string name, out int pid, out int adapter)
    {
        pid = 0;
        adapter = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
        return adapter > 4 && name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name.AsSpan(4, adapter - 4), out pid) && pid > 0;
    }

    private static IEnumerable<(string Name, double Value)> Read(nint counter)
    {
        const uint moreData = 0x800007D2, formatDouble = 0x200;
        if (counter == 0) yield break;
        int stride = Marshal.SizeOf<CounterItem>();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            uint size = 0;
            if (PdhGetFormattedCounterArray(counter, formatDouble, ref size, out _, 0) != moreData ||
                size is 0 or > 32 * 1024 * 1024) yield break;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var status = PdhGetFormattedCounterArray(counter, formatDouble, ref size, out uint count, buffer);
                if (status == moreData) continue; // Instances changed between sizing and reading.
                if (status != 0 || count > size / stride) yield break;
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
                    // PDH_CSTATUS_VALID_DATA or PDH_CSTATUS_NEW_DATA
                    if (item.Status <= 1 && Marshal.PtrToStringUni(item.Name) is { } name) yield return (name, item.Value);
                }
                yield break;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public uint Status;
        public double Value;
    }

    private sealed class QueryHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, nuint data, out QueryHandle handle);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(QueryHandle query, string path, nuint data, out nint counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(QueryHandle query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint size, out uint count, nint buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
