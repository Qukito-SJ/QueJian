using System.IO;

namespace QueJian.Services;

public static class ToolPathResolver
{
    public static string GetFfmpegPath() => ResolveTool("ffmpeg.exe");
    public static string GetFfprobePath() => ResolveTool("ffprobe.exe");

    private static string ResolveTool(string exeName)
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "tools", exeName),
            Path.Combine(baseDir, exeName),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "tools_cache", "tools", exeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "tools_cache", "tools", exeName))
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"未找到工具 {exeName}，请检查程序目录下的 tools 文件夹。");
    }
}
