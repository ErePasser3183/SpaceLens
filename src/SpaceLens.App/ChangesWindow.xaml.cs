using System.IO;
using System.Windows;
using System.Windows.Controls;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class ChangesWindow : Window
{
    public string? SelectedPath { get; private set; }

    public ChangesWindow(string path, DateTime created, DiskChangeReport report)
    {
        InitializeComponent();
        ThemeManager.Attach(this);
        Heading.ToolTip = Heading.Text = $"对比 {created.ToLocalTime():yyyy-MM-dd HH:mm:ss}   ·   {path}";
        (string Title, DiskChangeGroup Group)[] groups = [("新增", report.Added), ("变大", report.Grown), ("缩小", report.Shrunk), ("已删除", report.Deleted)];
        foreach (var (title, group) in groups)
        {
            var button = new Button { Content = $"{title}  {group.Count:N0} 项\n{DisplayFormat.Size(group.Bytes)}", Margin = new Thickness(0, 0, 6, 0) };
            button.Click += (_, _) => ShowGroup(button, group);
            Views.Children.Add(button);
        }
        int first = Math.Max(0, Array.FindIndex(groups, g => g.Group.Count > 0));
        ShowGroup((Button)Views.Children[first], groups[first].Group);

        void ShowGroup(Button current, DiskChangeGroup group)
        {
            foreach (Button button in Views.Children)
            {
                button.SetResourceReference(BackgroundProperty, button == current ? "Accent" : "Surface");
                button.SetResourceReference(ForegroundProperty, button == current ? "AccentText" : "Ink");
            }
            Items.ItemsSource = group.Rows.Select(x => new ChangeEntry(x, Path.GetRelativePath(path, x.Path))).ToArray();
            Note.Text = (group.Count == 0 ? "本类没有变化。 " : group.Count > group.Rows.Count ? "仅列出变化最大的 2,000 项。 " : "")
                + "按完整路径对比，移动或重命名会分别计入已删除和新增。跳过不可读目录。";
        }
    }

    private void OnSelection(object sender, SelectionChangedEventArgs e) =>
        Locate.IsEnabled = Items.SelectedItem is ChangeEntry { Data.After: not null };

    private void LocateClick(object sender, RoutedEventArgs e)
    {
        if (Items.SelectedItem is not ChangeEntry { Data.After: not null } row) return;
        SelectedPath = row.Path;
        Close();
    }

    private sealed record ChangeEntry(DiskChange Data, string Name)
    {
        public string Path => Data.Path;
        public string Before => Data.Before is long n ? DisplayFormat.Size(n) : "—";
        public string After => Data.After is long n ? DisplayFormat.Size(n) : "—";
        public string Change => (Data.After.GetValueOrDefault() >= Data.Before.GetValueOrDefault() ? "+" : "−") +
            DisplayFormat.Size(Math.Abs(Data.After.GetValueOrDefault() - Data.Before.GetValueOrDefault()));
    }
}
