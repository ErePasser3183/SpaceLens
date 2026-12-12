namespace SpaceLens.Tasks;

public readonly record struct MemoryGrowth(long? Change, TimeSpan Elapsed, bool NewProcess, string Trend);

/// <summary>In-memory history owned by the task view. Only accepted snapshots enter the history.</summary>
public sealed class ProcessHistory
{
    private readonly record struct Point(long Time, long Bytes);
    private readonly Dictionary<(int Pid, long Start), List<Point>> history = [];
    private readonly List<long> times = [];
    private long now;

    public void Record(ProcessSnapshot snapshot)
    {
        long timestamp = snapshot.CapturedAt.UtcTicks;
        if (timestamp < now) { history.Clear(); times.Clear(); }
        now = timestamp;
        long cutoff = now - 30 * TimeSpan.TicksPerMinute;
        int expired = FirstAtOrAfter(times, cutoff);
        if (expired > 0) times.RemoveRange(0, expired);
        // Repeated F5 must not accumulate thousands of checkpoints per minute.
        bool append = times.Count == 0 || now - times[^1] >= TimeSpan.TicksPerSecond;
        if (append) times.Add(now);

        var active = new HashSet<(int, long)>();
        foreach (var process in snapshot.Processes)
        {
            if (process.StartTicks <= 0) continue;
            var key = (process.Pid, process.StartTicks);
            active.Add(key);
            if (!history.TryGetValue(key, out var points)) history[key] = points = [];
            int remove = FirstAtOrAfter(points, cutoff);
            if (remove > 0) points.RemoveRange(0, remove);
            if (append || points.Count == 0) points.Add(new(now, process.WorkingSet));
        }
        foreach (var key in history.Keys.Where(k => !active.Contains(k)).ToArray()) history.Remove(key);
    }

    public TimeSpan Coverage(int minutes)
    {
        int first = FirstAtOrAfter(times, now - minutes * TimeSpan.TicksPerMinute);
        return first < times.Count ? TimeSpan.FromTicks(now - times[first]) : TimeSpan.Zero;
    }

    public MemoryGrowth Measure(ProcessSample process, int minutes)
    {
        if (!history.TryGetValue((process.Pid, process.StartTicks), out var points)) return default;
        long cutoff = now - minutes * TimeSpan.TicksPerMinute;
        int first = FirstAtOrAfter(points, cutoff);
        bool fresh = times.Count > 0 && process.StartTicks > Math.Max(times[0], cutoff) && process.StartTicks <= now;
        if (first >= points.Count || points[first].Time == now) return new(null, TimeSpan.Zero, fresh, "");
        var baseline = points[first];
        return new(process.WorkingSet - baseline.Bytes, TimeSpan.FromTicks(now - baseline.Time), fresh,
            Sparkline(points, first, new(now, process.WorkingSet)));
    }

    private static string Sparkline(List<Point> points, int first, Point last)
    {
        const string bars = "▁▂▃▄▅▆▇█";
        int count = Math.Min(10, points.Count - first + (points[^1].Time == last.Time ? 0 : 1));
        Span<long> samples = stackalloc long[count];
        long min = last.Bytes, max = last.Bytes;
        for (int i = 0; i < count - 1; i++)
        {
            long target = points[first].Time + (last.Time - points[first].Time) * i / (count - 1);
            int index = FirstAtOrAfter(points, target);
            samples[i] = index == points.Count ? last.Bytes : points[index].Bytes;
            min = Math.Min(min, samples[i]); max = Math.Max(max, samples[i]);
        }
        samples[^1] = last.Bytes;
        Span<char> text = stackalloc char[count];
        for (int i = 0; i < count; i++)
            text[i] = bars[max == min ? 3 : (int)Math.Round((samples[i] - min) * 7d / (max - min))];
        return new string(text);
    }

    private static int FirstAtOrAfter(List<Point> points, long tick)
    {
        int left = 0, right = points.Count;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (points[middle].Time < tick) left = middle + 1;
            else right = middle;
        }
        return left;
    }

    private static int FirstAtOrAfter(List<long> times, long tick)
    {
        int index = times.BinarySearch(tick);
        return index < 0 ? ~index : index;
    }
}
