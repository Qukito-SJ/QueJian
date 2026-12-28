using System.IO;
using QueJian.Models;

namespace QueJian.Services;

public static class CacheService
{
    public static string ThumbsCacheRoot => Path.Combine(Path.GetTempPath(), "QueJian_Thumbs");

    public static IEnumerable<string> GetCacheDirectories()
    {
        var temp = Path.GetTempPath();
        if (Directory.Exists(ThumbsCacheRoot))
            yield return ThumbsCacheRoot;

        string[] exportDirs;
        try { exportDirs = Directory.GetDirectories(temp, "QueJian_Export_*"); }
        catch { exportDirs = Array.Empty<string>(); }

        foreach (var d in exportDirs)
            yield return d;
    }

    public static (long TotalBytes, int FileCount) GetCacheStats()
    {
        long total = 0;
        int count = 0;
        foreach (var dir in GetCacheDirectories())
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        total += new FileInfo(f).Length;
                        count++;
                    }
                    catch { }
                }
            }
            catch { }
        }
        return (total, count);
    }

    public static (long FreedBytes, int DeletedFiles) ClearCache()
    {
        long freed = 0;
        int deleted = 0;
        foreach (var dir in GetCacheDirectories().ToList())
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
                {
                    try
                    {
                        long len = new FileInfo(f).Length;
                        File.Delete(f);
                        freed += len;
                        deleted++;
                    }
                    catch { }
                }
                Directory.Delete(dir, true);
            }
            catch { }
        }
        return (freed, deleted);
    }

    public static string FormatCacheButtonText()
    {
        var (bytes, _) = GetCacheStats();
        return bytes > 0 ? $"清理缓存 ({MediaAsset.FormatBytes(bytes)})" : "清理缓存";
    }
}
