using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SpaceLens.App;

// Load and save the existing shell link so arguments, working directory, hotkey and
// installer metadata survive. Never call Resolve, launch a target or (un)pin a shortcut.
internal sealed class ShellShortcut : IDisposable
{
    private readonly IShellLink link = (IShellLink)new ShellLink();

    internal ShellShortcut(string? path = null)
    {
        if (path is not null) ((IPersistFile)link).Load(path, 0);
    }

    internal string Target
    {
        get
        {
            var text = new StringBuilder(32768);
            link.GetPath(text, text.Capacity, 0, 4); // SLGP_RAWPATH
            return text.ToString();
        }
        set => link.SetPath(value);
    }

    internal string Arguments
    {
        get
        {
            var text = new StringBuilder(32768);
            link.GetArguments(text, text.Capacity);
            return text.ToString();
        }
        set => link.SetArguments(value);
    }

    internal (string Path, int Index) Icon
    {
        get
        {
            var text = new StringBuilder(32768);
            link.GetIconLocation(text, text.Capacity, out int index);
            return (text.ToString(), index);
        }
        set => link.SetIconLocation(value.Path, value.Index);
    }

    internal void Save(string path) => ((IPersistFile)link).Save(path, true);
    public void Dispose() => Marshal.FinalReleaseComObject(link);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription(nint text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory(nint text, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out ushort key);
        void SetHotkey(ushort key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
