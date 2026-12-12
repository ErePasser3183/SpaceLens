using System.ComponentModel;
using System.IO;
using System.Windows;
using SpaceLens.Tasks;

namespace SpaceLens.App;

public partial class TaskManagerView
{
    private int? pendingFocus;

    internal void FocusProcess(int pid)
    {
        if (pid <= 0) return;
        Navigate(null);
        TaskMetric.SelectedIndex = 0;
        TaskSearch.Text = $"pid:{pid}";
        searchTimer.Stop();
        if (!listVisible) ListClick(this, new());
        pendingFocus = pid;
        MoreClick(this, new());
        _ = RefreshAsync();
    }

    private static bool CanRequestEnd(ProcessSample sample) =>
        sample.StartTicks > 0 && sample.Pid > 4 && sample.Pid != Environment.ProcessId;

    private static ProcessChoice InspectTarget(ProcessSample target, bool forEnd)
    {
        try
        {
            string path = ProcessActions.ExecutablePath(target);
            bool eligible = forEnd ? ProcessActions.CanEnd(target) : Path.IsPathFullyQualified(path) && File.Exists(path);
            return new(target, path, eligible);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or
            NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return new(target, "进程已退出或路径不可读", false);
        }
    }

    private async Task ConfirmEndAsync(ProcessNode[] targets, ProcessMetric metric, bool isGroup)
    {
        var rows = await Task.Run(() => targets.Select(p =>
        {
            var row = InspectTarget(p.Process!, true);
            row.SetReading(p, metric);
            return row;
        }).ToArray());
        if (!IsVisible || Window.GetWindow(this) is not { } owner) return;
        var dialog = new TaskProcessDialog(rows, true, isGroup) { Owner = owner };
        if (dialog.ShowDialog() == true && dialog.Chosen.Length > 0)
            await EndProcessesAsync(dialog.Chosen, () => true);
    }

    private async Task ShowProcessOnDiskAsync(ProcessSample[] targets)
    {
        var rows = await Task.Run(() => targets.Select(p => InspectTarget(p, false)).ToArray());
        if (!IsVisible || Window.GetWindow(this) is not { } owner) return;
        var choices = rows.Where(row => row.Eligible).DistinctBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (choices.Length == 0) { ShowMissingProcess(owner); return; }
        var selectedProcess = choices[0].Sample;
        if (choices.Length > 1)
        {
            var dialog = new TaskProcessDialog(choices, false) { Owner = owner };
            if (dialog.ShowDialog() != true || dialog.Chosen.Length != 1) return;
            selectedProcess = dialog.Chosen[0];
        }
        var verified = await Task.Run(() => InspectTarget(selectedProcess, false));
        if (!IsVisible) return;
        if (verified.Eligible) ShowOnDiskRequested?.Invoke(verified.Path);
        else ShowMissingProcess(owner);

        static void ShowMissingProcess(Window owner) => MessageBox.Show(owner, "进程已退出或程序文件不可读，请刷新后重试。",
            "在磁盘图中查看", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
