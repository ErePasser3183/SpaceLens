using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace SpaceLens.App;

public enum AppThemeMode { System, Light, Dark }
public enum AppStyle { Monochrome, Blue, Violet }

public static class ThemeManager
{
    public static AppThemeMode Mode => preferences.Mode;
    public static AppStyle Style => preferences.Style;
    public static bool IsDark { get; private set; }
    public static event Action? Changed;
    private static bool initialized;
    private static string? preferencesPath;
    private static AppearancePreferences preferences = new();
    private static (AppStyle Style, bool Dark)? applied;
    private static ResourceDictionary? paletteOverride;

    public static void Initialize(string? path)
    {
        if (initialized) return;
        initialized = true;
        preferencesPath = path;
        preferences = AppearancePreferences.Load(path);
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        Application.Current.Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        Apply();
    }
    private static void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode == AppThemeMode.System) Application.Current.Dispatcher.BeginInvoke(Apply);
    }
    public static void SetMode(AppThemeMode mode) => SetAppearance(preferences with { Mode = mode });
    public static void SetStyle(AppStyle style) => SetAppearance(preferences with { Style = style });

    private static void SetAppearance(AppearancePreferences next)
    {
        if (next == preferences) return;
        if (preferencesPath is { } path) next.Save(path);
        preferences = next;
        Apply();
    }

    public static bool ReadSystemDark()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int value && value == 0; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return false; }
    }
    public static void Apply()
    {
        var next = (Style: Style, Dark: Mode == AppThemeMode.Dark || Mode == AppThemeMode.System && ReadSystemDark());
        if (applied is { } previous && previous == next) return;
        string tone = next.Dark ? "Dark" : "Light";
        string? paletteName = next.Style switch
        {
            AppStyle.Blue => "Blue" + tone,
            AppStyle.Violet => "Violet" + tone,
            _ => next.Dark ? "Dark" : null // The base dictionary is the light monochrome palette.
        };
        var replacement = paletteName is null ? null : new ResourceDictionary { Source = AssetUri($"Themes/{paletteName}.xaml") };
        var resources = Application.Current.Resources;
        var palettes = resources.MergedDictionaries;
        if (paletteOverride is null)
        {
            if (replacement is not null) palettes.Add(replacement);
        }
        else if (replacement is null) palettes.Remove(paletteOverride);
        else palettes[palettes.IndexOf(paletteOverride)] = replacement;
        paletteOverride = replacement;

        if (applied?.Style != next.Style)
        {
            string file = IconName(next.Style);
            var icon = BitmapFrame.Create(AssetUri("Assets/" + file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            icon.Freeze();
            resources["AppIcon"] = icon;
        }

        IsDark = next.Dark;
        applied = next;
        foreach (Window window in Application.Current.Windows) ApplyTitleBar(window);
        Changed?.Invoke();
    }
    public static void Attach(Window window)
    {
        window.SetResourceReference(Window.IconProperty, "AppIcon");
        void Setup()
        {
            ApplyTitleBar(window);
            if (HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is { } source)
                source.AddHook((nint hwnd, int msg, nint wParam, nint lParam, ref bool handled) =>
                {
                    if (msg == 0x001A && Mode == AppThemeMode.System) window.Dispatcher.BeginInvoke(Apply);
                    return 0;
                });
        }
        if (new WindowInteropHelper(window).Handle != 0) Setup();
        else window.SourceInitialized += (_, _) => Setup();
    }
    internal static string IconName(AppStyle style) => style switch
    {
        AppStyle.Blue => "SpaceLens.Blue.ico",
        AppStyle.Violet => "SpaceLens.Violet.ico",
        _ => "SpaceLens.ico"
    };
    internal static Uri AssetUri(string path) => new("pack://application:,,,/" + path);
    private static void ApplyTitleBar(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        int dark = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
