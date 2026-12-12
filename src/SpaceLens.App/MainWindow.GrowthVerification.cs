using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class MainWindow
{
    internal async Task VerifyGrowthAsync(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var checks = new List<string>();
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); checks.Add(label); }
        try
        {
            Width = 1160; Height = 730;
            ThemeManager.SetMode(AppThemeMode.Dark);
            await VerifyLiveUiAsync(Check);
            await DiskAnalysisVerification.Run(directory, Check);
            liveEnabled = false;
            string fixture = Path.Combine(directory, "growth-" + Guid.NewGuid().ToString("N"));
            string nested = Directory.CreateDirectory(Path.Combine(fixture, "应用")).FullName;
            string sample = Path.Combine(nested, "Example.exe");
            File.WriteAllBytes(sample, new byte[20000]);
            string snapFile = Path.Combine(directory, "baseline.slspace");
            await StartScanAsync(fixture);
            var initial = baseline;
            Check(initial is not null && !growth, "first complete scan sets an in-memory comparison point");
            Check(await SnapshotAsync(save: snapFile), "save snapshot");
            File.WriteAllBytes(sample, new byte[40000]);
            File.Copy(sample, Path.Combine(nested, "copy.bin"));
            await StartScanAsync(fixture);
            Check(initial == baseline && await SnapshotAsync(load: snapFile), "refresh retains baseline and manual load accepts same root");
            GrowthButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UpdateViewAsync();
            Check(growth && view!.MatchBytes == 60000 && view.Rows.Single().CurrentBytes == 80000 && MapCaption.Text.Contains("起点"),
                "growth combines new and enlarged files while retaining actual sizes");
            SearchBox.Text = "*.exe >30KB"; searchTimer.Stop(); await UpdateViewAsync();
            Check(view!.MatchCount == 1 && view.MatchBytes == 20000 && view.Rows[0].Name == "Example.exe",
                "growth search filters current size, shows change");
            SetTaskMode(true);
            await LocateOnDiskAsync(sample);
            Check(!taskMode && !growth && result!.Store.FullPath(current) == nested && FileList.SelectedItem is Row { Name: "Example.exe" },
                "task to disk reuses scan, navigates, reveals the selected file");
            using (var handle = new FileStream(sample, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var users = await Task.Run(() => FileUsers.Query(sample));
                Check(users.Any(p => p.Pid == Environment.ProcessId && p.IsCurrent()), "Windows identifies the test process using the selected file");
            }
            foreach (bool duplicates in new[] { false, true })
            {
                var analysis = new AnalysisWindow(fixture, duplicates) { Owner = this };
                analysis.Show();
                try
                {
                    for (int n = 0; n < 100 && analysis.Operation is null; n++) await Task.Delay(25);
                    await analysis.Operation!.WaitAsync(TimeSpan.FromSeconds(20));
                    var grid = (DataGrid)analysis.FindName("Results");
                    Check(grid.Items.Count == (duplicates ? 2 : 1), duplicates ? "duplicate window shows two matching files" : "allocation window shows top-level folder");
                    await ((TreemapView)analysis.FindName("Chart")).WaitForRenderAsync();
                    Save(analysis, duplicates ? "duplicates.png" : "allocated.png");
                }
                finally { analysis.Close(); }
            }
            // Fictional, deterministic views for product review. The large files only exist in memory.
            ScanResult Example(bool after)
            {
                var tree = new NodeStore();
                tree.Add(@"D:\示例项目", -1, 0, 0, NodeFlags.Directory);
                (string Dir, string File, int Before, int After)[] files =
                [
                    ("视频素材","片头.mov",48,48), ("项目归档","工程备份.zip",32,32), ("资源库","纹理包.pak",21,22),
                    ("剪辑缓存","预览缓存.bin",5,17), ("文档","排版素材.psd",14,13), ("下载","制作素材.zip",7,12),
                    ("日志","输出记录.log",7,10), ("临时文件","合成临时文件.tmp",7,9)
                ];
                foreach (var f in files)
                {
                    int folder = tree.Add(f.Dir, 0, 0, 0, NodeFlags.Directory);
                    tree.Add(f.File, folder, (long)(after ? f.After : f.Before) << 30, 0, NodeFlags.None);
                }
                tree.Aggregate();
                return new(tree, [], 0, 0, false, TimeSpan.Zero, DateTime.UtcNow);
            }
            StopLive(); SetListVisible(true);
            current = 0; selected = -1; backHistory.Clear(); forwardHistory.Clear();
            BackButton.IsEnabled = ForwardButton.IsEnabled = false;
            mapDepth = 1; DepthText.Text = "1 层"; ResetExpansions();
            result = Example(true);
            baseline = DiskSnapshot.Capture(Example(false));
            var changes = baseline.GetChanges(result.Store, 0);
            Check(changes.Grown.Count == 5 && changes.Shrunk.Count == 1 && changes.Grown.Bytes == 23L << 30, "path comparison separates shrinkage from growth");
            SizeMetric.Text = DisplayFormat.Size(result.Store[0].Bytes);
            FilesMetric.Text = "8"; FoldersMetric.Text = "8 个文件夹";
            StateMetric.Text = "示例数据"; TimeMetric.Text = ""; MemoryText.Text = "";
            noticeTimer.Stop(); StatusText.Visibility = Visibility.Collapsed; StatusMetrics.Visibility = Visibility.Visible;
            await RefreshExample("disk-current.png");
            GrowthButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await RefreshExample("disk-growth.png");
            Check(view!.Rows.Count == 5 && view.Rows[0].Bytes == 12L << 30, "simulated growth view shows highest positive contribution first");
            var detail = new ChangesWindow(result.Store[0].Name, baseline.CreatedUtc, changes) { Owner = this };
            detail.Show();
            try
            {
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                ((Button)((Panel)detail.FindName("Views")).Children[1]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(((DataGrid)detail.FindName("Items")).Items.Count == 5, "change window switches category");
                Save(detail, "changes.png");
            }
            finally { detail.Close(); }
            ThemeManager.SetMode(AppThemeMode.Light);
            Width = 1000;
            await RefreshExample("disk-compact.png");
            ThemeManager.SetMode(AppThemeMode.Dark);
            Width = 1160;
            SetTaskMode(true);
            await TaskView.VerifyGrowthExampleAsync(Check);
            Save(this, "tasks-growth.png");
            ThemeManager.SetMode(AppThemeMode.Light);
            await TaskView.WaitForMapAsync();
            Save(this, "tasks-growth-light.png");
            File.WriteAllLines(Path.Combine(directory, "growth-passed.txt"), checks);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(directory, "growth-failure.txt"), string.Join("\n", checks) + "\n" + ex);
            Environment.ExitCode = 1;
        }
        finally { Close(); }

        async Task RefreshExample(string filename)
        {
            UpdateLayout(); await UpdateViewAsync(); UpdateLayout();
            await Map.WaitForRenderAsync();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Save(this, filename);
        }

        void Save(Window window, string filename)
        {
            window.UpdateLayout();
            var visual = (FrameworkElement)window.Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(directory, filename));
            encoder.Save(output);
        }
    }
}
