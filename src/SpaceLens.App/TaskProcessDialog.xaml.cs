using System.ComponentModel;
using System.Windows;
using SpaceLens.Core;
using SpaceLens.Tasks;

namespace SpaceLens.App;

internal sealed class ProcessChoice(ProcessSample sample, string path, bool eligible) : INotifyPropertyChanged
{
    private bool selected;
    public ProcessSample Sample => sample;
    public string Path => path;
    public bool Eligible => eligible;
    public bool PickPath { get; set; }
    private string reading = "";
    public bool IsGrowing { get; private set; }

    public void SetReading(ProcessNode member, ProcessMetric metric)
    {
        IsGrowing = metric == ProcessMetric.Growth && member.Growth.Change > 0;
        reading = metric switch
        {
            ProcessMetric.Growth when member.Growth.Change.HasValue =>
                $"     {DisplayFormat.Duration(member.Growth.Elapsed)} 内变化 {member.GrowthText}",
            ProcessMetric.Growth => $"     内存变化 {member.GrowthText}",
            ProcessMetric.Io => $"     I/O 读 {member.ReadText} · 写 {member.WriteText}",
            ProcessMetric.Gpu => $"     GPU {member.GpuText}",
            ProcessMetric.Dedicated => $"     专用显存 {member.DedicatedText}",
            _ => ""
        };
        if (member.Weight(metric) <= 0) reading += "     · 未计入方块";
    }

    public string Description => $"PID {sample.Pid}     CPU {sample.CpuText}     内存 {DisplayFormat.Size(sample.WorkingSet)}" +
        reading + (Eligible ? "" : "     · 不可操作");
    public bool Selected
    {
        get => selected;
        set
        {
            selected = value && Eligible;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class TaskProcessDialog : Window
{
    private readonly ProcessChoice[] rows;
    internal ProcessSample[] Chosen { get; private set; } = [];

    internal TaskProcessDialog(ProcessChoice[] choices, bool forEnd, bool isGroup = false)
    {
        InitializeComponent();
        ThemeManager.Attach(this);
        rows = choices;
        Title = forEnd ? "结束进程" : "在磁盘图中查看";
        Heading.Text = $"{choices[0].Sample.Name} · {choices.Length} " + (forEnd ? "个进程" : "个程序路径");
        Hint.Text = forEnd ? "请核对文件路径，只结束勾选的进程。未保存的内容可能丢失。"
            : "同名进程来自不同位置，请选择要查看的程序文件。";
        Height = Math.Min(SystemParameters.WorkArea.Height * .85, 218 + 70 * Math.Min(choices.Length, 7));
        foreach (var choice in rows)
        {
            choice.PickPath = !forEnd;
            choice.Selected = forEnd && !isGroup && rows.Length == 1;
        }
        if (forEnd && rows.Length > 1 && rows.Any(row => row.IsGrowing) && rows.Any(row => !row.IsGrowing))
        {
            SelectGrowing.Visibility = Visibility.Visible;
            SelectGrowing.IsEnabled = rows.Any(row => row.IsGrowing && row.Eligible);
        }
        if (!forEnd || rows.Length == 1) SelectAll.Visibility = Visibility.Collapsed;
        if (!forEnd) EndButton.Visibility = Visibility.Collapsed;
        Rows.ItemsSource = rows;
        UpdateSelection();
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void SelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.Selected = SelectAll.IsChecked == true;
        UpdateSelection();
    }
    private void SelectGrowingClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in rows) row.Selected = row.IsGrowing;
        UpdateSelection();
    }
    private void ChoiceClick(object sender, RoutedEventArgs e) => UpdateSelection();
    private void UpdateSelection()
    {
        int count = rows.Count(row => row.Selected && row.Eligible);
        SelectAll.IsEnabled = rows.Any(row => row.Eligible);
        SelectAll.IsChecked = count > 0 && count == rows.Count(row => row.Eligible);
        EndButton.Content = $"结束所选（{count}）";
        EndButton.IsEnabled = count > 0;
    }
    private void EndClick(object sender, RoutedEventArgs e)
    {
        Chosen = rows.Where(row => row.Selected && row.Eligible).Select(row => row.Sample).ToArray();
        if (Chosen.Length > 0) DialogResult = true;
    }
    private void ViewPathClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ProcessChoice { Eligible: true, PickPath: true } choice }) return;
        Chosen = [choice.Sample];
        DialogResult = true;
    }
}
