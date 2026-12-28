using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QueJian.Models;

namespace QueJian.Services;

public static class MediaProbeService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"
    };

    public static bool IsImageFile(string filePath) =>
        ImageExtensions.Contains(Path.GetExtension(filePath));

    public static async Task<MediaAsset> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("找不到媒体文件", filePath);

        if (IsImageFile(filePath))
            return await ProbeImageAsync(filePath, ct);

        var ffprobe = ToolPathResolver.GetFfprobePath();
        var args = $"-v quiet -print_format json -show_format -show_streams \"{filePath}\"";
        var json = await RunProcessCaptureAsync(ffprobe, args, ct);

        var asset = new MediaAsset
        {
            FilePath = Path.GetFullPath(filePath),
            FileSizeBytes = new FileInfo(filePath).Length
        };

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("format", out var fmt))
        {
            asset.FormatName = GetString(fmt, "format_name");
            if (TryGetDouble(fmt, "duration", out var dur)) asset.Duration = dur;
            if (TryGetLong(fmt, "bit_rate", out var br)) asset.OverallBitRate = br;
            if (TryGetLong(fmt, "size", out var sz) && sz > 0) asset.FileSizeBytes = sz;
        }

        int vRel = 0, aRel = 0, sRel = 0;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var st in streams.EnumerateArray())
            {
                var codecType = GetString(st, "codec_type");
                var info = new MediaStreamInfo
                {
                    Index = st.TryGetProperty("index", out var idxProp) ? idxProp.GetInt32() : 0,
                    CodecName = GetString(st, "codec_name"),
                    CodecLongName = GetString(st, "codec_long_name"),
                    PixelFormat = GetString(st, "pix_fmt"),
                    Width = st.TryGetProperty("width", out var wp) ? wp.GetInt32() : 0,
                    Height = st.TryGetProperty("height", out var hp) ? hp.GetInt32() : 0,
                    SampleRate = int.TryParse(GetString(st, "sample_rate"), out var sr) ? sr : 0,
                    Channels = st.TryGetProperty("channels", out var chp) ? chp.GetInt32() : 0,
                    BitRate = TryGetLong(st, "bit_rate", out var sbr) ? sbr : 0
                };

                if (st.TryGetProperty("disposition", out var disp))
                {
                    info.IsDefault = disp.TryGetProperty("default", out var dp) && dp.GetInt32() == 1;
                    info.IsAttachedPic = disp.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                }

                if (st.TryGetProperty("tags", out var tags))
                {
                    info.Language = GetTag(tags, "language", "und");
                    info.Title = GetTag(tags, "title", "");
                }

                var fpsRaw = GetString(st, "avg_frame_rate");
                if (string.IsNullOrWhiteSpace(fpsRaw) || fpsRaw == "0/0")
                    fpsRaw = GetString(st, "r_frame_rate");
                info.AvgFrameRateRaw = fpsRaw;
                info.Fps = ParseFraction(fpsRaw);

                switch (codecType)
                {
                    case "video":
                        info.Kind = StreamKind.Video;
                        if (!info.IsAttachedPic) info.TypeRelativeIndex = vRel++;
                        break;
                    case "audio":
                        info.Kind = StreamKind.Audio;
                        info.TypeRelativeIndex = aRel++;
                        break;
                    case "subtitle":
                        info.Kind = StreamKind.Subtitle;
                        info.TypeRelativeIndex = sRel++;
                        break;
                    default:
                        info.Kind = StreamKind.Other;
                        break;
                }

                if (info.Kind != StreamKind.Other)
                    asset.Streams.Add(info);
            }
        }

        // If stream duration wasn't in format (common for standalone subtitles), give a safe default
        if (asset.Duration <= 0 && asset.SubtitleStreams.Any() && !asset.VideoStreams.Any() && !asset.AudioStreams.Any())
        {
            asset.Duration = 10.0;
        }

        // Fallback estimate bitrate for streams missing bit_rate
        if (asset.Duration > 0 && asset.OverallBitRate <= 0 && asset.FileSizeBytes > 0)
        {
            asset.OverallBitRate = (long)(asset.FileSizeBytes * 8.0 / asset.Duration);
        }

        return asset;
    }

    private static async Task<MediaAsset> ProbeImageAsync(string filePath, CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(filePath);
        var asset = new MediaAsset
        {
            FilePath = fullPath,
            FileSizeBytes = new FileInfo(fullPath).Length,
            FormatName = Path.GetExtension(fullPath).TrimStart('.').ToLowerInvariant(),
            IsImage = true,
            Duration = 5.0 // Default still image duration: 5 seconds
        };

        int width = 0, height = 0;
        try
        {
            var ffprobe = ToolPathResolver.GetFfprobePath();
            var args = $"-v quiet -print_format json -show_streams \"{fullPath}\"";
            var json = await RunProcessCaptureAsync(ffprobe, args, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                var st = streams.EnumerateArray().FirstOrDefault(s => GetString(s, "codec_type") == "video");
                if (st.ValueKind == JsonValueKind.Object)
                {
                    width = st.TryGetProperty("width", out var wp) ? wp.GetInt32() : 0;
                    height = st.TryGetProperty("height", out var hp) ? hp.GetInt32() : 0;
                }
            }
        }
        catch { }

        // Build instant frozen thumbnail & fallback dimension detection via WPF BitmapDecoder
        try
        {
            var bytes = await File.ReadAllBytesAsync(fullPath, ct);
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (width <= 0) width = frame.PixelWidth;
            if (height <= 0) height = frame.PixelHeight;

            ms.Position = 0;
            var thumb = new BitmapImage();
            thumb.BeginInit();
            thumb.CacheOption = BitmapCacheOption.OnLoad;
            thumb.DecodePixelHeight = 64;
            thumb.StreamSource = ms;
            thumb.EndInit();
            thumb.Freeze();
            asset.Thumbnails.Add(thumb);
        }
        catch { }

        asset.Streams.Add(new MediaStreamInfo
        {
            Index = 0,
            TypeRelativeIndex = 0,
            Kind = StreamKind.Video,
            CodecName = asset.FormatName,
            Width = width,
            Height = height,
            Fps = 0, // Zero FPS so images don't trigger video FPS mismatch warnings
            Title = "图片素材"
        });

        return asset;
    }

    public static async Task<List<double>> ExtractKeyframesAsync(string filePath, int videoStreamIndex, CancellationToken ct = default)
    {
        var list = new List<double>();
        try
        {
            var ffprobe = ToolPathResolver.GetFfprobePath();
            var args = $"-v error -select_streams {videoStreamIndex} -show_entries packet=pts_time,flags -of csv=p=0 \"{filePath}\"";
            var output = await RunProcessCaptureAsync(ffprobe, args, ct);
            using var reader = new StringReader(output);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (ct.IsCancellationRequested) break;
                var parts = line.Split(',');
                if (parts.Length < 2) continue;
                if (!parts[1].Contains('K')) continue;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts))
                {
                    if (pts >= 0) list.Add(pts);
                }
            }
            list.Sort();
            // Deduplicate within 1ms
            var dedup = new List<double>(list.Count);
            foreach (var t in list)
            {
                if (dedup.Count == 0 || t - dedup[^1] > 0.001)
                    dedup.Add(t);
            }
            return dedup;
        }
        catch
        {
            return list;
        }
    }

    public static async Task<string> RunProcessCaptureAsync(string exePath, string arguments, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"工具执行失败 ({proc.ExitCode}): {stderr}");

        return stdout;
    }

    private static string GetString(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
            return val.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static string GetTag(JsonElement tags, string key, string fallback)
    {
        foreach (var p in tags.EnumerateObject())
        {
            if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString() ?? fallback;
        }
        return fallback;
    }

    private static bool TryGetDouble(JsonElement el, string prop, out double result)
    {
        result = 0;
        if (!el.TryGetProperty(prop, out var val)) return false;
        if (val.ValueKind == JsonValueKind.Number) return val.TryGetDouble(out result);
        if (val.ValueKind == JsonValueKind.String)
            return double.TryParse(val.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        return false;
    }

    private static bool TryGetLong(JsonElement el, string prop, out long result)
    {
        result = 0;
        if (!el.TryGetProperty(prop, out var val)) return false;
        if (val.ValueKind == JsonValueKind.Number) return val.TryGetInt64(out result);
        if (val.ValueKind == JsonValueKind.String)
            return long.TryParse(val.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        return false;
    }

    public static double ParseFraction(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0)
        {
            return Math.Round(num / den, 3);
        }
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? Math.Round(d, 3) : 0;
    }
}
