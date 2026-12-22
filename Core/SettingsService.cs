using System.Text.Json;
using RouteMapper.Models;

namespace RouteMapper.Core;

public static class SettingsService
{
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RouteMapper");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    public static AppSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings() : new AppSettings(); }
        catch (Exception ex) { AppLog.Error("Read settings failed.", ex); return new AppSettings(); }
    }
    public static bool Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            AtomicOutput.Write(new Dictionary<string, string> { [FilePath] = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }) }, CancellationToken.None);
            return true;
        }
        catch (Exception ex) { AppLog.Error("Save settings failed.", ex); return false; }
    }
}
