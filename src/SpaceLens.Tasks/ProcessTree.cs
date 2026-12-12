using SpaceLens.Core;

namespace SpaceLens.Tasks;

public enum ProcessMetric { Memory, Cpu, Growth, Io, Gpu, Dedicated }
public sealed record ProcessNode(int Id, string Name, string Group, ProcessSample? Process, long WorkingSet, double? CpuPercent)
{
    public bool IsGroup => Process is null;
    public string Size => DisplayFormat.Size(WorkingSet);
    public ulong TotalMemory { get; init; }
    public string MemoryText => TotalMemory > 0 ? $"{Size} · {WorkingSet * 100d / TotalMemory:F1}%" : Size;
    public string Cpu => CpuPercent is double cpu ? $"{cpu:F1}%" : "—";
    public string Pid => Process?.Pid.ToString() ?? "";
    public IoRate? Io { get; init; }
    public ProcessGpuSample? Gpu { get; init; }
    public string GpuText => Gpu?.GpuPercent is { } percent ? $"{percent:F1}%" : "—";
    public string DedicatedText => Gpu?.DedicatedBytes is { } bytes ? DisplayFormat.Size(bytes) : "—";
    public MemoryGrowth Growth { get; init; }
    public int NewCount { get; init; }
    public string ReadText => Rate(Io?.Read);
    public string WriteText => Rate(Io?.Write);
    public string GrowthText => Growth.Change is { } value
        ? $"{(value > 0 ? "+" : value < 0 ? "−" : "")}{DisplayFormat.Size(Math.Abs(value))}" + (Growth.NewProcess ? " · 新" : "")
        : Growth.NewProcess ? "新启动" : "—";
    public string Trend => Growth.Trend ?? "";
    public string Detail
    {
        get
        {
            string identity = IsGroup ? Name : $"{Group}\nPID {Pid}";
            string detail = $"{identity}\n内存占用 {MemoryText}\n{(IsGroup ? "已知 " : "")}CPU {Cpu}\n进程 I/O · 读 {ReadText} · 写 {WriteText}";
            if (Gpu != null) detail += $"\nGPU{(IsGroup ? " 组内最高" : " 最忙引擎")} {GpuText} · 已知专用显存 {DedicatedText}";
            if (Growth.Change.HasValue)
                detail += IsGroup ? $"\n正增长合计 {GrowthText}" : $"\n{DisplayFormat.Duration(Growth.Elapsed)} 内变化 {GrowthText}";
            if (Trend.Length != 0) detail += $"\n工作集趋势  {Trend}";
            if (NewCount > 0) detail += $"\n窗口内新启动 {NewCount} 个进程";
            return detail;
        }
    }
    public long Weight(ProcessMetric metric) => metric switch
    {
        ProcessMetric.Cpu => (long)Math.Round((CpuPercent ?? 0) * 10000),
        ProcessMetric.Growth => Math.Max(0, Growth.Change ?? 0),
        ProcessMetric.Io => Io is { } io ? io.Read + io.Write : 0,
        ProcessMetric.Gpu => (long)Math.Round((Gpu?.GpuPercent ?? 0) * 10000),
        ProcessMetric.Dedicated => Gpu?.DedicatedBytes ?? 0,
        _ => WorkingSet
    };
    public string Label(ProcessMetric metric) => metric switch
    {
        ProcessMetric.Cpu => Cpu,
        ProcessMetric.Growth => GrowthText,
        ProcessMetric.Io => Rate(Weight(metric)),
        ProcessMetric.Gpu => GpuText,
        ProcessMetric.Dedicated => DedicatedText,
        _ => MemoryText
    };
    private static string Rate(long? bytes) => bytes is { } n ? DisplayFormat.Size(n) + "/s" : "—";
}
public sealed record ProcessTree(IReadOnlyList<MapItem> Map, IReadOnlyList<ProcessNode> Rows, IReadOnlyDictionary<int, ProcessNode> Nodes);

public sealed class ProcessTreeBuilder
{
    private readonly Dictionary<string, int> groupIds = new(StringComparer.OrdinalIgnoreCase);
    private int nextGroup = int.MaxValue;

    public ProcessTree Build(ProcessSnapshot snapshot, ProcessMetric metric, string search = "", string? group = null,
        int depth = 2, IReadOnlySet<string>? expanded = null, IReadOnlySet<string>? collapsed = null,
        ProcessHistory? history = null, int minutes = 5, GpuSnapshot? gpu = null)
    {
        var nodes = new Dictionary<int, ProcessNode>();
        var rows = new List<ProcessNode>();
        var map = new List<MapItem>();
        var matches = ProcessFilter.Parse(search);
        var allNames = snapshot.Processes.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string missing in groupIds.Keys.Where(name => !allNames.Contains(name)).ToArray()) groupIds.Remove(missing);
        foreach (var program in snapshot.Processes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (group is not null && !program.Key.Equals(group, StringComparison.OrdinalIgnoreCase)) continue;
            var children = program.Where(matches)
                .Select(p => new ProcessNode(p.Pid, $"{p.Name} · {p.Pid}", program.Key, p, p.WorkingSet, p.CpuPercent)
                {
                    TotalMemory = snapshot.Memory?.Total ?? 0, Io = p.Io,
                    Gpu = gpu?.Processes.GetValueOrDefault(p.Pid),
                    Growth = metric == ProcessMetric.Growth && history is not null ? history.Measure(p, minutes) : default
                }).OrderByDescending(SortKey).ThenBy(p => p.Id).ToArray();
            if (children.Length == 0) continue;
            foreach (var child in children) { nodes.Add(child.Id, child); rows.Add(child); }
            if (!groupIds.TryGetValue(program.Key, out int id)) groupIds[program.Key] = id = nextGroup--;
            double? cpu = children.Any(p => p.CpuPercent.HasValue) ? children.Sum(p => p.CpuPercent ?? 0) : null;
            bool knownGrowth = children.Any(p => p.Growth.Change.HasValue);
            var parent = new ProcessNode(id, $"{program.Key} ({children.Length})", program.Key, null, children.Sum(p => p.WorkingSet), cpu)
            {
                TotalMemory = snapshot.Memory?.Total ?? 0,
                Io = children.Any(p => p.Io.HasValue) ? new IoRate(children.Sum(p => p.Io?.Read ?? 0), children.Sum(p => p.Io?.Write ?? 0)) : null,
                Gpu = gpu is null ? null : new(children.Max(p => p.Gpu?.GpuPercent),
                    children.Any(p => p.Gpu?.DedicatedBytes.HasValue == true) ? children.Sum(p => p.Gpu?.DedicatedBytes ?? 0) : null),
                // The group area must equal the area of its positive children. A shrinking
                // sibling cannot hide the process that grew.
                Growth = knownGrowth ? new(children.Sum(p => p.Weight(ProcessMetric.Growth)), children.Max(p => p.Growth.Elapsed),
                    false, children.Length == 1 ? children[0].Trend : "") : default,
                NewCount = children.Count(p => p.Growth.NewProcess)
            };
            nodes.Add(id, parent);
            MapItem Tile(ProcessNode p, IReadOnlyList<MapItem>? nested = null) => new(p.Id, p.Name, p.Weight(metric), p.IsGroup, "进程:" + p.Group, nested,
                p.Label(metric), p.Detail);
            var tiles = children.Where(p => p.Weight(metric) > 0).Select(p => Tile(p)).ToArray();
            if (group is not null) map.AddRange(tiles);
            else if (parent.Weight(metric) > 0) map.Add(Tile(parent,
                collapsed?.Contains(program.Key) != true && (depth > 1 || expanded?.Contains(program.Key) == true) ? tiles : null));
        }
        return new(map.OrderByDescending(p => p.Bytes).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            rows.OrderByDescending(SortKey).ThenBy(p => p.Id).ToArray(), nodes);
        long SortKey(ProcessNode p) => metric == ProcessMetric.Growth ? p.Growth.Change ?? long.MinValue : p.Weight(metric);
    }
}
