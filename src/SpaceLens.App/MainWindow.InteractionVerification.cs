using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SpaceLens.Core;

namespace SpaceLens.App;

public partial class MainWindow
{
    private async Task VerifyLiveSelectionAsync(Action<bool, string> check)
    {
        // Use the window's loaded control so WPF can keep its tooltip open across dispatcher turns.
        var map = Map;
        map.Describe = null;
        map.Width = 600;
        map.Height = 300;
        UpdateLayout();
        MapItem[] Tiles(long bytes) => [new(1, "A", bytes, false, "其他"), new(2, "B", 400, false, "其他")];
        // Inspect the actual overlay before yielding to the dispatcher as well as after the frame arrives.
        var overlay = (DrawingVisual)VisualTreeHelper.GetChild(map, 1);
        bool Outlined(int id, double thickness = 2)
        {
            var outlines = overlay.Drawing?.Children.OfType<GeometryDrawing>().Where(x => x.Pen?.Thickness == thickness).ToArray() ?? [];
            return outlines.Length == 1 && outlines[0].Geometry.Bounds == map.BoundsFor(id);
        }
        map.SetItems(Tiles(800), 42);
        await map.WaitForRenderAsync();
        map.Select(1);
        map.Select(2);
        check(Outlined(2), "the second click replaces the first outline");
        var before = map.BoundsFor(2);
        map.SetItems(Tiles(600), 42);
        map.Select(2);
        check(Outlined(2), "live redraw keeps the latest selection on the still-visible frame");
        await map.WaitForRenderAsync();
        check(before != map.BoundsFor(2) && Outlined(2), "selection moves together with the new tile");
        map.SetItems(Tiles(500), 42);
        map.Select(1);
        check(Outlined(1), "selection can change while the next frame is being drawn");
        await map.WaitForRenderAsync();
        check(Outlined(1), "completed frame cannot restore an earlier selection");
        bool steady = true;
        for (int i = 0; i < 20; i++)
        {
            map.SetItems(Tiles(i % 2 == 0 ? 700 : 500), 42);
            steady &= Outlined(1);
            if (i % 4 == 3) await map.WaitForRenderAsync();
            steady &= Outlined(1);
        }
        check(steady, "rapid live updates keep exactly one outline aligned with the visible tile");
        map.Select(-1);
        map.UpdateHover(new Point(300, 150));
        map.ShowHoverTip();
        check(Outlined(1, 1) && map.HoverState.Open, "hover starts at the current pointer");
        var oldContent = map.HoverState.Content;
        map.SetItems(Tiles(550), 42);
        await map.WaitForRenderAsync();
        check(Outlined(1, 1), "same hover target keeps its outline");
        check(map.HoverState.Open, "same hover target keeps the tooltip open");
        check(!Equals(oldContent, map.HoverState.Content), "same hover target refreshes its content");
        map.SetItems(Tiles(200), 42);
        await map.WaitForRenderAsync();
        check(Outlined(2, 1) && !map.HoverState.Open, "stationary pointer follows changed layout without keeping an old tooltip");
        map.Select(2);
        map.SetItems(Tiles(650), 42);
        map.SetItems(Tiles(800), 43);
        await map.WaitForRenderAsync();
        check(overlay.Drawing is null or { Children.Count: 0 }, "another view does not inherit outlines for reused IDs");
        map.Select(1);
        map.SetItems([], 43);
        check(overlay.Drawing is null or { Children.Count: 0 } && !map.HoverState.Open, "clearing the map immediately removes all outlines");
        await map.WaitForRenderAsync();
    }

    internal async Task VerifyInteractionsAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var checks = new List<string>();
        void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks.Add(message); }
        try
        {
            var store = new NodeStore(); store.Add(@"D:\InteractionFixture", -1, 0, 0, NodeFlags.Directory);
            int a = store.Add("应用程序", 0, 0, 0, NodeFlags.Directory);
            int b = store.Add("资料", 0, 0, 0, NodeFlags.Directory);
            foreach (int parent in new[] { a, b })
                for (int branch = 0; branch < 5; branch++)
                {
                    int inner = store.Add("项目-" + branch, parent, 0, 0, NodeFlags.Directory);
                    int deep = store.Add("资源", inner, 0, 0, NodeFlags.Directory);
                    for (int folder = 0; folder < 2; folder++)
                    {
                        int fourth = store.Add("四级-" + folder, deep, 0, 0, NodeFlags.Directory);
                        for (int file = 0; file < 3; file++) store.Add("文件-" + file + ".bin", fourth, 1000 * (3 - file), 0, NodeFlags.None);
                    }
                }
            store.Aggregate();
            result = new ScanResult(store, [], 0, 0, false, TimeSpan.Zero, DateTime.UtcNow);
            mapDepth = 1; DepthText.Text = "1 层";
            ThemeManager.SetMode(AppThemeMode.Dark);
            await Refresh();
            var originalA = Map.BoundsFor(a); var originalB = Map.BoundsFor(b);
            var aPoint = Center(originalA); var bPoint = Center(originalB);
            double height = Map.ActualHeight;
            Map.UpdateHover(aPoint); Map.ShowHoverTip();
            Check(Map.HoverState.Open && Map.HoverState.Content?.ToString()?.Contains("应用程序") == true, "first hover shows matching folder");
            var oldTip = Map.HoverState;
            Map.UpdateHover(bPoint);
            Check(!Map.HoverState.Open && Map.HoverState.Content is null, "moving between tiles closes and clears the previous tooltip");
            Map.ShowHoverTip();
            Check(Map.HoverState.Open && Map.HoverState.Content?.ToString()?.Contains("资料") == true && (Map.HoverState.X != oldTip.X || Map.HoverState.Y != oldTip.Y), "new hover content is placed at the new pointer position");
            Map.HandlePrimaryClick(aPoint, 1);
            Check(!Map.HoverState.Open, "click dismisses hover tooltip");
            await Refresh();
            Check(current == 0 && Map.ExpandedDirectories.SetEquals(new[] { a }), "single click expands only its folder in place");
            Check(Map.BoundsFor(a) == originalA && Map.BoundsFor(b) == originalB, "local expansion preserves sibling rectangles");
            Check(FindName("DetailsPanel") is null && Map.ActualHeight == height, "selection never opens a bottom detail strip or shrinks the map");
            Map.HandlePrimaryClick(aPoint, 2); await Refresh();
            Check(current == a, "double click enters the original folder despite intervening expansion");
            Navigate(0); await Refresh();
            Check(expandedDepths.Count == 0, "navigation restores the global detail level");
            Map.HandlePrimaryClick(Center(Map.BoundsFor(a)), 1); await Refresh();
            var headerPoint = new Point(Map.BoundsFor(a).X + 20, Map.BoundsFor(a).Y + 6);
            Map.HandlePrimaryClick(headerPoint, 1); await Refresh();
            Check(current == 0 && !Map.ExpandedDirectories.Contains(a), "clicking folder header collapses the folder itself into a whole tile");
            await Refresh();
            Check(!Map.ExpandedDirectories.Contains(a) && Map.BoundsFor(a) == originalA && Map.BoundsFor(b) == originalB, "folder collapse survives refresh and preserves sibling areas");
            Map.HandlePrimaryClick(Center(Map.BoundsFor(a)), 1); await Refresh();
            Check(Map.ExpandedDirectories.Contains(a), "collapsed folder tile can be reopened with one click");
            int second = store.Children(a).First(), third = store.Children(second).First();
            Map.HandlePrimaryClick(Center(Map.BoundsFor(second)), 1); await Refresh();
            Map.HandlePrimaryClick(Center(Map.BoundsFor(third)), 1); await Refresh();
            Check(Map.ExpandedDirectories.Contains(third) && store.Children(third).All(id => Map.BoundsFor(id).Width > 0), "expanding level three shows both level-four folders");
            Map.HandlePrimaryClick(new Point(Map.BoundsFor(second).X + 20, Map.BoundsFor(second).Y + 6), 1); await Refresh();
            Check(Map.ExpandedDirectories.SetEquals(new[] { a }) && current == 0, "clicking nested header hides all its descendants and retains its parent");
            await Save("parent-restored.png");
            Map.HandlePrimaryClick(Center(Map.BoundsFor(second)), 1); await Refresh();
            Check(!Map.ExpandedDirectories.Contains(third), "reopening collapsed parent does not resurrect deeper expansion overrides");
            Map.HandlePrimaryClick(Center(Map.BoundsFor(third)), 1); await Refresh();
            Check(Map.ExpandedDirectories.Contains(third), "a collapsed child can be explicitly expanded again");
            MoreDepthClick(this, new RoutedEventArgs()); await Refresh();
            Check(mapDepth == 2 && expandedDepths.Count == 0 && Map.ExpandedDirectories.SetEquals(new[] { a, b }), "global plus resets local overrides and expands siblings uniformly");
            MoreDepthClick(this, new RoutedEventArgs()); await Refresh();
            Map.HandlePrimaryClick(new Point(Map.BoundsFor(a).X + 20, Map.BoundsFor(a).Y + 6), 1); await Refresh();
            Check(mapDepth == 3 && !Map.ExpandedDirectories.Contains(a) && store.Children(b).All(id => Map.ExpandedDirectories.Contains(id)), "header collapse overrides global depth without collapsing siblings");
            ResetExpansions(); await Refresh();
            headerPoint = new Point(Map.BoundsFor(a).X + 20, Map.BoundsFor(a).Y + 6);
            Map.HandlePrimaryClick(headerPoint, 1); await Refresh();
            Map.HandlePrimaryClick(headerPoint, 2); await Refresh();
            Check(current == a, "double clicking expanded header enters original folder after first-click collapse");
            Navigate(0); await Refresh();
            ResetExpansions(); await Refresh();
            Map.Select(-1); Map.ClearHover();
            await Save("dark-hierarchy.png");
            ThemeManager.SetMode(AppThemeMode.Light); await Map.WaitForRenderAsync();
            await Save("light-hierarchy.png");
            ThemeManager.SetMode(AppThemeMode.Dark);
            await Refresh();
            var p = new Point(Map.BoundsFor(a).X + 15, Map.BoundsFor(a).Y + 6);
            Map.UpdateHover(p); Map.ShowHoverTip();
            Map.SetItems([]);
            Check(!Map.HoverState.Open, "replacing or clearing the view closes stale tooltips");
            await VerifyLiveSelectionAsync(Check);
            File.WriteAllText(Path.Combine(directory, "interaction-passed.json"), JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(directory, "interaction-failure.txt"), ex.ToString()); }
        finally { Close(); }
        async Task Refresh() { await UpdateViewAsync(); UpdateLayout(); await Map.WaitForRenderAsync(); }
        static Point Center(Rect r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        async Task Save(string name)
        {
            await Map.WaitForRenderAsync();
            var visual = (FrameworkElement)Content;
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(directory, name)); encoder.Save(stream);
        }
    }
}
