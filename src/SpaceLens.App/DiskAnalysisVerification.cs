using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SpaceLens.App;

internal static class DiskAnalysisVerification
{
    internal static async Task Run(string directory, Action<bool, string> check)
    {
        string fixture = Path.Combine(Path.GetFullPath(directory), "disk-analysis-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(fixture, "selected"), sub = Path.Combine(root, "子目录");
        string outside = Path.Combine(fixture, "outside");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(outside);
        try
        {
            byte[] bytes = new byte[96 * 1024];
            new Random(116).NextBytes(bytes);
            string source = Path.Combine(sub, "original.bin"), copy = Path.Combine(root, "copy.bin");
            File.WriteAllBytes(source, bytes);
            HardLink(Path.Combine(sub, "alias.bin"), source);
            File.WriteAllBytes(copy, bytes);
            // Identical beginning, midpoint, end and length. Only the full pass can detect this difference.
            bytes[17000] ^= 1;
            File.WriteAllBytes(Path.Combine(root, "different.bin"), bytes);
            string shared = Path.Combine(root, "shared.bin"), sharedCopy = Path.Combine(sub, "shared-copy.bin");
            File.WriteAllBytes(shared, bytes[..65536]);
            HardLink(Path.Combine(outside, "external-name.bin"), shared);
            File.Copy(shared, sharedCopy);
            string a = Path.Combine(sub, "small-a"), b = Path.Combine(root, "small-b");
            File.WriteAllBytes(a, bytes[..8192]); File.Copy(a, b);
            File.WriteAllBytes(Path.Combine(sub, "zero"), []); File.WriteAllBytes(Path.Combine(root, "empty"), []);
            string sparse = Path.Combine(root, "sparse.bin");
            using (var stream = File.Create(sparse))
            {
                const uint markSparse = 0x000900C4;
                if (!DeviceIoControl(stream.SafeFileHandle, markSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                stream.SetLength(2 * 1024 * 1024);
                stream.WriteByte(1);
            }

            string link = Path.Combine(root, "outside-link");
            Directory.CreateSymbolicLink(link, outside);
            File.CreateSymbolicLink(Path.Combine(root, "file-link"), Path.Combine(outside, "external-name.bin"));
            var allocation = await DiskAnalysis.RunAsync(root, false, null, CancellationToken.None);
            check(allocation.Files == 11 && allocation.HardLinks == 1 && allocation.Skipped == 2 &&
                allocation.Rows.Count == 7 && allocation.Rows.Single(row => row.Path == sub).Files == 5,
                "allocated size aggregates immediate children and skips directory and file links");
            check(allocation.LogicalBytes == 4L * bytes.Length + 2 * 65536 + 2 * 8192 + 2 * 1024 * 1024 &&
                allocation.Rows.Sum(row => row.AllocatedBytes) == allocation.AllocatedBytes &&
                allocation.Rows.Single(row => row.Path == sub).AllocatedBytes ==
                allocation.Rows.Where(row => row.Path == copy || row.Path == shared || row.Path == b).Sum(row => row.AllocatedBytes),
                "hard-link aliases count logically but do not inflate allocated bytes");
            var sparseRow = allocation.Rows.Single(row => row.Path == sparse);
            check(sparseRow.AllocatedBytes < sparseRow.LogicalBytes &&
                sparseRow.AllocatedBytes == GetCompressedFileSizeW(sparse, out _), "sparse allocation agrees with the Windows size-on-disk query");
            var blocked = await DiskAnalysis.RunAsync(link, true, null, CancellationToken.None);
            check(blocked.Files == 0 && blocked.Skipped == 1, "an explicitly selected directory link cannot cross the scan boundary");

            var report = await DiskAnalysis.RunAsync(root, true, null, CancellationToken.None);
            check(report.GroupCount == 3 && report.Rows.Count == 6 && report.Rows.GroupBy(r => r.Group).All(g => g.Count() == 2) &&
                report.Rows.All(r => !r.Path.EndsWith("different.bin") && r.LogicalBytes > 0),
                "full SHA-256 rejects equal samples, ignores empty files and counts a hard-linked file just once");
            check(report.Rows.Count(r => r.Note.Contains("硬链接") && r.ReclaimableBytes == 0) == 2 &&
                report.Rows.Single(r => r.Path == shared).ReclaimableBytes == 0 &&
                report.Rows.Single(r => r.Path == sharedCopy).ReclaimableBytes > 0 &&
                report.ReclaimableBytes == allocation.Rows.Where(r => r.Path == copy || r.Path == shared || r.Path == b).Sum(r => r.AllocatedBytes),
                "estimated savings preserve one copy and exclude files with other links inside or outside the selection");
            using (var locked = File.Open(b, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var partial = await DiskAnalysis.RunAsync(root, true, null, CancellationToken.None);
                check(partial.Skipped > report.Skipped && partial.GroupCount == 2 && partial.Issues.Any(s => s.Contains(b)),
                    "an unreadable file does not stop the remaining duplicate analysis");
            }
            using var stop = new CancellationTokenSource();
            bool cancelled = false;
            try { await DiskAnalysis.RunAsync(root, true, new CancelAtProgress(stop), stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { cancelled = true; }
            check(cancelled && File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(copy)) && File.Exists(shared),
                "progress can cancel analysis without changing fixture contents");
        }
        finally { Directory.Delete(fixture, true); }
    }

    private sealed class CancelAtProgress(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string value) => stop.Cancel();
    }

    private static void HardLink(string path, string existing)
    {
        if (!CreateHardLinkW(path, existing, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputBytes,
        IntPtr output, uint outputBytes, out uint returnedBytes, IntPtr overlapped);
}
