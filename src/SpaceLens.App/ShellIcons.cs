using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Velopack.Locators;

namespace SpaceLens.App;

internal sealed class ShellIcons(string executable, string launcher, string? appId,
    string directory, Func<IEnumerable<string>> shortcutFolders)
{
    private AppStyle? applied;
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal static ShellIcons ForCurrentUser()
    {
        var package = VelopackLocator.Current;
        string executable = Environment.ProcessPath!;
        // The outer Velopack launcher survives updates. A loose build has no such launcher.
        string? stub = package.AppId == "SpaceLens" && package.RootAppDir is { } root
            ? Path.Combine(root, "SpaceLens.exe") : null;
        string launcher = File.Exists(stub) ? stub! : executable;
        return new(executable, launcher, package.AppUserModelId,
            Path.Combine(Path.GetDirectoryName(AppearancePreferences.DefaultPath)!, "Icons"), () => UserFolders(launcher));
    }

    private static IEnumerable<string> UserFolders(string launcher)
    {
        if (Path.GetFileName(launcher).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)) yield break;
        // A portable copy can keep its own SpaceLens shortcut next to the launcher.
        if (Path.GetDirectoryName(launcher) is { } local) yield return local;
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.StartMenu);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (programs.Length > 0)
        {
            yield return programs;
            yield return Path.Combine(programs, "SpaceLens");
        }
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (roaming.Length > 0)
            yield return Path.Combine(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
    }

    internal void Attach(MainWindow window)
    {
        var handle = new WindowInteropHelper(window);
        void Refresh()
        {
            var style = ThemeManager.Style;
            if (applied == style || handle.Handle == 0) return;
            string name = ThemeManager.IconName(style);
            string icon = Path.Combine(directory, name);
            try
            {
                using var stream = Application.GetResourceStream(ThemeManager.AssetUri("Assets/" + name)).Stream;
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var data = buffer.ToArray();
                Directory.CreateDirectory(directory);
                // Separate filenames keep Explorer from reusing a cached image for another style.
                SaveIcon(icon, data);
                SaveIcon(Path.Combine(directory, "Current.ico"), data);
                applied = style;
                Pending = UpdateShortcutsAsync(Pending, icon, style, window);
                if (!string.IsNullOrEmpty(appId)) TaskbarIcon.Apply(handle.Handle, appId, launcher, icon);
            }
            catch (Exception ex) when (ShellError(ex))
            {
                window.Notify("窗口风格已切换，部分系统图标未同步：" + ex.Message);
            }
        }
        ThemeManager.Changed += Refresh;
        if (handle.Handle != 0) Refresh();
        else window.SourceInitialized += (_, _) => Refresh();
        window.Closing += (_, _) =>
        {
            ThemeManager.Changed -= Refresh;
            if (string.IsNullOrEmpty(appId) || handle.Handle == 0) return;
            try { TaskbarIcon.Clear(handle.Handle); }
            catch (Exception ex) when (ShellError(ex)) { }
        };
    }

    private static void SaveIcon(string path, byte[] data)
    {
        if (File.Exists(path) && new FileInfo(path).Length == data.Length &&
            File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) return;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, true);
            NotifyChange(path);
        }
        finally { File.Delete(temporary); }
    }

    // Shell links use apartment-threaded COM and may be in redirected folders.
    // Serialize switches so a slower earlier choice cannot win a race with a later one.
    private async Task UpdateShortcutsAsync(Task previous, string icon, AppStyle style, MainWindow window)
    {
        await previous;
        if (style != applied) return;
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            int failures = 0;
            try
            {
                foreach (var folder in shortcutFolders().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(folder)) continue;
                    try
                    {
                        foreach (var path in Directory.EnumerateFiles(folder, "*SpaceLens*.lnk"))
                        {
                            try { UpdateShortcut(path, icon); }
                            catch (Exception ex) when (ShellError(ex)) { failures++; }
                        }
                    }
                    catch (Exception ex) when (ShellError(ex)) { failures++; }
                }
            }
            catch (Exception ex) when (ShellError(ex)) { failures++; }
            finally { done.TrySetResult(failures); }
        }) { IsBackground = true, Name = "SpaceLens shortcut icons" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        if (await done.Task > 0 && style == applied) window.Notify("部分快捷方式的图标未能同步");
    }

    private void UpdateShortcut(string path, string icon)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
        using var link = new ShellShortcut(path);
        if (!OwnExecutable(link.Target)) return;
        var (old, index) = link.Icon;
        if (index != 0 || SamePath(old, icon)) return;
        // Preserve any icon explicitly chosen by the user or by a different installation.
        if (old.Length > 0 && !OwnExecutable(old) &&
            !Enum.GetValues<AppStyle>().Any(style => SamePath(old, Path.Combine(directory, ThemeManager.IconName(style))))) return;
        link.Icon = (icon, 0);
        link.Save(path);
        NotifyChange(path);
    }

    private bool OwnExecutable(string path) => SamePath(path, executable) || SamePath(path, launcher);
    private static bool SamePath(string path, string expected) =>
        string.Equals(Environment.ExpandEnvironmentVariables(path.Trim('"')), expected, StringComparison.OrdinalIgnoreCase);
    private static bool ShellError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or ArgumentException or NotSupportedException or COMException or InvalidCastException;

    // SHCNE_UPDATEITEM, SHCNF_PATHW | SHCNF_FLUSHNOWAIT. Only invalidate the item we wrote.
    private static void NotifyChange(string path) => SHChangeNotify(0x2000, 0x2005, path, 0);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, string path, nint unused);
}
