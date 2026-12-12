using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpaceLens.Tasks;

public sealed record ProcessSample(int Pid, long StartTicks, string Name, long WorkingSet, double? CpuPercent)
{
    public string CpuText => CpuPercent is double cpu ? $"{cpu:F1}%" : "—";
    public IoRate? Io { get; init; }
}
public readonly record struct IoRate(long Read, long Write);
public sealed record ProcessSnapshot(IReadOnlyList<ProcessSample> Processes, int Unavailable, DateTimeOffset CapturedAt, SystemMemory? Memory = null);

// One owner calls Sample sequentially on a worker. No process handles survive a sample.
public sealed class ProcessSampler
{
    private sealed record Reading(long Start, long CpuTicks, long Timestamp, IoCounters? Io);
    private Dictionary<int, Reading> previous = [];

    public ProcessSnapshot Sample()
    {
        var samples = new List<ProcessSample>();
        var next = new Dictionary<int, Reading>();
        int unavailable = 0;
        int processors = MachineProcessorCount();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    int pid = process.Id;
                    if (pid == 0) continue; // Idle time is not CPU consumption by a process.
                    string name = process.ProcessName;
                    long memory = Math.Max(0, process.WorkingSet64), start = 0;
                    double? cpu = null;
                    IoRate? io = null;
                    try
                    {
                        // Use a single limited-query handle for identity, CPU and I/O. I/O includes
                        // network and device transfers, so it must not be labelled disk throughput.
                        using var handle = ProcessQuery.Open(pid);
                        if (handle.IsInvalid || !ProcessQuery.GetProcessTimes(handle, out long created, out _, out long kernel, out long user))
                            unavailable++;
                        else
                        {
                            start = DateTime.FromFileTimeUtc(created).Ticks;
                            long ticks = kernel + user, timestamp = Stopwatch.GetTimestamp();
                            IoCounters? counters = GetProcessIoCounters(handle, out var current) ? current : null;
                            if (previous.TryGetValue(pid, out var before) && before.Start == start)
                            {
                                double seconds = Stopwatch.GetElapsedTime(before.Timestamp, timestamp).TotalSeconds;
                                cpu = CalculateCpu(before.Start, start, before.CpuTicks, ticks, seconds, processors);
                                if (before.Io is { } old && counters is { } now)
                                    io = CalculateIo(old.ReadBytes, old.WriteBytes, now.ReadBytes, now.WriteBytes, seconds);
                            }
                            next[pid] = new(start, ticks, timestamp, counters);
                        }
                    }
                    catch (ArgumentOutOfRangeException) { unavailable++; }
                    samples.Add(new(pid, start, name, memory, cpu) { Io = io });
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { unavailable++; }
            }
        }
        previous = next; // Exited processes and PID reuse cannot inherit an old CPU baseline.
        return new(samples, unavailable, DateTimeOffset.Now, SystemMemory.Read());
    }

    public static double? CalculateCpu(long oldStart, long start, long oldTicks, long ticks, double seconds, int processors)
        => oldStart != start || start == 0 || ticks < oldTicks || seconds <= 0 || processors <= 0
            ? null : Math.Clamp((ticks - oldTicks) / (double)TimeSpan.TicksPerSecond / seconds / processors * 100, 0, 100);

    internal static int MachineProcessorCount()
    {
        // Environment.ProcessorCount can reflect SpaceLens's own affinity or job quota.
        const ushort allProcessorGroups = ushort.MaxValue;
        uint count = GetActiveProcessorCount(allProcessorGroups);
        return count is > 0 and <= int.MaxValue ? (int)count : Environment.ProcessorCount;
    }

    internal static IoRate? CalculateIo(ulong oldRead, ulong oldWrite, ulong read, ulong write, double seconds)
    {
        if (seconds <= 0 || !double.IsFinite(seconds) || read < oldRead || write < oldWrite) return null;
        double readRate = (read - oldRead) / seconds, writeRate = (write - oldWrite) / seconds;
        return readRate + writeRate >= long.MaxValue ? null : new((long)Math.Round(readRate), (long)Math.Round(writeRate));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadCount, WriteCount, OtherCount, ReadBytes, WriteBytes, OtherBytes;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);
}

internal static class ProcessQuery
{
    private const uint QueryLimitedInformation = 0x1000;
    internal static SafeProcessHandle Open(int pid) => OpenProcess(QueryLimitedInformation, false, pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exit, out long kernel, out long user);
}
