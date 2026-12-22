using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace SpaceLens.App;

internal sealed class ShellIconVerification
{
    private readonly MainWindow owner;
    private readonly string directory;
    private readonly string desktop, programs, pinned, portable, custom, unrelated, launcher;
    private readonly ShellIcons sync;
    private const string Arguments = "--tasks";

    internal ShellIconVerification(MainWindow window, string output)
    {
        owner = window;
        directory = Directory.CreateDirectory(Path.Combine(output, "shell-fixture")).FullName;
        var folders = new[] { "桌面", "开始菜单", "任务栏", "便携版" }
            .Select(name => Directory.CreateDirectory(Path.Combine(directory, name)).FullName).ToArray();
        desktop = Path.Combine(folders[0], "SpaceLens.lnk");
        programs = Path.Combine(folders[1], "SpaceLens.lnk");
        pinned = Path.Combine(folders[2], "SpaceLens.lnk");
        portable = Path.Combine(folders[3], "SpaceLens - 随风格切换.lnk");
        custom = Path.Combine(folders[0], "SpaceLens (custom).lnk");
        unrelated = Path.Combine(folders[0], "SpaceLens (other).lnk");
        launcher = Path.Combine(directory, "SpaceLens.exe");
        string executable = Environment.ProcessPath!;
        CreateLink(desktop, executable, null);
        CreateLink(programs, launcher, executable);
        CreateLink(pinned, launcher, launcher);
        CreateLink(portable, executable, executable);
        CreateLink(custom, executable, Path.Combine(directory, "user.ico"));
        CreateLink(unrelated, Path.Combine(directory, "other", "SpaceLens.exe"), null);
        sync = new(executable, launcher, "SpaceLens.Verification." + Environment.ProcessId, directory, () => folders);
        sync.Attach(owner);
    }

    private static void CreateLink(string path, string target, string? icon)
    {
        using var link = new ShellShortcut { Target = target, Arguments = Arguments };
        if (icon is not null) link.Icon = (icon, 0);
        link.Save(path);
    }

    internal async Task VerifyAsync(AppStyle style)
    {
        await sync.Pending.WaitAsync(TimeSpan.FromSeconds(10));
        string name = ThemeManager.IconName(style);
        string icon = Path.Combine(directory, name);
        using var source = Application.GetResourceStream(ThemeManager.AssetUri("Assets/" + name)).Stream;
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        foreach (string path in new[] { icon, Path.Combine(directory, "Current.ico") })
            if (!File.ReadAllBytes(path).SequenceEqual(bytes.ToArray())) throw new IOException("Incorrect icon bytes: " + path);
        foreach (string path in new[] { desktop, programs, pinned, portable })
        {
            using var link = new ShellShortcut(path);
            string? expected = path == desktop || path == portable ? Environment.ProcessPath : launcher;
            if (link.Icon != (icon, 0) || link.Target != expected || link.Arguments != Arguments)
                throw new InvalidOperationException($"Link mismatch: {path}, target {link.Target}, icon {link.Icon}, args {link.Arguments}");
        }
        using var other = new ShellShortcut(unrelated);
        using var personal = new ShellShortcut(custom);
        if (other.Icon.Path.Length != 0 || personal.Icon.Path != Path.Combine(directory, "user.ico"))
            throw new InvalidOperationException("An unrelated or customized shortcut changed.");
        string? taskbar = TaskbarIcon.ReadIcon(new WindowInteropHelper(owner).Handle);
        if (taskbar != icon + ",0") throw new InvalidOperationException($"Taskbar icon mismatch: {taskbar}, expected {icon}");
    }

    // Window.Icon is a managed resource. Check the two handles Windows actually gets too.
    internal static BitmapSource? NativeIcon(Window window, bool large)
    {
        const int WM_GETICON = 0x007F;
        var icon = SendMessageW(new WindowInteropHelper(window).Handle, WM_GETICON, large ? 1 : 0, 0);
        return icon == 0 ? null : Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wparam, nint lparam);

    internal BitmapSource ReadDesktopIcon(string label)
    {
        const uint SHGFI_ICON = 0x100;
        if (SHGetFileInfoW(desktop, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), SHGFI_ICON) == 0 || info.Icon == 0)
            throw new IOException("Windows could not read the test shortcut icon.");
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(directory, label + ".png"));
            encoder.Save(output);
            return image;
        }
        finally { DestroyIcon(info.Icon); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SHGetFileInfoW(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
