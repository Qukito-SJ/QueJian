using System.ComponentModel;
using System.IO;
using System.Windows.Media.Imaging;

namespace QueJian.Models;

public enum StreamKind
{
    Video,
    Audio,
    Subtitle,
    Other
}

public sealed class MediaStreamInfo
{
    public int Index { get; set; }
    public int TypeRelativeIndex { get; set; }
    public StreamKind Kind { get; set; }
    public string CodecName { get; set; } = string.Empty;
    public string CodecLongName { get; set; } = string.Empty;
    public string PixelFormat { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public string AvgFrameRateRaw { get; set; } = string.Empty;
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public long BitRate { get; set; }
    public string Language { get; set; } = "und";
    public string Title { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public bool IsAttachedPic { get; set; }

    public string DisplaySummary
    {
        get
        {
            var langPart = string.IsNullOrWhiteSpace(Language) || Language == "und" ? "" : $" [{Language}]";
            var titlePart = string.IsNullOrWhiteSpace(Title) ? "" : $" {Title}";
            return Kind switch
            {
                StreamKind.Video => $"{CodecName.ToUpperInvariant()} {Width}×{Height} @{Fps:0.##}fps{langPart}{titlePart}".Trim(),
                StreamKind.Audio => $"{CodecName.ToUpperInvariant()} {Channels}ch {SampleRate / 1000.0:0.#}kHz{langPart}{titlePart}".Trim(),
                StreamKind.Subtitle => $"{CodecName.ToUpperInvariant()}{langPart}{titlePart}".Trim(),
                _ => $"{CodecName}{langPart}{titlePart}".Trim()
            };
        }
    }
}

public sealed class MediaAsset : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public string FormatName { get; set; } = string.Empty;
    public double Duration { get; set; }
    public bool IsImage { get; set; }
    public long FileSizeBytes { get; set; }
    public long OverallBitRate { get; set; }
    public List<MediaStreamInfo> Streams { get; set; } = new();

    /// <summary>Sorted keyframe timestamps in seconds for the primary video stream.</summary>
    public List<double> Keyframes { get; set; } = new();

    /// <summary>Audio peak amplitudes (0..1) keyed by FFmpeg stream index.</summary>
    public Dictionary<int, float[]> WaveformPeaksByStream { get; set; } = new();

    /// <summary>Peak bucket interval in seconds (default 0.05s).</summary>
    public double WaveformBucketSeconds { get; set; } = 0.05;

    /// <summary>Pre-decoded frozen thumbnails evenly spaced over Duration.</summary>
    public List<BitmapSource> Thumbnails { get; set; } = new();

    public BitmapSource? CoverThumbnail => Thumbnails.Count > 0 ? Thumbnails[0] : null;

    public void NotifyThumbnailsUpdated()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnails)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverThumbnail)));
    }

    public bool IsMismatchWithBaseline { get; set; }
    public string MismatchReason { get; set; } = string.Empty;

    public MediaStreamInfo? PrimaryVideo =>
        Streams.FirstOrDefault(s => s.Kind == StreamKind.Video && !s.IsAttachedPic);

    public IEnumerable<MediaStreamInfo> VideoStreams =>
        Streams.Where(s => s.Kind == StreamKind.Video && !s.IsAttachedPic);

    public IEnumerable<MediaStreamInfo> AudioStreams =>
        Streams.Where(s => s.Kind == StreamKind.Audio);

    public IEnumerable<MediaStreamInfo> SubtitleStreams =>
        Streams.Where(s => s.Kind == StreamKind.Subtitle);

    public string StreamBadge
    {
        get
        {
            if (IsImage) return "图片";
            var v = VideoStreams.Count();
            var a = AudioStreams.Count();
            var s = SubtitleStreams.Count();
            var parts = new List<string>();
            if (v > 0) parts.Add($"{v}V");
            if (a > 0) parts.Add($"{a}A");
            if (s > 0) parts.Add($"{s}S");
            return parts.Count > 0 ? string.Join(" ", parts) : "媒体";
        }
    }

    public string DurationText => FormatTime(Duration);

    public string FileSizeText => FormatBytes(FileSizeBytes);

    public string SpecsText
    {
        get
        {
            var v = PrimaryVideo;
            if (IsImage && v != null)
                return $"{v.Width}×{v.Height} · 图片 · 默认{Duration:0.#}s · {FileSizeText}";
            if (v != null)
                return $"{v.Width}×{v.Height} @ {v.Fps:0.##}fps · {DurationText} · {FileSizeText}";
            var a = AudioStreams.FirstOrDefault();
            if (a != null)
                return $"{a.CodecName.ToUpperInvariant()} {a.SampleRate / 1000.0:0.#}kHz · {DurationText} · {FileSizeText}";
            return $"{FormatName.ToUpperInvariant()} · {DurationText} · {FileSizeText}";
        }
    }

    public static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}";
    }

    public static string FormatTimePrecise(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.##} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }
}

public sealed class ProjectBaseline
{
    public string SourceFileName { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public double? CustomDurationSeconds { get; set; }
    public bool IsCustom { get; set; }

    public string Summary => CustomDurationSeconds is > 0.05
        ? $"{Width}×{Height} @ {Fps:0.##}fps · {MediaAsset.FormatTime(CustomDurationSeconds.Value)}"
        : $"{Width}×{Height} @ {Fps:0.##}fps";

    public bool CheckMismatch(MediaStreamInfo? videoStream, out string reason)
    {
        reason = string.Empty;
        if (videoStream == null) return false;

        var diffs = new List<string>();
        if (videoStream.Width != Width || videoStream.Height != Height)
            diffs.Add($"分辨率/尺寸（基准 {Width}×{Height}，新视频 {videoStream.Width}×{videoStream.Height}）");
        if (Math.Abs(videoStream.Fps - Fps) > 0.05)
            diffs.Add($"帧率（基准 {Fps:0.##} fps，新视频 {videoStream.Fps:0.##} fps）");

        if (diffs.Count == 0) return false;
        reason = string.Join("；", diffs);
        return true;
    }
}
