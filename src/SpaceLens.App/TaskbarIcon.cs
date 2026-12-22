using System.Runtime.InteropServices;

namespace SpaceLens.App;

// The taskbar can display an entire application's icon instead of the active HWND's
// WM_GETICON. Use the same AppUserModelID and launcher as the installed package.
internal static class TaskbarIcon
{
    private const uint RelaunchCommand = 2, RelaunchIcon = 3, DisplayName = 4, AppId = 5;

    internal static void Apply(nint hwnd, string appId, string launcher, string icon)
    {
        WithStore(hwnd, store =>
        {
            Set(store, RelaunchCommand, $"\"{launcher}\"");
            Set(store, DisplayName, "SpaceLens");
            Set(store, RelaunchIcon, icon + ",0");
            // Windows reads the relaunch properties when the ID is set.
            Set(store, AppId, appId);
        });
    }

    internal static void Clear(nint hwnd) => WithStore(hwnd, store =>
    {
        Set(store, AppId, null);
        Set(store, RelaunchIcon, null);
        Set(store, DisplayName, null);
        Set(store, RelaunchCommand, null);
    });

    internal static string? ReadIcon(nint hwnd)
    {
        string? path = null;
        WithStore(hwnd, store =>
        {
            var key = new PropertyKey(RelaunchIcon);
            store.GetValue(in key, out var value);
            try { if (value.Type == VT_LPWSTR) path = Marshal.PtrToStringUni(value.Data); }
            finally { PropVariantClear(ref value); }
        });
        return path;
    }

    private static void WithStore(nint hwnd, Action<IPropertyStore> action)
    {
        Guid iid = typeof(IPropertyStore).GUID;
        SHGetPropertyStoreForWindow(hwnd, in iid, out var store);
        try { action(store); }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static void Set(IPropertyStore store, uint property, string? text)
    {
        var key = new PropertyKey(property);
        var value = text is null ? default : new PropVariant { Type = VT_LPWSTR, Data = Marshal.StringToCoTaskMemUni(text) };
        try { store.SetValue(in key, in value); }
        finally { PropVariantClear(ref value); }
    }

    private const ushort VT_LPWSTR = 31;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(uint id)
    {
        public readonly Guid Format = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        public readonly uint Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public nint Data, Extra;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
        void SetValue(in PropertyKey key, in PropVariant value);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
