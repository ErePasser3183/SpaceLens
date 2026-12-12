using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace SpaceLens.App;

public partial class MainWindow
{
    private async Task LocateOnDiskAsync(string file)
    {
        if (closing) return;
        SetTaskMode(false);
        if (scanControl is not null || starting || deleting || snapshotBusy)
        { Notify("当前操作完成后再定位文件"); return; }

        string? parent = Path.GetDirectoryName(file);
        if (parent is null) return;
        if (result is null || result.Store.FindPath(file) < 0)
        {
            if (result is not null && baseline is not null && !baseline.MatchesRoot(parent) &&
                MessageBox.Show(this, $"扫描以下位置？将替换当前磁盘视图和未保存的对比起点。\n\n{parent}",
                    "在磁盘图中查看", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                return;
            await StartScanAsync(parent);
        }
        if (closing || result is null) return;
        var store = result.Store;
        int id = store.FindPath(file);
        if (id < 0 || !CurrentDisplay) { Notify("未找到对应项目，文件可能已移动或无法读取"); return; }
        SetMetric(false);
        if (store[id].IsDirectory) { Navigate(id); return; }
        Navigate(store[id].Parent);
        searchTimer.Stop();
        await UpdateViewAsync();
        if (closing || !CurrentDisplay || result.Store != store || !store.IsActive(id)) return;
        var match = FileList.Items.OfType<Row>().FirstOrDefault(item => item.Id == id);
        if (match is null)
        {
            SearchBox.Text = store[id].Name;
            searchTimer.Stop();
            await UpdateViewAsync();
            if (closing || !CurrentDisplay || result.Store != store || !store.IsActive(id)) return;
            match = FileList.Items.OfType<Row>().FirstOrDefault(item => item.Id == id);
        }
        SetListVisible(true);
        SelectNode(id);
        if (match is not null)
        {
            FileList.SelectedItem = match;
            FileList.ScrollIntoView(match);
        }
        Notify($"已定位  {file}");
    }

    private void ShowProperties(string path)
    {
        if (!SHObjectProperties(new WindowInteropHelper(this).Handle, 2, path, null))
            Notify("无法显示该项目的属性");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SHObjectProperties(nint owner, uint type, string name, string? page);

    private async Task ShowUsersAsync(string path)
    {
        Notify("正在查询文件占用…");
        try
        {
            var users = await Task.Run(() => FileUsers.Query(path));
            if (closing) return;
            if (users.Count == 0) { Notify("Windows 未报告占用此文件的进程"); return; }
            var menu = new ContextMenu { PlacementTarget = Map, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            menu.Items.Add(new MenuItem { Header = $"转到任务管理器 · {Path.GetFileName(path)}", IsEnabled = false });
            foreach (var user in users)
                menu.Items.Add(Option($"{user.Name.Replace("_", "__")}  ·  PID {user.Pid}", () =>
                {
                    if (!user.IsCurrent()) { Notify("进程已退出或无法验证"); return; }
                    SetTaskMode(true);
                    TaskView.FocusProcess(user.Pid);
                }));
            Notify($"发现 {users.Count} 个相关进程");
            menu.IsOpen = true;
        }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        { Notify("无法查询占用进程：" + ex.Message); }
    }
}

// Read-only Restart Manager session. No shutdown or restart API is imported.
internal static class FileUsers
{
    internal sealed record User(int Pid, long FileTime, string Name)
    {
        internal bool IsCurrent()
        {
            try
            {
                using var process = Process.GetProcessById(Pid);
                return process.StartTime.ToFileTimeUtc() == FileTime;
            }
            catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { return false; }
        }
    }

    internal static List<User> Query(string path)
    {
        int code = RmStartSession(out uint session, 0, new StringBuilder(33));
        if (code != 0) throw new Win32Exception(code);
        try
        {
            code = RmRegisterResources(session, 1, [path], 0, 0, 0, 0);
            if (code != 0) throw new Win32Exception(code);
            ProcessInfo[]? buffer = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint count = (uint)(buffer?.Length ?? 0), reason = 0;
                code = RmGetList(session, out uint needed, ref count, buffer, ref reason);
                if (code == 234) { buffer = new ProcessInfo[needed + 4]; continue; }
                if (code != 0) throw new Win32Exception(code);
                if (buffer is null) return [];
                return buffer.Take((int)count).Select(p => new User(p.Pid, (long)p.Start.dwHighDateTime << 32 | (uint)p.Start.dwLowDateTime,
                    string.IsNullOrWhiteSpace(p.Name) ? "未命名进程" : p.Name)).DistinctBy(p => p.Pid).ToList();
            }
            throw new Win32Exception(code);
        }
        finally { RmEndSession(session); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        public int Pid;
        public System.Runtime.InteropServices.ComTypes.FILETIME Start;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public uint Type, Status, Session, Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] files,
        uint appCount, nint apps, uint serviceCount, nint services);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? processes, ref uint reason);
    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
