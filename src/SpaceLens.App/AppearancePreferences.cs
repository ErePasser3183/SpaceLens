using System.IO;
using System.Reflection;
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
        if (path is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<AppearancePreferences>(File.ReadAllText(path), JsonOptions) is { } saved)
                    return saved;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        // An optional standalone build can start in the style embedded into its EXE.
        string? initial = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(item => item.Key == "InitialStyle")?.Value;
        return Enum.TryParse<AppStyle>(initial, out var style) ? new(style) : new();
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
