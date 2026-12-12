using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SpaceLens.App;

public partial class MainWindow
{
    private void SettingsClick(object sender, RoutedEventArgs e) => OpenSettings((FrameworkElement)sender);

    private void OpenSettings(FrameworkElement target) => BuildSettingsMenu(target).IsOpen = true;

    private ContextMenu BuildSettingsMenu(FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        AddSection("风格");
        AddChoices([(AppStyle.Monochrome, "黑白"), (AppStyle.Blue, "冷蓝"), (AppStyle.Violet, "雾紫")],
            () => ThemeManager.Style, ThemeManager.SetStyle);
        AddSection("主题");
        AddChoices([(AppThemeMode.System, "跟随系统"), (AppThemeMode.Light, "浅色"), (AppThemeMode.Dark, "深色")],
            () => ThemeManager.Mode, ThemeManager.SetMode);
        if (!taskMode) { AddSection("磁盘"); AddDiskSettings(menu); }
        AddSection("更新");
        var updates = ((App)Application.Current).Updates;
        var automatic = new MenuItem { Header = "自动更新", IsCheckable = true, IsChecked = updates?.Automatic ?? true,
            IsEnabled = updates?.Available == true, ToolTip = "每次启动检查；未下载完时保留进度，下次继续；下载完成后关闭程序更新" };
        automatic.Click += async (_, _) =>
        {
            if (updates is null) return;
            try
            {
                updates.SetAutomatic(automatic.IsChecked);
                if (automatic.IsChecked) await updates.CheckAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { automatic.IsChecked = updates.Automatic; ShowText("更新设置", "无法保存设置：" + ex.Message); }
        };
        menu.Items.Add(automatic);
        var check = new MenuItem { Header = "检查更新", StaysOpenOnClick = true, IsEnabled = updates?.Available == true && !updates.Busy,
            ToolTip = "检查并下载新版，关闭程序后生效" };
        check.Click += async (_, _) => { if (updates is not null) await updates.CheckAsync(manual: true); };
        menu.Items.Add(check);
        var state = new MenuItem { Header = updates?.Status ?? "开发验证模式", IsEnabled = false, FontSize = 11 };
        menu.Items.Add(state);
        string appVersion = typeof(App).Assembly.GetName().Version!.ToString(3);
        menu.Items.Add(new MenuItem { Header = "版本 " + (updates?.Available == true ? updates.Version : appVersion), IsEnabled = false, FontSize = 11 });
        if (updates is not null)
        {
            void Refresh() => Dispatcher.InvokeAsync(() => { state.Header = updates.Status; check.IsEnabled = updates.Available && !updates.Busy; });
            updates.Changed += Refresh;
            menu.Closed += (_, _) => updates.Changed -= Refresh;
        }
        AddSection("帮助");
        var help = new MenuItem { Header = "使用说明" };
        help.Click += HelpClick;
        menu.Items.Add(help);
        return menu;

        void AddSection(string title)
        {
            var heading = new MenuItem { Header = title, IsEnabled = false, FontSize = 11, Padding = new Thickness(9, 4, 9, 2) };
            heading.SetResourceReference(ForegroundProperty, "Muted");
            menu.Items.Add(heading);
        }

        void AddChoices<T>((T Value, string Label)[] choices, Func<T> current, Action<T> select) where T : Enum
        {
            var group = new List<(T Value, MenuItem Item)>();
            foreach (var (value, label) in choices)
            {
                var item = new MenuItem { Header = label, IsCheckable = true, StaysOpenOnClick = true, IsChecked = value.Equals(current()) };
                group.Add((value, item));
                item.Click += (_, _) =>
                {
                    try { select(value); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        menu.IsOpen = false;
                        ShowText("外观设置", "无法保存设置：" + ex.Message);
                    }
                    foreach (var (option, entry) in group) entry.IsChecked = option.Equals(current());
                };
                menu.Items.Add(item);
            }
        }
    }
}
