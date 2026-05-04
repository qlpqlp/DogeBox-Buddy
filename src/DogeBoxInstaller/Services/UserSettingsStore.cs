using System.IO;
using System.Text.Json;
using DogeBoxInstaller.Models;

namespace DogeBoxInstaller.Services;

public static class UserSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DogeBoxInstaller");

    public static string ConfigPath => Path.Combine(ConfigDir, "settings.json");

    public static UserSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                return new UserSettings
                {
                    InstallRoot = Path.Combine(ConfigDir, "images"),
                };
            }

            var json = File.ReadAllText(ConfigPath);
            var s = JsonSerializer.Deserialize<UserSettings>(json, JsonOptions);
            if (s is null || string.IsNullOrWhiteSpace(s.InstallRoot))
            {
                return new UserSettings { InstallRoot = Path.Combine(ConfigDir, "images") };
            }

            if (s.VmSystemDiskGb <= 0)
                s.VmSystemDiskGb = 20;
            if (s.VmDataDiskGb <= 0)
                s.VmDataDiskGb = 200;

            return s;
        }
        catch
        {
            return new UserSettings { InstallRoot = Path.Combine(ConfigDir, "images") };
        }
    }

    public static void Save(UserSettings settings)
    {
        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(ConfigPath, json);
    }
}
