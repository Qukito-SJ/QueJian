using System.IO;
using System.Text.Json;
using QueJian.Models;

namespace QueJian.Services;

public sealed class AppSettings
{
    public bool IsDarkMode { get; set; } = true;
    public bool AutoSaveEnabled { get; set; } = true;
    public int AutoSaveIntervalMinutes { get; set; } = 5;
    public bool LastShutdownClean { get; set; } = true;
    public bool MediaBinThumbnailView { get; set; } = false;
    public int PreviewQualityDivisor { get; set; } = 1; // 1 = 原画, 2 = 1/2, 4 = 1/4
    public bool GridDashed { get; set; } = true;
    public string GridColorHex { get; set; } = "#00B4D8";
    public double GridOpacity { get; set; } = 0.85;
    public double GridThickness { get; set; } = 1.5;
    public string DefaultExportFolder { get; set; } = GetFallbackExportFolder();
    public ExportOptions LastExportOptions { get; set; } = new();
    public Dictionary<string, string> Hotkeys { get; set; } = new();

    private static string GetFallbackExportFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(videos) && Directory.Exists(videos))
            return videos;
        return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
    }
}

public static class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string GetAppDataDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "QueJian");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetSettingsFilePath() => Path.Combine(GetAppDataDir(), "settings.json");

    public static string GetAutoBackupDir()
    {
        var dir = Path.Combine(GetAppDataDir(), "AutoBackup");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static AppSettings Load()
    {
        try
        {
            var path = GetSettingsFilePath();
            if (!File.Exists(path)) return new AppSettings();

            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            settings.AutoSaveIntervalMinutes = Math.Clamp(settings.AutoSaveIntervalMinutes, 1, 120);
            if (settings.PreviewQualityDivisor is not (1 or 2 or 4))
                settings.PreviewQualityDivisor = 1;
            settings.GridOpacity = Math.Clamp(settings.GridOpacity, 0.1, 1.0);
            settings.GridThickness = Math.Clamp(settings.GridThickness, 0.5, 4.0);
            if (string.IsNullOrWhiteSpace(settings.GridColorHex))
                settings.GridColorHex = "#00B4D8";
            settings.LastExportOptions ??= new ExportOptions();
            settings.Hotkeys ??= new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(settings.DefaultExportFolder))
                settings.DefaultExportFolder = new AppSettings().DefaultExportFolder;
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            settings.AutoSaveIntervalMinutes = Math.Clamp(settings.AutoSaveIntervalMinutes, 1, 120);
            var path = GetSettingsFilePath();
            var json = JsonSerializer.Serialize(settings, JsonOpts);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Swallow IO errors silently so settings persistence never interrupts editing.
        }
    }

    public static async Task WriteAutoBackupAsync(ProjectFileData data)
    {
        var dir = GetAutoBackupDir();
        var json = JsonSerializer.Serialize(data, JsonOpts);

        var latestPath = Path.Combine(dir, "autosave_latest.qjproj");
        await File.WriteAllTextAsync(latestPath, json);

        var stampedPath = Path.Combine(dir, $"autosave_{DateTime.Now:yyyyMMdd_HHmmss}.qjproj");
        await File.WriteAllTextAsync(stampedPath, json);

        // Keep only the latest 5 timestamped backups
        try
        {
            var files = new DirectoryInfo(dir)
                .GetFiles("autosave_*.qjproj")
                .Where(f => !string.Equals(f.Name, "autosave_latest.qjproj", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(5)
                .ToList();

            foreach (var old in files)
                old.Delete();
        }
        catch { }
    }

    public static string? GetLatestAutoBackupPath()
    {
        try
        {
            var latest = Path.Combine(GetAutoBackupDir(), "autosave_latest.qjproj");
            return File.Exists(latest) ? latest : null;
        }
        catch
        {
            return null;
        }
    }
}
