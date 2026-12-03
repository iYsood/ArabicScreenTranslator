using System.Text.Json;

namespace ArabicScreenTranslator;

sealed class Settings
{
    public bool Continuous { get; set; }
    public int[]? Region { get; set; }          // x, y, w, h لآخر منطقة محددة
    public EngineChoice Engine { get; set; } = EngineChoice.Local;

    static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ArabicScreenTranslator", "settings.json");

    public Rectangle? LastRegion
    {
        get => Region is { Length: 4 } r ? new Rectangle(r[0], r[1], r[2], r[3]) : null;
        set => Region = value is { } v ? new[] { v.X, v.Y, v.Width, v.Height } : null;
    }

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { /* الإعدادات مو ضرورية */ }
    }
}
