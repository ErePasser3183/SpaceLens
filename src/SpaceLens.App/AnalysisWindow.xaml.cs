using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class MainWindow
{
    private void AnalyzeClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AnalyzeButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "分析当前目录及子目录", IsEnabled = false, FontSize = 12 });
        menu.Items.Add(Option("实际占用与硬链接…", async () => await AnalyzeAsync(false)));
        menu.Items.Add(Option("查找重复文件…", async () => await AnalyzeAsync(true)));
        menu.IsOpen = true;
    }

    private async Task AnalyzeAsync(bool duplicates)
    {
        string? path = result is not null && result.Store.IsActive(current) ? result.Store.FullPath(current) : null;
        if (path is null)
        {
            var pick = new Microsoft.Win32.OpenFolderDialog { Title = "选择要分析的目录" };
            if (pick.ShowDialog(this) != true) return;
            path = pick.FolderName;
        }
        var window = new AnalysisWindow(path, duplicates) { Owner = this };
        window.ShowDialog();
        if (window.SelectedPath is { } selectedPath) await LocateOnDiskAsync(selectedPath);
    }
}

public partial class AnalysisWindow : Window
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly bool duplicates;
    private readonly string root;
    private IReadOnlyList<string> issues = [];
    private bool finished, closed;
    public string? SelectedPath { get; private set; }
    internal Task? Operation { get; private set; }

    public AnalysisWindow(string root, bool duplicates)
    {
        this.root = root;
        this.duplicates = duplicates;
        InitializeComponent();
        ThemeManager.Attach(this);
        Title = duplicates ? "重复文件" : "实际占用与硬链接";
        Location.ToolTip = Location.Text = root;
        Summary.Text = duplicates ? "正在对比文件大小及内容…" : "正在读取文件分配空间…";
        Detail.Text = duplicates ? "只读分析，不会删除文件。相同文件的多个硬链接仅统计一次。" : "逐个检查文件占用，跳过链接和无法访问的文件。";
        Results.Columns[0].Visibility = Results.Columns[5].Visibility = duplicates ? Visibility.Visible : Visibility.Collapsed;
        Results.Columns[4].Visibility = duplicates ? Visibility.Collapsed : Visibility.Visible;
        Chart.SetDark(ThemeManager.IsDark);
        Chart.Selected += id =>
        {
            if (id < 0 || id >= Results.Items.Count) return;
            Results.SelectedIndex = id;
            Results.ScrollIntoView(Results.SelectedItem);
        };
        ContentRendered += (_, _) => Operation ??= RunAsync();
        Closed += (_, _) => { closed = true; if (!finished) cancellation.Cancel(); };
    }

    private async Task RunAsync()
    {
        try
        {
            var progress = new Progress<string>(msg => { if (!closed && !finished) Footnote.Text = msg; });
            var report = await DiskAnalysis.RunAsync(root, duplicates, progress, cancellation.Token);
            if (closed) return;
            Summary.Text = duplicates
                ? $"重复文件 {report.GroupCount:N0} 组    ·    预计可释放 {DisplayFormat.Size(report.ReclaimableBytes)}"
                : $"文件大小 {DisplayFormat.Size(report.LogicalBytes)}    ·    实际占用 {DisplayFormat.Size(report.AllocatedBytes)}";
            Detail.Text = duplicates
                ? "按内容分组，图块面积为各副本的分配空间。请核对用途，系统和程序可能依赖不同位置的副本。"
                : "按一级项目汇总。指向同一文件的硬链接仅计一次分配空间，未包含目录元数据。";
            Footnote.Text = $"{report.Files:N0} 个文件  ·  {report.HardLinks:N0} 个重复链接  ·  跳过 {report.Skipped:N0} 项";
            if (report.Rows.Count >= 2000) Footnote.Text += "  ·  最多显示 2,000 项";
            Footnote.ToolTip = Footnote.Text;
            issues = report.Issues;
            if (issues.Count > 0) Issues.Visibility = Visibility.Visible;
            var rows = report.Rows.Select((r, i) => new Entry(i, r, Path.GetRelativePath(root, r.Path))).ToArray();
            Results.ItemsSource = rows;
            Chart.SetItems(rows.Where(x => x.Item.AllocatedBytes > 0).Select(x =>
                new MapItem(x.Id, duplicates ? $"#{x.Group}  {Path.GetFileName(x.Path)}" : x.Name,
                    x.Item.AllocatedBytes, x.Item.Directory, DisplayFormat.Category(x.Name),
                    DetailText: $"{x.Path}\n占用 {x.Allocated}  ·  文件大小 {x.Logical}")).ToArray());
        }
        catch (OperationCanceledException) { Summary.Text = "已停止分析"; Footnote.Text = ""; }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException or NotSupportedException)
        { Summary.Text = "分析未完成"; Detail.Text = ex.Message; }
        finally
        {
            finished = true;
            Bar.Visibility = Visibility.Collapsed;
            Bar.IsIndeterminate = false;
            Stop.Content = "关闭";
            Stop.IsEnabled = true;
            cancellation.Dispose();
        }
    }

    private void StopClick(object sender, RoutedEventArgs e)
    {
        if (finished) { Close(); return; }
        Stop.IsEnabled = false;
        cancellation.Cancel();
    }
    private void RowSelected(object sender, SelectionChangedEventArgs e)
    {
        Reveal.IsEnabled = Locate.IsEnabled = Results.SelectedItem is Entry;
        if (Results.SelectedItem is Entry entry) Chart.Select(entry.Id);
    }
    private void OpenResult(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) is DataGridRow)
            LocateClick(sender, e);
    }
    private void LocateClick(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Entry entry) return;
        SelectedPath = entry.Path;
        Close();
    }
    private void RevealClick(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not Entry entry) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.Path}\"") { UseShellExecute = true }); }
        catch (Exception ex) when (ex is IOException or Win32Exception) { Footnote.Text = ex.Message; }
    }
    private void IssuesClick(object sender, RoutedEventArgs e)
    {
        var log = new Window { Owner = this, Title = "跳过记录", Width = 720, Height = 440, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new TextBox { Margin = new Thickness(10), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Text = string.Join("\n\n", issues) } };
        ThemeManager.Attach(log);
        log.ShowDialog();
    }

    private sealed record Entry(int Id, DiskAnalysisRow Item, string Name)
    {
        public string Group => Item.Group.ToString();
        public string Path => Item.Path;
        public string Logical => DisplayFormat.Size(Item.LogicalBytes);
        public string Allocated => DisplayFormat.Size(Item.AllocatedBytes);
        public string Count => Item.Files.ToString("N0");
        public string Note => Item.Note;
    }
}
