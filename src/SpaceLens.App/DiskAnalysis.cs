using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace SpaceLens.App;

internal sealed record DiskAnalysisRow(string Path, bool Directory, long LogicalBytes, long AllocatedBytes,
    long ReclaimableBytes, long Files, int Group, string Note);

internal sealed record DiskAnalysisResult(long LogicalBytes, long AllocatedBytes, long ReclaimableBytes,
    long Files, long HardLinks, long Skipped, long GroupCount, IReadOnlyList<DiskAnalysisRow> Rows, IReadOnlyList<string> Issues);

internal static partial class DiskAnalysis
{
    private const int RowLimit = 2000, SampleBytes = 4096;
    private static readonly EnumerationOptions Options = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    internal static Task<DiskAnalysisResult> RunAsync(string root, bool duplicates, IProgress<string>? progress, CancellationToken token)
        => Task.Run(() => new Analysis(duplicates, progress, token).Run(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))), token);

    private readonly record struct Candidate(string Parent, string Name, FileStat Stat)
    {
        public string Path => System.IO.Path.Combine(Parent, Name);
    }

    private sealed class Totals
    {
        public long Files, Logical, Allocated, Aliases;
    }

    private sealed class Analysis(bool duplicates, IProgress<string>? progress, CancellationToken token)
    {
        private readonly List<string> issues = [];
        private readonly HashSet<FileIdentity> links = [];
        private readonly PriorityQueue<DiskAnalysisRow, long> largest = new();
        private readonly PriorityQueue<List<int>, (long Savings, long Length)> groups = new();
        private readonly List<Candidate> candidates = [];
        private readonly byte[] buffer = new byte[128 * 1024];
        private long skipped, files, logical, allocated, aliases, savings, groupCount, nextReport, hashed;

        public DiskAnalysisResult Run(string root)
        {
            Report("正在读取文件分配信息", true);
            Enumerate(root, first =>
            {
                bool isDirectory = first is DirectoryInfo;
                var totals = new Totals();
                if (!isDirectory) AddFile(root, first, totals);
                else
                {
                    var pending = new Stack<string>();
                    pending.Push(first.FullName);
                    while (pending.TryPop(out string? directory))
                    {
                        token.ThrowIfCancellationRequested();
                        Enumerate(directory, child =>
                        {
                            if (child is DirectoryInfo) pending.Push(child.FullName);
                            else AddFile(directory, child, totals);
                        });
                    }
                }
                if (duplicates || largest.Count == RowLimit && totals.Allocated <= largest.Peek().AllocatedBytes) return;
                var row = new DiskAnalysisRow(first.FullName, isDirectory, totals.Logical, totals.Allocated, 0,
                    totals.Files, 0, totals.Aliases > 0 ? $"已去重 {totals.Aliases:N0} 个硬链接" : "");
                if (largest.Count == RowLimit) largest.Dequeue();
                largest.Enqueue(row, row.AllocatedBytes);
            });
            token.ThrowIfCancellationRequested();
            var rows = duplicates ? FindDuplicates() : largest.UnorderedItems.Select(item => item.Element)
                .OrderByDescending(row => row.AllocatedBytes).ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ToList();
            token.ThrowIfCancellationRequested();
            return new(logical, allocated, savings, files, aliases, skipped, groupCount, rows, issues);
        }

        private void Enumerate(string directory, Action<FileSystemInfo> visit)
        {
            try
            {
                CheckDirectoryChain(directory);
                using var guard = Open(directory, directory: true);
                ReadBasic(guard);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options))
                {
                    token.ThrowIfCancellationRequested();
                    Report("正在读取文件分配信息");
                    try { CheckLocal(entry.Attributes); visit(entry); }
                    catch (Exception ex) when (LocalError(ex)) { Skip(entry.FullName, ex); }
                }
            }
            catch (Exception ex) when (LocalError(ex)) { Skip(directory, ex); }
        }

        private void AddFile(string parent, FileSystemInfo entry, Totals totals)
        {
            using var handle = Open(entry.FullName);
            var stat = ReadStat(handle, duplicates);
            files++; totals.Files++;
            logical += stat.Length; totals.Logical += stat.Length;
            // Charge the first encountered path only. Single-link files need no identity table.
            if (stat.Links > 1 && !links.Add(stat.Identity))
            {
                aliases++; totals.Aliases++;
                return;
            }
            allocated += stat.Allocated; totals.Allocated += stat.Allocated;
            // Share each parent string between siblings. Do not retain FileInfo objects or file contents.
            if (duplicates && stat.Length > 0) candidates.Add(new(parent, entry.Name, stat));
        }

        private List<DiskAnalysisRow> FindDuplicates()
        {
            Report("正在按文件大小分组", true);
            candidates.Sort(static (a, b) => b.Stat.Length.CompareTo(a.Stat.Length));
            for (int first = 0, end; first < candidates.Count; first = end)
            {
                token.ThrowIfCancellationRequested();
                long length = candidates[first].Stat.Length;
                end = first + 1;
                while (end < candidates.Count && candidates[end].Stat.Length == length) end++;
                if (end == first + 1) continue;
                // Only one size bucket needs its hash table at a time. Small files
                // already receive a complete SHA-256 in a single pass.
                bool sample = length > 3 * SampleBytes;
                foreach (var match in Matches(Enumerable.Range(first, end - first), sample))
                {
                    if (!sample) RememberGroup(match);
                    else foreach (var confirmed in Matches(match, false)) RememberGroup(confirmed);
                }
            }
            var rows = new List<DiskAnalysisRow>();
            int number = 0;
            foreach (var group in groups.UnorderedItems.OrderByDescending(item => item.Priority))
            {
                token.ThrowIfCancellationRequested();
                if (rows.Count + 2 > RowLimit) break;
                number++;
                foreach (int index in group.Element)
                {
                    if (rows.Count == RowLimit) break;
                    var file = candidates[index];
                    bool shared = file.Stat.Links > 1, keep = index == group.Element[0] || shared;
                    rows.Add(new(file.Path, false, file.Stat.Length, file.Stat.Allocated,
                        keep ? 0 : file.Stat.Allocated, 1, number,
                        shared ? $"保留 · {file.Stat.Links:N0} 个硬链接" : keep ? "建议保留" : "内容相同"));
                }
            }
            return rows;
        }

        private IEnumerable<List<int>> Matches(IEnumerable<int> indices, bool sample)
        {
            var byHash = new Dictionary<(Guid, Guid), List<int>>();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (int index in indices)
            {
                token.ThrowIfCancellationRequested();
                var file = candidates[index];
                string path = file.Path;
                try
                {
                    CheckDirectoryChain(file.Parent);
                    using var handle = Open(path, content: true);
                    // A path may have been replaced, modified, linked or virtualized
                    // while the size pass was running. Do not read an unverified identity.
                    if (ReadStat(handle, true) != file.Stat) throw new IOException("文件已变化");
                    if (sample)
                    {
                        Append(handle, hash, 0, SampleBytes, true);
                        Append(handle, hash, (file.Stat.Length - SampleBytes) / 2, SampleBytes, true);
                        Append(handle, hash, file.Stat.Length - SampleBytes, SampleBytes, true);
                    }
                    else Append(handle, hash, 0, file.Stat.Length, false);
                    if (ReadStat(handle, true) != file.Stat) throw new IOException("读取期间文件已变化");
                    byte[] bytes = hash.GetHashAndReset();
                    var key = (new Guid(bytes.AsSpan(0, 16)), new Guid(bytes.AsSpan(16, 16)));
                    if (!byHash.TryGetValue(key, out var found)) byHash.Add(key, found = []);
                    found.Add(index);
                    hashed++;
                }
                catch (Exception ex) when (LocalError(ex))
                {
                    hash.GetHashAndReset();
                    Skip(path, ex);
                }
            }
            return byHash.Values.Where(group => group.Count > 1);
        }

        private void Append(SafeFileHandle handle, IncrementalHash hash, long offset, long remaining, bool sample)
        {
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                Report(sample ? "正在抽样" : "正在核对 SHA-256");
                int read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)), offset);
                if (read == 0) throw new EndOfStreamException("文件读取不完整");
                hash.AppendData(buffer, 0, read);
                offset += read;
                remaining -= read;
            }
        }

        private void RememberGroup(List<int> group)
        {
            // Never predict savings from a file with other links, including links
            // outside this root. Otherwise retain the least expensive physical copy.
            int keep = 0;
            long total = 0;
            for (int i = 0; i < group.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var stat = candidates[group[i]].Stat;
                var current = candidates[group[keep]].Stat;
                if (stat.Links == 1) total += stat.Allocated;
                if (current.Links == 1 && (stat.Links > 1 || stat.Allocated < current.Allocated)) keep = i;
            }
            var retained = candidates[group[keep]].Stat;
            if (retained.Links == 1) total -= retained.Allocated;
            (group[0], group[keep]) = (group[keep], group[0]);
            savings += total;
            groupCount++;
            groups.Enqueue(group.Count > RowLimit ? group.GetRange(0, RowLimit) : group, (total, retained.Length));
            if (groups.Count > RowLimit / 2) groups.Dequeue();
        }

        private static bool LocalError(Exception ex) => ex is IOException or UnauthorizedAccessException or
            Win32Exception or System.Security.SecurityException or NotSupportedException or ArgumentException;

        private void Skip(string path, Exception ex)
        {
            skipped++;
            if (issues.Count < 100) issues.Add($"{path} · {ex.Message}");
        }

        private void Report(string phase, bool force = false)
        {
            if (progress is null || !force && Environment.TickCount64 < nextReport) return;
            nextReport = Environment.TickCount64 + 200;
            progress.Report($"{phase} · {files:N0} 个文件 · 核对 {hashed:N0} 次 · 跳过 {skipped:N0} 项");
            token.ThrowIfCancellationRequested();
        }
    }
}
