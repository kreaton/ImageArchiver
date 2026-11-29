using System.IO;
using System.Text.Json;

namespace ImageArchiver.Wpf;

/// <summary>
/// What the window remembers between runs, in %AppData%\ImageArchiver\settings.json. A
/// settings file that can't be read is ignored rather than stopping the app.
/// </summary>
public sealed class Settings
{
    private const int MaxHistory = 15;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImageArchiver", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Most recent first.</summary>
    public List<string> SourceHistory { get; set; } = [];

    /// <summary>Most recent first.</summary>
    public List<string> TargetHistory { get; set; } = [];

    public int CatalogFormat { get; set; }
    public bool SuppressDuplicates { get; set; } = true;

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Moves the path to the front of the history, once, ignoring case and a trailing separator.</summary>
    public static void Remember(List<string> history, string path)
    {
        path = path.Trim();
        if (path.Length == 0)
            return;
        var normalized = Path.TrimEndingDirectorySeparator(path);
        history.RemoveAll(p => Path.TrimEndingDirectorySeparator(p).Equals(normalized, StringComparison.OrdinalIgnoreCase));
        history.Insert(0, path);
        if (history.Count > MaxHistory)
            history.RemoveRange(MaxHistory, history.Count - MaxHistory);
    }
}
