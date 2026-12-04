using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceLens.App;

internal sealed record AppearancePreferences(AppStyle Style = AppStyle.Monochrome, AppThemeMode Mode = AppThemeMode.System)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceLens", "appearance.json");

    internal static AppearancePreferences Load(string? path)
    {
        if (path is null) return new();
        try { return JsonSerializer.Deserialize<AppearancePreferences>(File.ReadAllText(path), JsonOptions) ?? new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
