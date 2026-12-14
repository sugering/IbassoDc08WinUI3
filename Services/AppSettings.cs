using System;
using System.IO;
using System.Text.Json;

namespace IbassoDc08.Services;

public sealed record AppSettings(int FilterIndex, int Gain, int OutputMode, int Balance);

/// <summary>
/// Persists non-volume device settings (volume is never forced: hardware wins on startup).
/// Stored as plain JSON under %LOCALAPPDATA%\IbassoDc08\settings.json.
/// </summary>
public static class AppSettingsStore
{
    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IbassoDc08", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var d = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (d != null)
                {
                    return new AppSettings(
                        Math.Clamp(d.FilterIndex, 0, 4),
                        Math.Clamp(d.Gain, 0, 2),
                        Math.Clamp(d.OutputMode, 0, 1),
                        Math.Clamp(d.Balance, 0, 20));
                }
            }
        }
        catch { }
        return new AppSettings(0, 0, 0, 10);
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }
}
