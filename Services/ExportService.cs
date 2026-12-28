using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using QueJian.Controls;
using QueJian.Models;

namespace QueJian.Services;

public sealed class ExportService
{
    private const double ReverseChunkThresholdSeconds = 20.0;
    private const double ReverseChunkDurationSeconds = 15.0;

    private static readonly Regex TimeRegex = new(@"time=(\d{2}):(\d{2}):(\d{2})\.(\d+)", RegexOptions.Compiled);
    private static readonly Regex SpeedRegex = new(@"speed=\s*([\d\.]+x)", RegexOptions.Compiled);
    private static readonly Regex SizeRegex = new(@"size=\s*(\S+)", RegexOptions.Compiled);

    public static List<TimelineTrack> GetActiveTracksByKind(IReadOnlyList<TimelineTrack> tracks, TrackKind kind)
    {
        if (kind == TrackKind.Video)
        {
            bool anySolo = tracks.Any(t => t.Kind == TrackKind.Video && t.IsSolo && !t.IsHidden);
            return tracks.Where(t => t.Kind == TrackKind.Video && !t.IsHidden && (!anySolo || t.IsSolo)).ToList();
        }
        if (kind == TrackKind.Audio)
        {
            bool anySolo = tracks.Any(t => t.Kind == TrackKind.Audio && t.IsSolo && !t.IsMuted);
            return tracks.Where(t => t.Kind == TrackKind.Audio && !t.IsMuted && (!anySolo || t.IsSolo)).ToList();
        }
        return tracks.Where(t => t.Kind == TrackKind.Subtitle && !t.IsHidden).ToList();
    }

    public static bool IsExactRightAngle(double deg, out int cwRot)
    {
        double norm = ((deg % 360.0) + 360.0) % 360.0;
        if (norm < 0.05 || norm > 359.95) { cwRot = 0; return true; }
        if (Math.Abs(norm - 90.0) < 0.05) { cwRot = 90; return true; }
        if (Math.Abs(norm - 180.0) < 0.05) { cwRot = 180; return true; }
        if (Math.Abs(norm - 270.0) < 0.05) { cwRot = 270; return true; }
        cwRot = 0;
        return false;
    }

    public static bool SupportsLosslessCrop(MediaStreamInfo? vStream)
    {
        if (vStream == null) return false;
        string c = vStream.CodecName.ToLowerInvariant();
        return c is "h264" or "avc" or "hevc" or "h265";
    }

    public static bool HasLosslessSupportedTransforms(
        IReadOnlyList<TimelineTrack> tracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        out string reason)
    {
        bool hasRot90 = false, hasBsfCrop = false;
        foreach (var tr in tracks)
        {
            if (tr.Kind != TrackKind.Video || tr.IsHidden) continue;
            foreach (var c in tr.Clips)
            {
                if (!assets.TryGetValue(c.AssetId, out var a) || a.IsImage) continue;
                if (IsExactRightAngle(c.RotationDegrees, out int cw) && cw != 0) hasRot90 = true;
                bool hasCrop = c.CropLeftPercent > 0.05 || c.CropRightPercent > 0.05 ||
                               c.CropTopPercent > 0.05 || c.CropBottomPercent > 0.05;
                if (hasCrop && SupportsLosslessCrop(a.PrimaryVideo)) hasBsfCrop = true;
            }
        }
        var parts = new List<string>();
        if (hasRot90) parts.Add("90°/180°/270° 无损旋转标签");
        if (hasBsfCrop) parts.Add("H.264/HEVC 无损比特流裁切");
        reason = string.Join("、", parts);
        return parts.Count > 0;
    }

    /// <summary>
    /// Builds FFmpeg lossless rotation (-display_rotation) and H.264/HEVC bitstream crop (-bsf:v *_metadata) args.
    /// </summary>
    private static bool BuildLosslessStreamTransformArgs(
        TimelineClip clip,
        MediaStreamInfo? vStream,
        out string inputPreArgs,
        out string bsfArgs,
        out string outputMetaArgs)
    {
        inputPreArgs = "";
        bsfArgs = "";
        outputMetaArgs = "";
        if (vStream == null) return false;

        bool any = false;
        if (IsExactRightAngle(clip.RotationDegrees, out int cw) && cw != 0)
        {
            // FFmpeg -display_rotation expects counter-clockwise degrees
            int ccw = cw switch { 90 => -90, 180 => 180, 270 => 90, _ => 0 };
            inputPreArgs = $"-display_rotation {ccw} ";
            outputMetaArgs = $"-metadata:s:v:0 rotate={cw} ";
            any = true;
        }

        bool hasCrop = clip.CropLeftPercent > 0.05 || clip.CropRightPercent > 0.05 ||
                       clip.CropTopPercent > 0.05 || clip.CropBottomPercent > 0.05;
        if (hasCrop && SupportsLosslessCrop(vStream) && vStream.Width >= 32 && vStream.Height >= 32)
        {
            int cL = EvenOrZero((int)Math.Round(vStream.Width * Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0));
            int cR = EvenOrZero((int)Math.Round(vStream.Width * Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0));
            int cT = EvenOrZero((int)Math.Round(vStream.Height * Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0));
            int cB = EvenOrZero((int)Math.Round(vStream.Height * Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0));
            if (vStream.Width - cL - cR >= 16 && vStream.Height - cT - cB >= 16 && (cL > 0 || cR > 0 || cT > 0 || cB > 0))
            {
                string filterName = vStream.CodecName.ToLowerInvariant() is "hevc" or "h265"
                    ? "hevc_metadata"
                    : "h264_metadata";
                bsfArgs = $"-bsf:v {filterName}=crop_left={cL}:crop_right={cR}:crop_top={cT}:crop_bottom={cB} ";
                any = true;
            }
        }
        return any;
    }

    private static int EvenOrZero(int v) => v <= 0 ? 0 : (v / 2) * 2;

    public static bool HasEncodeOnlyEdits(
        IReadOnlyList<TimelineTrack> tracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        out string reason,
        MultiVideoExportMode multiVideoMode = MultiVideoExportMode.SeparateTracks)
    {
        var reasons = new List<string>();
        bool hasImage = false, hasPixelTransform = false, hasSpeed = false, hasAudio = false, hasReverse = false;
        bool hasNonLosslessRot = false, hasNonLosslessCrop = false;

        var activeVideos = GetActiveTracksByKind(tracks, TrackKind.Video);
        bool hasMultiLayer = activeVideos.Count(t => t.Clips.Count > 0) > 1;

        foreach (var tr in tracks)
        {
            if (tr.Kind == TrackKind.Video && tr.IsHidden) continue;
            if (tr.Kind == TrackKind.Audio && tr.IsMuted) continue;
            foreach (var c in tr.Clips)
            {
                assets.TryGetValue(c.AssetId, out var a);
                if (a?.IsImage == true) hasImage = true;

                if (c.FitCover || c.FlipHorizontal || c.FlipVertical || c.BlendMode != ClipBlendMode.Normal ||
                    Math.Abs(c.ScaleXPercent - 100.0) > 0.05 || Math.Abs(c.ScaleYPercent - 100.0) > 0.05 ||
                    Math.Abs(c.PositionXPercent) > 0.05 || Math.Abs(c.PositionYPercent) > 0.05 ||
                    c.OpacityPercent < 99.95 || c.VideoFadeInSeconds > 0.01 || c.VideoFadeOutSeconds > 0.01)
                {
                    hasPixelTransform = true;
                }

                if (!IsExactRightAngle(c.RotationDegrees, out _))
                    hasNonLosslessRot = true;

                bool hasCrop = c.CropLeftPercent > 0.05 || c.CropRightPercent > 0.05 ||
                               c.CropTopPercent > 0.05 || c.CropBottomPercent > 0.05;
                if (hasCrop && !SupportsLosslessCrop(a?.PrimaryVideo))
                    hasNonLosslessCrop = true;

                if (c.HasCustomSpeed) hasSpeed = true;
                if (c.HasCustomAudio) hasAudio = true;
                if (c.IsReversed) hasReverse = true;
            }
        }

        if (hasMultiLayer && multiVideoMode == MultiVideoExportMode.CompositePiP) reasons.Add("多轨画中画叠层合成");
        if (hasReverse) reasons.Add("片段倒放");
        if (hasImage) reasons.Add("静态图片");
        if (hasPixelTransform) reasons.Add("缩放/位置/镜像/混合模式/不透明度/淡入淡出");
        if (hasNonLosslessRot) reasons.Add("任意角度旋转");
        if (hasNonLosslessCrop) reasons.Add("非 H.264/HEVC 视频裁切");
        if (hasSpeed) reasons.Add("变速");
        if (hasAudio) reasons.Add("音量/淡入淡出");

        reason = string.Join("、", reasons);
        return reasons.Count > 0;
    }

    public ExportEstimate EstimateExportSize(
        IReadOnlyList<TimelineTrack> tracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options)
    {
        var activeVideoTracks = GetActiveTracksByKind(tracks, TrackKind.Video);
        var activeAudioTracks = GetActiveTracksByKind(tracks, TrackKind.Audio);
        var activeSubTracks = GetActiveTracksByKind(tracks, TrackKind.Subtitle);

        var primaryVideoClips = GetPrimaryVideoClips(activeVideoTracks);
        var activeAudioClips = activeAudioTracks.SelectMany(t => t.Clips).Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart).ToList();

        var activeVideoTracksWithClips = activeVideoTracks.Where(t => t.Clips.Any(c => c.Duration > 0.01)).ToList();
        bool isSeparateMultiVideo = options.TrackFilter != TrackExportFilter.AudioOnly &&
                                    !options.BatchSeparateSegments &&
                                    activeVideoTracksWithClips.Count > 1 &&
                                    options.MultiVideoMode == MultiVideoExportMode.SeparateTracks;

        double totalDuration;
        int segmentCount;
        if (options.TrackFilter == TrackExportFilter.AudioOnly)
        {
            totalDuration = activeAudioClips.Count > 0
                ? activeAudioClips.Max(c => c.TimelineEnd)
                : 0;
            segmentCount = activeAudioClips.Count;
        }
        else if (isSeparateMultiVideo)
        {
            totalDuration = activeVideoTracksWithClips.SelectMany(t => t.Clips).Max(c => c.TimelineEnd);
            segmentCount = activeVideoTracksWithClips.Sum(t => t.Clips.Count(c => c.Duration > 0.01));
        }
        else if (primaryVideoClips.Count > 0)
        {
            totalDuration = activeVideoTracksWithClips.Count > 1
                ? activeVideoTracksWithClips.SelectMany(t => t.Clips).Max(c => c.TimelineEnd)
                : primaryVideoClips.Sum(c => c.Duration);
            segmentCount = primaryVideoClips.Count;
        }
        else
        {
            totalDuration = activeAudioClips.Count > 0 ? activeAudioClips.Max(c => c.TimelineEnd) : 0;
            segmentCount = activeAudioClips.Count;
        }

        if (totalDuration <= 0.001)
        {
            return new ExportEstimate
            {
                EstimatedBytes = 0,
                TotalDurationSeconds = 0,
                SegmentCount = 0,
                SummaryText = "0 B",
                DetailText = "时间轴暂无可导出片段"
            };
        }

        double estimatedBytes = 0;
        var detailParts = new List<string>();

        if (options.Mode == ExportMode.Lossless)
        {
            // Video bytes
            if (options.TrackFilter != TrackExportFilter.AudioOnly)
            {
                foreach (var clip in primaryVideoClips)
                {
                    if (!assets.TryGetValue(clip.AssetId, out var asset)) continue;
                    var vStream = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex) ?? asset.PrimaryVideo;
                    long vBps = vStream?.BitRate ?? 0;
                    if (vBps <= 0)
                    {
                        var totalA = asset.AudioStreams.Sum(s => s.BitRate > 0 ? s.BitRate : 192_000);
                        vBps = Math.Max(500_000, asset.OverallBitRate - totalA);
                    }
                    estimatedBytes += (vBps / 8.0) * clip.Duration;
                }
            }

            // Audio bytes
            if (options.TrackFilter != TrackExportFilter.VideoOnly)
            {
                foreach (var clip in activeAudioClips)
                {
                    if (!assets.TryGetValue(clip.AssetId, out var asset)) continue;
                    var aStream = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex);
                    long aBps = aStream?.BitRate > 0 ? aStream.BitRate : 192_000;
                    estimatedBytes += (aBps / 8.0) * clip.Duration;
                }
            }

            // Subtitle overhead (minimal)
            if (options.TrackFilter == TrackExportFilter.All && activeSubTracks.Any(t => t.Clips.Count > 0))
            {
                estimatedBytes += activeSubTracks.Sum(t => t.Clips.Sum(c => c.Duration)) * 120;
            }

            estimatedBytes *= 1.015; // container mux overhead ~1.5%
            if (isSeparateMultiVideo)
                detailParts.Add($"独立多轨封装 · {activeVideoTracksWithClips.Count}条视频轨 · {activeAudioTracks.Count(t => t.Clips.Count > 0)}条音轨");
            else
                detailParts.Add(options.UseSmartCut ? "Smart Cut 局部重编+直出" : "纯关键帧无损直出");
        }
        else
        {
            // Encode mode
            if (options.TrackFilter != TrackExportFilter.AudioOnly)
            {
                double videoKbps = options.RateControl switch
                {
                    RateControlMode.Cbr => Math.Max(200, options.TargetBitrateMbps * 1000.0),
                    RateControlMode.Vbr => Math.Max(200, options.TargetBitrateMbps * 1000.0),
                    _ => EstimateCrfKbps(primaryVideoClips, assets, options)
                };
                if (isSeparateMultiVideo)
                {
                    double sumTrackDur = activeVideoTracksWithClips.Sum(t => t.Clips.Where(c => c.Duration > 0.01).Sum(c => c.Duration));
                    estimatedBytes += (videoKbps * 1000.0 / 8.0) * sumTrackDur;
                    detailParts.Add($"独立多轨封装 · {activeVideoTracksWithClips.Count}条视频轨");
                }
                else
                {
                    estimatedBytes += (videoKbps * 1000.0 / 8.0) * totalDuration;
                }
                var modeLabel = options.RateControl switch
                {
                    RateControlMode.Cbr => $"CBR {options.TargetBitrateMbps:0.#} Mbps",
                    RateControlMode.Vbr => $"VBR {options.TargetBitrateMbps:0.#}/{Math.Max(options.TargetBitrateMbps, options.MaxBitrateMbps):0.#} Mbps",
                    _ => $"CRF {options.CrfValue} (≈{videoKbps / 1000.0:0.#} Mbps)"
                };
                detailParts.Add(modeLabel);
            }

            if (options.TrackFilter != TrackExportFilter.VideoOnly && activeAudioTracks.Count > 0)
            {
                double audioKbps = options.AudioCodec == "flac" ? 850
                    : options.AudioCodec == "copy" ? EstimateSourceAudioKbps(activeAudioClips, assets)
                    : Math.Clamp(options.AudioBitrateKbps, 16, 512);
                int trackFactor = Math.Max(1, activeAudioTracks.Count(t => t.Clips.Count > 0));
                estimatedBytes += (audioKbps * 1000.0 / 8.0) * totalDuration * trackFactor;
                var aLabel = options.AudioCodec is "copy" ? "音频无损直拷" : options.AudioCodec == "flac" ? "FLAC无损" : $"音频{audioKbps:0}k";
                detailParts.Add($"{aLabel}×{trackFactor}");
            }

            estimatedBytes *= 1.02;
        }

        detailParts.Add($"时长 {MediaAsset.FormatTime(totalDuration)}");
        detailParts.Add($"{segmentCount} 段");

        return new ExportEstimate
        {
            EstimatedBytes = (long)Math.Round(estimatedBytes),
            TotalDurationSeconds = totalDuration,
            SegmentCount = segmentCount,
            SummaryText = $"≈ {MediaAsset.FormatBytes((long)Math.Round(estimatedBytes))}",
            DetailText = string.Join(" · ", detailParts)
        };
    }

    private static double EstimateSourceAudioKbps(List<TimelineClip> audioClips, IReadOnlyDictionary<string, MediaAsset> assets)
    {
        var first = audioClips.FirstOrDefault();
        if (first != null && assets.TryGetValue(first.AssetId, out var a))
        {
            var st = a.Streams.FirstOrDefault(s => s.Index == first.SourceStreamIndex);
            if (st != null && st.BitRate > 0) return st.BitRate / 1000.0;
        }
        return 192;
    }

    private static double EstimateCrfKbps(
        List<TimelineClip> clips,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options)
    {
        int w = options.TargetWidth ?? 1920;
        int h = options.TargetHeight ?? 1080;
        double fps = options.TargetFps ?? 30;

        var firstClip = clips.FirstOrDefault();
        if (firstClip != null && assets.TryGetValue(firstClip.AssetId, out var a) && a.PrimaryVideo != null)
        {
            if (!options.TargetWidth.HasValue) w = a.PrimaryVideo.Width;
            if (!options.TargetHeight.HasValue) h = a.PrimaryVideo.Height;
            if (!options.TargetFps.HasValue) fps = Math.Max(1, a.PrimaryVideo.Fps);
        }

        double pixelsPerSec = (double)w * h * fps;
        // Heuristic base bpp per codec
        double codecFactor = options.VideoCodec switch
        {
            "hevc" => 0.62,
            "av1" => 0.48,
            _ => 1.0
        };
        double crfScale = Math.Pow(2, (23 - options.CrfValue) / 6.0);
        double kbps = (pixelsPerSec * 0.08 * codecFactor * crfScale) / 1000.0;
        return Math.Clamp(kbps, 300, 120_000);
    }

    public async Task<List<string>> ExportAsync(
        IReadOnlyList<TimelineTrack> tracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        string outputPathOrPattern,
        IProgress<ExportProgressReport>? progress = null,
        CancellationToken ct = default,
        ProjectBaseline? baseline = null)
    {
        var outputFiles = new List<string>();
        var activeVideoTracks = GetActiveTracksByKind(tracks, TrackKind.Video);
        var activeAudioTracks = GetActiveTracksByKind(tracks, TrackKind.Audio);
        var activeSubTracks = GetActiveTracksByKind(tracks, TrackKind.Subtitle);

        var primaryVideoClips = GetPrimaryVideoClips(activeVideoTracks);
        var activeAudioClips = activeAudioTracks.SelectMany(t => t.Clips).Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart).ToList();

        bool audioOnly = options.TrackFilter == TrackExportFilter.AudioOnly;
        var baseSegments = audioOnly && primaryVideoClips.Count == 0
            ? activeAudioClips
            : (primaryVideoClips.Count > 0 ? primaryVideoClips : activeAudioClips);

        if (baseSegments.Count == 0)
            throw new InvalidOperationException("时间轴上没有可导出的有效片段。");

        var activeVideoTracksWithClips = activeVideoTracks.Where(t => t.Clips.Any(c => c.Duration > 0.01)).ToList();
        bool hasMultiTrackVideo = activeVideoTracksWithClips.Count > 1;

        // 1. True Separate Multi-Video-Stream Export (player-switchable, re-imports into 雀剪 as separate tracks!)
        if (!options.BatchSeparateSegments && !audioOnly && hasMultiTrackVideo &&
            options.MultiVideoMode == MultiVideoExportMode.SeparateTracks)
        {
            var extSep = string.IsNullOrWhiteSpace(options.ContainerFormat)
                ? "mkv"
                : options.ContainerFormat.TrimStart('.').ToLowerInvariant();
            var outDirSep = Path.GetDirectoryName(outputPathOrPattern) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(outDirSep);
            var finalSep = Path.Combine(outDirSep, $"{Path.GetFileNameWithoutExtension(outputPathOrPattern)}.{extSep}");

            await ExportMultiTrackSeparateStreamsAsync(activeVideoTracksWithClips, activeAudioTracks, activeSubTracks, assets, options, baseline, finalSep, progress, ct);
            outputFiles.Add(finalSep);
            return outputFiles;
        }

        // 2. True Multi-Track PiP Composite path in Encode mode when user chooses CompositePiP
        if (options.Mode == ExportMode.Encode && !options.BatchSeparateSegments && !audioOnly && hasMultiTrackVideo)
        {
            var extMulti = string.IsNullOrWhiteSpace(options.ContainerFormat)
                ? "mkv"
                : options.ContainerFormat.TrimStart('.').ToLowerInvariant();
            var outDirMulti = Path.GetDirectoryName(outputPathOrPattern) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(outDirMulti);
            var finalMulti = Path.Combine(outDirMulti, $"{Path.GetFileNameWithoutExtension(outputPathOrPattern)}.{extMulti}");

            await ExportMultiTrackCompositeAsync(activeVideoTracks, activeAudioTracks, assets, options, baseline, finalMulti, progress, ct);
            outputFiles.Add(finalMulti);
            return outputFiles;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), $"QueJian_Export_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var ext = string.IsNullOrWhiteSpace(options.ContainerFormat)
                ? (audioOnly ? "m4a" : "mkv")
                : options.ContainerFormat.TrimStart('.').ToLowerInvariant();

            var outDir = Path.GetDirectoryName(outputPathOrPattern) ?? Environment.CurrentDirectory;
            Directory.CreateDirectory(outDir);
            var outBaseName = Path.GetFileNameWithoutExtension(outputPathOrPattern);

            // Handle Audio-only direct export from a single audio track when no video clips exist
            if (options.BatchSeparateSegments)
            {
                for (int i = 0; i < baseSegments.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var seg = baseSegments[i];
                    var segOut = Path.Combine(outDir, $"{outBaseName}_{i + 1:D3}.{ext}");
                    double segIdx = i;
                    double total = baseSegments.Count;
                    var segProgress = new Progress<ExportProgressReport>(r =>
                    {
                        progress?.Report(new ExportProgressReport
                        {
                            Fraction = (segIdx + r.Fraction) / total,
                            Stage = $"批量导出第 {i + 1}/{baseSegments.Count} 段...",
                            SpeedText = r.SpeedText,
                            SizeText = r.SizeText
                        });
                    });

                    await ExportSingleSegmentAsync(seg, activeAudioTracks, activeSubTracks, assets, options, segOut, tempDir, segProgress, ct, baseline);
                    outputFiles.Add(segOut);
                }
                return outputFiles;
            }

            var finalOut = Path.Combine(outDir, $"{outBaseName}.{ext}");

            if (baseSegments.Count == 1)
            {
                await ExportSingleSegmentAsync(baseSegments[0], activeAudioTracks, activeSubTracks, assets, options, finalOut, tempDir, progress, ct, baseline);
                outputFiles.Add(finalOut);
                return outputFiles;
            }

            // Multi-segment export: render/cut each segment to temp file, then concat losslessly
            var tempSegments = new List<string>();
            for (int i = 0; i < baseSegments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var seg = baseSegments[i];
                var segTemp = Path.Combine(tempDir, $"seg_{i:D4}.{ext}");
                double segIdx = i;
                double total = baseSegments.Count;
                var segProgress = new Progress<ExportProgressReport>(r =>
                {
                    progress?.Report(new ExportProgressReport
                    {
                        Fraction = ((segIdx + r.Fraction) / total) * 0.90,
                        Stage = $"正在处理第 {i + 1}/{baseSegments.Count} 段...",
                        SpeedText = r.SpeedText,
                        SizeText = r.SizeText
                    });
                });

                await ExportSingleSegmentAsync(seg, activeAudioTracks, activeSubTracks, assets, options, segTemp, tempDir, segProgress, ct, baseline);
                tempSegments.Add(segTemp);
            }

            progress?.Report(new ExportProgressReport { Fraction = 0.92, Stage = "正在无损拼接所有片段..." });
            await ConcatFilesLosslessAsync(tempSegments, finalOut, tempDir, ct);
            progress?.Report(new ExportProgressReport { Fraction = 1.0, Stage = "导出完成" });
            outputFiles.Add(finalOut);
            return outputFiles;
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private async Task ExportSingleSegmentAsync(
        TimelineClip seg,
        IReadOnlyList<TimelineTrack> activeAudioTracks,
        IReadOnlyList<TimelineTrack> activeSubTracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        string outputPath,
        string tempDir,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct,
        ProjectBaseline? baseline)
    {
        if (!assets.TryGetValue(seg.AssetId, out var asset))
            throw new InvalidOperationException($"找不到片段素材：{seg.Label}");

        var matchingAudio = activeAudioTracks
            .SelectMany(t => t.Clips)
            .Where(c => c.TimelineEnd > seg.TimelineStart + 0.01 && c.TimelineStart < seg.TimelineEnd - 0.01)
            .ToList();

        var matchingSubs = activeSubTracks
            .SelectMany(t => t.Clips)
            .Where(c => c.TimelineEnd > seg.TimelineStart + 0.01 && c.TimelineStart < seg.TimelineEnd - 0.01)
            .ToList();

        // Still image clips must always be video-encoded with -loop 1
        if (asset.IsImage)
        {
            bool hasAnyAudio = activeAudioTracks.Any(t => t.Clips.Count > 0);
            await ExportImageSegmentAsync(seg, asset, matchingAudio, matchingSubs, assets, options, baseline, hasAnyAudio, outputPath, progress, ct);
            return;
        }

        bool canUseSmartCut = options.Mode == ExportMode.Lossless
                              && options.UseSmartCut
                              && options.TrackFilter != TrackExportFilter.AudioOnly
                              && asset.PrimaryVideo != null
                              && asset.Keyframes.Count > 0;

        if (canUseSmartCut)
        {
            bool startsOnKf = asset.Keyframes.Any(kf => Math.Abs(kf - seg.SourceIn) <= 0.04);
            if (!startsOnKf)
            {
                double nextKf = asset.Keyframes.FirstOrDefault(kf => kf > seg.SourceIn + 0.04 && kf < seg.SourceOut - 0.15);
                if (nextKf > 0)
                {
                    await ExportSmartCutSegmentAsync(seg, asset, nextKf, matchingAudio, matchingSubs, assets, options, outputPath, tempDir, progress, ct);
                    return;
                }
            }
        }

        if (options.Mode == ExportMode.Encode && seg.IsReversed && seg.SourceSpan > ReverseChunkThresholdSeconds)
        {
            progress?.Report(new ExportProgressReport { Fraction = 0.05, Stage = "正在分段安全倒放（音画同步防内存溢出）..." });
            bool keepAudio = options.TrackFilter != TrackExportFilter.VideoOnly && matchingAudio.Count > 0;
            string revVideoPath = await PrepareChunkedReversedClipAsync(asset, seg, includeAudio: false, tempDir, ct);
            var revAsset = new MediaAsset
            {
                Id = asset.Id,
                FilePath = revVideoPath,
                Duration = seg.SourceSpan,
                Streams = asset.Streams
            };
            var segCopy = seg.Clone();
            segCopy.SourceIn = 0;
            segCopy.SourceOut = seg.SourceSpan;
            segCopy.IsReversed = false;
            var newAssets = assets.ToDictionary(kv => kv.Key, kv => kv.Value);
            newAssets[asset.Id] = revAsset;

            var revAudioClips = new List<TimelineClip>();
            if (keepAudio)
            {
                foreach (var ac in matchingAudio)
                {
                    if (!assets.TryGetValue(ac.AssetId, out var aAsset)) continue;
                    string revAPath = await PrepareChunkedReversedClipAsync(aAsset, ac, includeAudio: true, tempDir, ct);
                    var aId = $"rev_a_{Guid.NewGuid():N}";
                    newAssets[aId] = new MediaAsset
                    {
                        Id = aId,
                        FilePath = revAPath,
                        Duration = ac.SourceSpan,
                        Streams = new List<MediaStreamInfo> { new() { Index = 0, Kind = StreamKind.Audio, CodecName = "pcm_s16le" } }
                    };
                    var acCopy = ac.Clone();
                    acCopy.AssetId = aId;
                    acCopy.SourceStreamIndex = 0;
                    acCopy.SourceIn = 0;
                    acCopy.SourceOut = ac.SourceSpan;
                    acCopy.IsReversed = false;
                    revAudioClips.Add(acCopy);
                }
            }

            await RunSegmentFfmpegAsync(segCopy, revAsset, revAudioClips, matchingSubs, newAssets, options, baseline, outputPath, progress, ct);
            return;
        }

        await RunSegmentFfmpegAsync(seg, asset, matchingAudio, matchingSubs, assets, options, baseline, outputPath, progress, ct);
    }

    private async Task ExportImageSegmentAsync(
        TimelineClip seg,
        MediaAsset asset,
        List<TimelineClip> matchingAudio,
        List<TimelineClip> matchingSubs,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        ProjectBaseline? baseline,
        bool activeAudioTracks_hasAny,
        string outputPath,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var vStream = asset.PrimaryVideo;
        int srcW = Math.Max(2, vStream?.Width ?? baseline?.Width ?? 1920);
        int srcH = Math.Max(2, vStream?.Height ?? baseline?.Height ?? 1080);

        int canvasW = Even(options.TargetWidth ?? baseline?.Width ?? srcW);
        int canvasH = Even(options.TargetHeight ?? baseline?.Height ?? srcH);
        double outFps = options.TargetFps ?? (baseline?.Fps > 0 ? baseline.Fps : 30.0);

        var sb = new StringBuilder("-y ");
        sb.Append($"-loop 1 -framerate {outFps.ToString("0.###", CultureInfo.InvariantCulture)} -t {FmtSec(seg.Duration)} -i \"{asset.FilePath}\" ");

        int nextInput = 1;
        var extraAudioMaps = new List<string>();
        bool videoOnly = options.TrackFilter == TrackExportFilter.VideoOnly;
        if (!videoOnly)
        {
            foreach (var ac in matchingAudio)
            {
                if (!assets.TryGetValue(ac.AssetId, out var aAsset)) continue;
                double offset = Math.Max(0, seg.TimelineStart - ac.TimelineStart);
                double srcStart = ac.SourceIn + offset;
                double dur = Math.Min(seg.Duration, ac.SourceOut - srcStart);
                if (dur <= 0.01) continue;
                sb.Append($"-ss {FmtSec(srcStart)} -t {FmtSec(dur)} -i \"{aAsset.FilePath}\" ");
                extraAudioMaps.Add($"-map {nextInput}:{ac.SourceStreamIndex}");
                nextInput++;
            }
        }

        // If no overlapping audio and not video-only, generate silent audio track if timeline has other audio clips so concat stays clean
        bool hasAudio = extraAudioMaps.Count > 0;
        bool needSilentAudio = !hasAudio && !videoOnly && activeAudioTracks_hasAny;
        if (needSilentAudio)
        {
            sb.Append($"-f lavfi -t {FmtSec(seg.Duration)} -i anullsrc=channel_layout=stereo:sample_rate=48000 ");
            extraAudioMaps.Add($"-map {nextInput}:a");
            hasAudio = true;
        }

        var fc = BuildAspectPreservingFilter(srcW, srcH, canvasW, canvasH, outFps, seg, applySpeed: false);
        sb.Append($"-filter_complex \"{fc}\" -map \"[vout]\" ");
        if (hasAudio)
            sb.Append(string.Join(" ", extraAudioMaps)).Append(' ');

        var vCodec = options.Mode == ExportMode.Encode ? ResolveEncoderName(options)
            : (options.EncoderBackend == EncoderBackend.GpuNvenc ? "h264_nvenc" : "libx264");
        sb.Append($"-c:v {vCodec} ");
        if (vCodec.EndsWith("nvenc"))
            sb.Append("-preset p4 -rc vbr -cq 19 -b:v 0 ");
        else
            sb.Append("-preset fast -crf 19 ");

        if (hasAudio)
        {
            var audioEdit = matchingAudio.FirstOrDefault();
            var af = audioEdit != null
                ? BuildAudioFilterChain(audioEdit.SpeedFactor, audioEdit.VolumeDb, audioEdit.FadeInSeconds, audioEdit.FadeOutSeconds, seg.Duration)
                : "";
            if (!string.IsNullOrEmpty(af))
                sb.Append($"-af \"{af}\" ");
            sb.Append($"-c:a aac -b:a {Math.Clamp(options.AudioBitrateKbps, 64, 512)}k ");
        }
        else
            sb.Append("-an ");

        sb.Append($"-t {FmtSec(seg.Duration)} ");
        if (ext is "mp4" or "mov") sb.Append("-movflags +faststart ");
        sb.Append($"\"{outputPath}\"");

        await RunFfmpegAsync(ffmpeg, sb.ToString(), seg.Duration, progress, ct);
    }

    private static (string filter, int outW, int outH) BuildCropInfo(TimelineClip clip, int srcW, int srcH)
    {
        double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
        double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
        double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
        double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;

        if (cL < 0.0005 && cR < 0.0005 && cT < 0.0005 && cB < 0.0005)
            return ("", srcW, srcH);

        double wRatio = Math.Max(0.02, 1.0 - cL - cR);
        double hRatio = Math.Max(0.02, 1.0 - cT - cB);
        int cw = Even(Math.Max(2, (int)Math.Round(srcW * wRatio)));
        int ch = Even(Math.Max(2, (int)Math.Round(srcH * hRatio)));
        int cx = Math.Clamp((int)Math.Round(srcW * cL), 0, Math.Max(0, srcW - cw));
        int cy = Math.Clamp((int)Math.Round(srcH * cT), 0, Math.Max(0, srcH - ch));
        return ($"crop={cw}:{ch}:{cx}:{cy}", cw, ch);
    }

    private static string BuildAspectPreservingFilter(
        int srcW,
        int srcH,
        int canvasW,
        int canvasH,
        double outFps,
        TimelineClip clip,
        bool applySpeed)
    {
        srcW = Math.Max(2, srcW);
        srcH = Math.Max(2, srcH);
        canvasW = Even(canvasW);
        canvasH = Even(canvasH);

        var preFilters = new List<string>();
        if (applySpeed && clip.IsReversed)
            preFilters.Add("reverse");
        if (applySpeed && clip.HasCustomSpeed)
        {
            preFilters.Add($"setpts=PTS/{clip.SpeedFactor.ToString("0.######", CultureInfo.InvariantCulture)}");
        }

        var (cropFilter, cropW, cropH) = BuildCropInfo(clip, srcW, srcH);
        if (!string.IsNullOrEmpty(cropFilter))
            preFilters.Add(cropFilter);

        if (clip.FlipHorizontal) preFilters.Add("hflip");
        if (clip.FlipVertical) preFilters.Add("vflip");

        double normRot = ((clip.RotationDegrees % 360.0) + 360.0) % 360.0;
        bool isExact90 = Math.Abs(normRot - 90.0) < 0.05;
        bool isExact180 = Math.Abs(normRot - 180.0) < 0.05;
        bool isExact270 = Math.Abs(normRot - 270.0) < 0.05;
        bool isExact0 = normRot < 0.05 || normRot > 359.95;

        if (isExact90) preFilters.Add("transpose=1");
        else if (isExact180) preFilters.Add("hflip,vflip");
        else if (isExact270) preFilters.Add("transpose=2");

        int effW = (isExact90 || isExact270) ? cropH : cropW;
        int effH = (isExact90 || isExact270) ? cropW : cropH;

        double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
        double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
        double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
        double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;

        // Compute fitScale against UNCROPPED base size so preview and export match pixel-for-pixel!
        int baseEffW = (isExact90 || isExact270) ? srcH : srcW;
        int baseEffH = (isExact90 || isExact270) ? srcW : srcH;
        double fitScale = clip.FitCover
            ? Math.Max((double)canvasW / baseEffW, (double)canvasH / baseEffH)
            : Math.Min((double)canvasW / baseEffW, (double)canvasH / baseEffH);
        double scaleX = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0);
        double scaleY = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0);

        int scaledW = Even(Math.Max(2, (int)Math.Round(effW * fitScale * scaleX)));
        int scaledH = Even(Math.Max(2, (int)Math.Round(effH * fitScale * scaleY)));

        int boxW = scaledW;
        int boxH = scaledH;
        string rotatePost = "";
        double rad = clip.RotationDegrees * Math.PI / 180.0;
        if (!isExact0 && !isExact90 && !isExact180 && !isExact270)
        {
            double absCos = Math.Abs(Math.Cos(rad));
            double absSin = Math.Abs(Math.Sin(rad));
            boxW = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absCos + scaledH * absSin)));
            boxH = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absSin + scaledH * absCos)));
            string radStr = rad.ToString("0.######", CultureInfo.InvariantCulture);
            rotatePost = $",format=rgba,rotate={radStr}:ow=rotw({radStr}):oh=roth({radStr}):c=0x00000000";
        }

        double flipX = clip.FlipHorizontal ? -1.0 : 1.0;
        double flipY = clip.FlipVertical ? -1.0 : 1.0;
        double localOffX = (cL - cR) * 0.5 * srcW * fitScale * scaleX * flipX;
        double localOffY = (cT - cB) * 0.5 * srcH * fitScale * scaleY * flipY;
        double shiftX = localOffX * Math.Cos(rad) - localOffY * Math.Sin(rad);
        double shiftY = localOffX * Math.Sin(rad) + localOffY * Math.Cos(rad);

        int ox = (int)Math.Round((canvasW - boxW) / 2.0 + (clip.PositionXPercent / 100.0) * canvasW + shiftX);
        int oy = (int)Math.Round((canvasH - boxH) / 2.0 + (clip.PositionYPercent / 100.0) * canvasH + shiftY);

        var postFg = new List<string>();
        bool needsAlpha = !string.IsNullOrEmpty(rotatePost) || clip.OpacityPercent < 99.95 || clip.VideoFadeInSeconds > 0.01 || clip.VideoFadeOutSeconds > 0.01;
        if (needsAlpha)
        {
            if (string.IsNullOrEmpty(rotatePost)) postFg.Add("format=rgba");
            if (clip.OpacityPercent < 99.95)
            {
                double alpha = Math.Clamp(clip.OpacityPercent / 100.0, 0.0, 1.0);
                postFg.Add($"colorchannelmixer=aa={alpha.ToString("0.###", CultureInfo.InvariantCulture)}");
            }
            if (clip.VideoFadeInSeconds > 0.01)
            {
                double fi = Math.Min(clip.VideoFadeInSeconds, Math.Max(0.01, clip.Duration));
                postFg.Add($"fade=t=in:st=0:d={fi.ToString("0.###", CultureInfo.InvariantCulture)}:alpha=1");
            }
            if (clip.VideoFadeOutSeconds > 0.01 && clip.Duration > 0.02)
            {
                double fo = Math.Min(clip.VideoFadeOutSeconds, clip.Duration);
                double st = Math.Max(0, clip.Duration - fo);
                postFg.Add($"fade=t=out:st={st.ToString("0.###", CultureInfo.InvariantCulture)}:d={fo.ToString("0.###", CultureInfo.InvariantCulture)}:alpha=1");
            }
        }

        var fpsStr = outFps.ToString("0.###", CultureInfo.InvariantCulture);
        var preChain = preFilters.Count > 0 ? string.Join(",", preFilters) + "," : "";
        var postChain = postFg.Count > 0 ? "," + string.Join(",", postFg) : "";
        return $"color=c=black:s={canvasW}x{canvasH}:r={fpsStr}[bg];" +
               $"[0:v]{preChain}scale={scaledW}:{scaledH}:flags=lanczos,setsar=1,fps={fpsStr}{rotatePost}{postChain}[fg];" +
               $"[bg][fg]overlay=x={ox}:y={oy}:shortest=1,format=yuv420p[vout]";
    }

    /// <summary>
    /// True Separate Multi-Video-Stream Export:
    /// Muxes each active video track as its own independent video stream (V1=default, V2/V3=non-default switchable)
    /// plus independent audio and subtitle streams into a single MKV/MP4/MOV container!
    /// Total duration equals max(TimelineEnd), NEVER the sum of tracks.
    /// </summary>
    private async Task ExportMultiTrackSeparateStreamsAsync(
        List<TimelineTrack> activeVideoTracksWithClips,
        List<TimelineTrack> activeAudioTracks,
        List<TimelineTrack> activeSubTracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        ProjectBaseline? baseline,
        string outputPath,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var tempDir = Path.Combine(Path.GetTempPath(), $"QueJian_MultiSep_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var videoTrackOutputs = new List<(string path, string title, double startOffset)>();
            var audioTrackOutputs = new List<(string path, string title, double startOffset)>();
            var subTrackOutputs = new List<(string path, string title)>();

            // Bottom-to-top ordering so V1 becomes stream #0 (default), V2 becomes stream #1, etc.
            var orderedVideoTracks = activeVideoTracksWithClips.AsEnumerable().Reverse().ToList();
            int totalWork = orderedVideoTracks.Count +
                            (options.TrackFilter != TrackExportFilter.VideoOnly ? activeAudioTracks.Count(t => t.Clips.Count > 0) : 0) +
                            1;
            int doneWork = 0;

            for (int vi = 0; vi < orderedVideoTracks.Count; vi++)
            {
                ct.ThrowIfCancellationRequested();
                var tr = orderedVideoTracks[vi];
                var clips = tr.Clips.Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart).ToList();
                if (clips.Count == 0) continue;

                progress?.Report(new ExportProgressReport
                {
                    Fraction = (double)doneWork / totalWork,
                    Stage = $"处理独立视频轨 {vi + 1}/{orderedVideoTracks.Count}：{tr.Name}..."
                });

                double trackOffset = clips[0].TimelineStart;
                var segFiles = new List<string>();
                for (int ci = 0; ci < clips.Count; ci++)
                {
                    var clip = clips[ci];
                    if (!assets.TryGetValue(clip.AssetId, out var asset)) continue;
                    string segFile = Path.Combine(tempDir, $"v_{vi}_{ci}.mkv");

                    var vStreamForLossless = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex) ?? asset.PrimaryVideo;
                    bool hasCrop = clip.CropLeftPercent > 0.05 || clip.CropRightPercent > 0.05 ||
                                   clip.CropTopPercent > 0.05 || clip.CropBottomPercent > 0.05;
                    bool onlyLosslessVideoOps =
                        !asset.IsImage &&
                        !clip.FitCover && !clip.FlipHorizontal && !clip.FlipVertical &&
                        clip.BlendMode == ClipBlendMode.Normal &&
                        Math.Abs(clip.ScaleXPercent - 100.0) <= 0.05 &&
                        Math.Abs(clip.ScaleYPercent - 100.0) <= 0.05 &&
                        Math.Abs(clip.PositionXPercent) <= 0.05 &&
                        Math.Abs(clip.PositionYPercent) <= 0.05 &&
                        clip.OpacityPercent >= 99.95 &&
                        clip.VideoFadeInSeconds <= 0.01 && clip.VideoFadeOutSeconds <= 0.01 &&
                        IsExactRightAngle(clip.RotationDegrees, out _) &&
                        (!hasCrop || SupportsLosslessCrop(vStreamForLossless)) &&
                        !clip.HasCustomSpeed &&
                        !clip.IsReversed;

                    bool mustEncode = options.Mode == ExportMode.Encode || !onlyLosslessVideoOps;

                    if (!mustEncode)
                    {
                        BuildLosslessStreamTransformArgs(clip, vStreamForLossless, out var llInPre, out var llBsf, out var llMeta);
                        var vArgs = $"-y {llInPre}-ss {FmtSec(clip.SourceIn)} -i \"{asset.FilePath}\" -t {FmtSec(clip.SourceSpan)} " +
                                    $"-map 0:{clip.SourceStreamIndex} -an -sn -c:v copy {llBsf}{llMeta}-avoid_negative_ts make_zero \"{segFile}\"";
                        await RunFfmpegAsync(ffmpeg, vArgs, clip.SourceSpan, null, ct);
                    }
                    else
                    {
                        string srcPath = asset.FilePath;
                        double srcIn = clip.SourceIn;
                        double srcSpan = clip.SourceSpan;
                        bool alreadyReversed = false;

                        if (!asset.IsImage && clip.IsReversed && clip.SourceSpan > ReverseChunkThresholdSeconds)
                        {
                            srcPath = await PrepareChunkedReversedClipAsync(asset, clip, includeAudio: false, tempDir, ct);
                            srcIn = 0;
                            alreadyReversed = true;
                        }

                        var vs = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex) ?? asset.PrimaryVideo;
                        int srcW = Math.Max(2, vs?.Width ?? baseline?.Width ?? 1920);
                        int srcH = Math.Max(2, vs?.Height ?? baseline?.Height ?? 1080);
                        int canvasW = Even(options.TargetWidth ?? srcW);
                        int canvasH = Even(options.TargetHeight ?? srcH);
                        double fps = options.TargetFps ?? (vs?.Fps > 0 ? vs.Fps : 30.0);

                        var fakeClip = clip.Clone();
                        if (alreadyReversed) fakeClip.IsReversed = false;
                        var fc = BuildAspectPreservingFilter(srcW, srcH, canvasW, canvasH, fps, fakeClip, applySpeed: !asset.IsImage);

                        var vCodec = ResolveEncoderName(options);
                        var encArgs = BuildVideoEncoderArgs(vCodec, options);
                        string inArg = asset.IsImage
                            ? $"-loop 1 -framerate {fps.ToString("0.###", CultureInfo.InvariantCulture)} -t {FmtSec(clip.Duration)} -i \"{srcPath}\""
                            : $"-ss {FmtSec(srcIn)} -t {FmtSec(srcSpan)} -i \"{srcPath}\"";
                        string args = $"-y {inArg} -filter_complex \"{fc}\" -map \"[vout]\" -an -sn {encArgs} -pix_fmt yuv420p \"{segFile}\"";
                        try
                        {
                            await RunFfmpegAsync(ffmpeg, args, clip.Duration, null, ct);
                        }
                        catch when (vCodec.EndsWith("nvenc"))
                        {
                            var cpuOpt = new ExportOptions
                            {
                                Mode = options.Mode,
                                EncoderBackend = EncoderBackend.CpuSoftware,
                                VideoCodec = options.VideoCodec,
                                RateControl = options.RateControl,
                                TargetBitrateMbps = options.TargetBitrateMbps,
                                MaxBitrateMbps = options.MaxBitrateMbps,
                                CrfValue = options.CrfValue,
                                Preset = options.Preset
                            };
                            var cpuArgs = BuildVideoEncoderArgs(ResolveEncoderName(cpuOpt), cpuOpt);
                            args = $"-y {inArg} -filter_complex \"{fc}\" -map \"[vout]\" -an -sn {cpuArgs} -pix_fmt yuv420p \"{segFile}\"";
                            await RunFfmpegAsync(ffmpeg, args, clip.Duration, null, ct);
                        }
                    }

                    if (File.Exists(segFile)) segFiles.Add(segFile);
                }

                if (segFiles.Count > 0)
                {
                    string mergedV = Path.Combine(tempDir, $"track_v_{vi}.mkv");
                    await ConcatFilesLosslessAsync(segFiles, mergedV, tempDir, ct);
                    videoTrackOutputs.Add((mergedV, tr.Name, trackOffset));
                }
                doneWork++;
            }

            if (options.TrackFilter != TrackExportFilter.VideoOnly)
            {
                var aTracks = activeAudioTracks.Where(t => t.Clips.Any(c => c.Duration > 0.01)).ToList();
                for (int ai = 0; ai < aTracks.Count; ai++)
                {
                    ct.ThrowIfCancellationRequested();
                    var tr = aTracks[ai];
                    var clips = tr.Clips.Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart).ToList();
                    progress?.Report(new ExportProgressReport
                    {
                        Fraction = (double)doneWork / totalWork,
                        Stage = $"处理独立音轨 {ai + 1}/{aTracks.Count}：{tr.Name}..."
                    });

                    double trackOffset = clips[0].TimelineStart;
                    var aSegs = new List<string>();
                    for (int ci = 0; ci < clips.Count; ci++)
                    {
                        var clip = clips[ci];
                        if (!assets.TryGetValue(clip.AssetId, out var asset)) continue;
                        string segFile = Path.Combine(tempDir, $"a_{ai}_{ci}.mka");

                        string srcPath = asset.FilePath;
                        double srcIn = clip.SourceIn;
                        bool alreadyRev = false;
                        if (clip.IsReversed && clip.SourceSpan > ReverseChunkThresholdSeconds)
                        {
                            srcPath = await PrepareChunkedReversedClipAsync(asset, clip, includeAudio: true, tempDir, ct);
                            srcIn = 0;
                            alreadyRev = true;
                        }

                        var af = BuildAudioFilterChain(clip.SpeedFactor, clip.VolumeDb, clip.FadeInSeconds, clip.FadeOutSeconds, clip.Duration, clip.IsReversed && !alreadyRev);
                        bool needAudioEncode = options.Mode == ExportMode.Encode || !string.IsNullOrEmpty(af);

                        string aArgs;
                        if (!needAudioEncode)
                        {
                            aArgs = $"-y -ss {FmtSec(srcIn)} -i \"{srcPath}\" -t {FmtSec(clip.SourceSpan)} -map 0:{clip.SourceStreamIndex} -vn -sn -c:a copy \"{segFile}\"";
                        }
                        else
                        {
                            int aKbps = Math.Clamp(options.AudioBitrateKbps, 16, 512);
                            string aCodec = options.AudioCodec.ToLowerInvariant();
                            if (aCodec == "copy") aCodec = "aac";
                            string aEnc = aCodec switch
                            {
                                "flac" => "-c:a flac",
                                "mp3" => $"-c:a libmp3lame -b:a {Math.Min(aKbps, 320)}k",
                                "opus" => $"-c:a libopus -b:a {aKbps}k",
                                _ => $"-c:a aac -b:a {aKbps}k"
                            };
                            string afArg = string.IsNullOrEmpty(af) ? "" : $"-af \"{af}\"";
                            aArgs = $"-y -ss {FmtSec(srcIn)} -t {FmtSec(clip.SourceSpan)} -i \"{srcPath}\" -map 0:{clip.SourceStreamIndex} -vn -sn {afArg} {aEnc} \"{segFile}\"";
                        }
                        await RunFfmpegAsync(ffmpeg, aArgs, clip.Duration, null, ct);
                        if (File.Exists(segFile)) aSegs.Add(segFile);
                    }

                    if (aSegs.Count > 0)
                    {
                        string mergedA = Path.Combine(tempDir, $"track_a_{ai}.mka");
                        await ConcatFilesLosslessAsync(aSegs, mergedA, tempDir, ct);
                        audioTrackOutputs.Add((mergedA, tr.Name, trackOffset));
                    }
                    doneWork++;
                }
            }

            if (options.TrackFilter == TrackExportFilter.All && ext is "mkv" or "mp4" or "mov")
            {
                var sTracks = activeSubTracks.Where(t => t.Clips.Any(c => c.Duration > 0.01)).ToList();
                for (int si = 0; si < sTracks.Count; si++)
                {
                    var tr = sTracks[si];
                    var firstSub = tr.Clips.FirstOrDefault();
                    if (firstSub == null || !assets.TryGetValue(firstSub.AssetId, out var asset)) continue;
                    string sFile = Path.Combine(tempDir, $"track_s_{si}.mkv");
                    var sArgs = $"-y -ss {FmtSec(firstSub.SourceIn)} -t {FmtSec(firstSub.SourceSpan)} -i \"{asset.FilePath}\" -map 0:{firstSub.SourceStreamIndex} -vn -an -c:s copy \"{sFile}\"";
                    try
                    {
                        await RunFfmpegAsync(ffmpeg, sArgs, firstSub.SourceSpan, null, ct);
                        if (File.Exists(sFile)) subTrackOutputs.Add((sFile, tr.Name));
                    }
                    catch { /* Skip incompatible subtitle track cleanly */ }
                }
            }

            if (videoTrackOutputs.Count == 0)
                throw new InvalidOperationException("独立多轨封装未生成任何有效视频流。");

            // Final single lossless mux combining all independent streams!
            progress?.Report(new ExportProgressReport { Fraction = 0.90, Stage = "正在无损封装全部独立视频轨/音轨/字幕..." });
            var mux = new StringBuilder("-y ");
            int inIdx = 0;
            var mapSb = new StringBuilder();
            var metaSb = new StringBuilder();

            for (int i = 0; i < videoTrackOutputs.Count; i++)
            {
                var vt = videoTrackOutputs[i];
                if (vt.startOffset > 0.05) mux.Append($"-itsoffset {FmtSec(vt.startOffset)} ");
                mux.Append($"-i \"{vt.path}\" ");
                mapSb.Append($"-map {inIdx}:v:0 ");
                var safeTitle = vt.title.Replace("\"", "'");
                metaSb.Append($"-metadata:s:v:{i} title=\"{safeTitle}\" ");
                metaSb.Append(i == 0 ? $"-disposition:v:{i} default " : $"-disposition:v:{i} 0 ");
                inIdx++;
            }

            for (int j = 0; j < audioTrackOutputs.Count; j++)
            {
                var at = audioTrackOutputs[j];
                if (at.startOffset > 0.05) mux.Append($"-itsoffset {FmtSec(at.startOffset)} ");
                mux.Append($"-i \"{at.path}\" ");
                mapSb.Append($"-map {inIdx}:a:0 ");
                var safeTitle = at.title.Replace("\"", "'");
                metaSb.Append($"-metadata:s:a:{j} title=\"{safeTitle}\" ");
                metaSb.Append(j == 0 ? $"-disposition:a:{j} default " : $"-disposition:a:{j} 0 ");
                inIdx++;
            }

            for (int k = 0; k < subTrackOutputs.Count; k++)
            {
                var st = subTrackOutputs[k];
                mux.Append($"-i \"{st.path}\" ");
                mapSb.Append($"-map {inIdx}:s:0 ");
                var safeTitle = st.title.Replace("\"", "'");
                metaSb.Append($"-metadata:s:s:{k} title=\"{safeTitle}\" ");
                inIdx++;
            }

            string sCodec = (ext == "mp4" && subTrackOutputs.Count > 0) ? "-c:s mov_text" : "-c:s copy";
            string fastStart = ext is "mp4" or "mov" ? "-movflags +faststart" : "";
            mux.Append($"{mapSb}{metaSb}-c:v copy -c:a copy {sCodec} {fastStart} \"{outputPath}\"");

            await RunFfmpegAsync(ffmpeg, mux.ToString(), 0, null, ct);
            progress?.Report(new ExportProgressReport { Fraction = 1.0, Stage = $"独立多轨封装完成（共 {videoTrackOutputs.Count} 条视频轨）" });
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string BuildVideoEncoderArgs(string vCodec, ExportOptions options)
    {
        var sb = new StringBuilder($"-c:v {vCodec} ");
        int targetKbps = Math.Max(200, (int)Math.Round(options.TargetBitrateMbps * 1000.0));
        int maxKbps = Math.Max(targetKbps, (int)Math.Round(options.MaxBitrateMbps * 1000.0));
        if (vCodec.EndsWith("nvenc"))
        {
            var nvPreset = options.Preset switch { "ultrafast" => "p1", "fast" => "p4", "medium" => "p5", "slow" => "p6", _ => "p4" };
            sb.Append($"-preset {nvPreset} ");
            switch (options.RateControl)
            {
                case RateControlMode.Cbr: sb.Append($"-rc cbr -b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k"); break;
                case RateControlMode.Vbr: sb.Append($"-rc vbr -b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k"); break;
                default: sb.Append($"-rc vbr -cq {options.CrfValue} -b:v 0"); break;
            }
        }
        else
        {
            sb.Append($"-preset {options.Preset} ");
            switch (options.RateControl)
            {
                case RateControlMode.Cbr: sb.Append($"-b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k"); break;
                case RateControlMode.Vbr: sb.Append($"-b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k"); break;
                default: sb.Append($"-crf {options.CrfValue}"); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Memory-safe chunked reverse for long clips (>20s): splits [SourceIn, SourceOut] into 15s chunks,
    /// reverses each chunk independently in reverse chronological order, then concatenates losslessly.
    /// Prevents FFmpeg reverse filter OOM crashes!
    /// </summary>
    private async Task<string> PrepareChunkedReversedClipAsync(
        MediaAsset asset,
        TimelineClip clip,
        bool includeAudio,
        string tempDir,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var chunkFiles = new List<string>();
        double end = clip.SourceOut;
        int idx = 0;

        while (end > clip.SourceIn + 0.02)
        {
            ct.ThrowIfCancellationRequested();
            double start = Math.Max(clip.SourceIn, end - ReverseChunkDurationSeconds);
            double dur = end - start;
            string chunkOut = Path.Combine(tempDir, $"rev_chunk_{Guid.NewGuid():N}_{idx:D3}.mkv");

            string args;
            if (includeAudio)
            {
                args = $"-y -ss {FmtSec(start)} -t {FmtSec(dur)} -i \"{asset.FilePath}\" -map 0:{clip.SourceStreamIndex} -vn -af \"areverse\" -c:a pcm_s16le \"{chunkOut}\"";
            }
            else
            {
                args = $"-y -ss {FmtSec(start)} -t {FmtSec(dur)} -i \"{asset.FilePath}\" -map 0:{clip.SourceStreamIndex} -an -vf \"reverse\" -c:v libx264 -preset ultrafast -crf 16 -pix_fmt yuv420p \"{chunkOut}\"";
            }

            await RunFfmpegAsync(ffmpeg, args, dur, null, ct);
            if (File.Exists(chunkOut)) chunkFiles.Add(chunkOut);
            end = start;
            idx++;
        }

        string merged = Path.Combine(tempDir, $"rev_merged_{Guid.NewGuid():N}.mkv");
        await ConcatFilesLosslessAsync(chunkFiles, merged, tempDir, ct);
        return merged;
    }

    /// <summary>
    /// True Multi-Track Picture-in-Picture (PiP) timeline compositing:
    /// composites active video tracks from bottom layer to top layer (index 0 on top) with
    /// full per-clip transform, independent X/Y scale, flip, rotation, opacity, alpha fades, and mixed audio.
    /// </summary>
    private async Task ExportMultiTrackCompositeAsync(
        List<TimelineTrack> activeVideoTracks,
        List<TimelineTrack> activeAudioTracks,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        ProjectBaseline? baseline,
        string outputPath,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        bool videoOnly = options.TrackFilter == TrackExportFilter.VideoOnly;

        var videoEntries = new List<(TimelineClip clip, MediaAsset asset)>();
        for (int ti = activeVideoTracks.Count - 1; ti >= 0; ti--)
        {
            var sorted = activeVideoTracks[ti].Clips.Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart);
            foreach (var c in sorted)
            {
                if (assets.TryGetValue(c.AssetId, out var a))
                    videoEntries.Add((c, a));
            }
        }

        var audioEntries = new List<(TimelineClip clip, MediaAsset asset)>();
        if (!videoOnly)
        {
            foreach (var tr in activeAudioTracks)
            {
                foreach (var c in tr.Clips.Where(c => c.Duration > 0.01).OrderBy(c => c.TimelineStart))
                {
                    if (assets.TryGetValue(c.AssetId, out var a))
                        audioEntries.Add((c, a));
                }
            }
        }

        if (videoEntries.Count == 0)
            throw new InvalidOperationException("多轨合成未找到可导出的视频/图片片段。");

        double totalDur = videoEntries.Max(e => e.clip.TimelineEnd);
        if (audioEntries.Count > 0)
            totalDur = Math.Max(totalDur, audioEntries.Max(e => e.clip.TimelineEnd));
        if (baseline?.CustomDurationSeconds is > 0.05)
            totalDur = baseline.CustomDurationSeconds.Value;

        var firstVideoStream = videoEntries[0].asset.PrimaryVideo;
        int canvasW = Even(options.TargetWidth ?? baseline?.Width ?? firstVideoStream?.Width ?? 1920);
        int canvasH = Even(options.TargetHeight ?? baseline?.Height ?? firstVideoStream?.Height ?? 1080);
        double outFps = options.TargetFps ?? (baseline?.Fps > 0 ? baseline.Fps : (firstVideoStream?.Fps > 0 ? firstVideoStream.Fps : 30.0));
        var fpsStr = outFps.ToString("0.###", CultureInfo.InvariantCulture);

        var sb = new StringBuilder("-y ");
        var fc = new StringBuilder();
        fc.Append($"color=c=black:s={canvasW}x{canvasH}:r={fpsStr}:d={FmtSec(totalDur)}[base0];");

        int inputIdx = 0;
        string prevLabel = "base0";

        for (int i = 0; i < videoEntries.Count; i++)
        {
            var (clip, asset) = videoEntries[i];
            if (asset.IsImage)
                sb.Append($"-loop 1 -framerate {fpsStr} -t {FmtSec(clip.Duration)} -i \"{asset.FilePath}\" ");
            else
                sb.Append($"-ss {FmtSec(clip.SourceIn)} -t {FmtSec(clip.SourceSpan)} -i \"{asset.FilePath}\" ");

            var vStream = asset.Streams.FirstOrDefault(s => s.Index == clip.SourceStreamIndex) ?? asset.PrimaryVideo;
            int srcW = Math.Max(2, vStream?.Width ?? canvasW);
            int srcH = Math.Max(2, vStream?.Height ?? canvasH);

            var chain = new List<string>();
            if (!asset.IsImage && clip.IsReversed)
                chain.Add("reverse");
            if (!asset.IsImage && clip.HasCustomSpeed)
                chain.Add($"setpts=PTS/{clip.SpeedFactor.ToString("0.######", CultureInfo.InvariantCulture)}");

            var (cropFilter, cropW, cropH) = BuildCropInfo(clip, srcW, srcH);
            if (!string.IsNullOrEmpty(cropFilter))
                chain.Add(cropFilter);

            if (clip.FlipHorizontal) chain.Add("hflip");
            if (clip.FlipVertical) chain.Add("vflip");

            double normRot = ((clip.RotationDegrees % 360.0) + 360.0) % 360.0;
            bool isExact90 = Math.Abs(normRot - 90.0) < 0.05;
            bool isExact180 = Math.Abs(normRot - 180.0) < 0.05;
            bool isExact270 = Math.Abs(normRot - 270.0) < 0.05;
            bool isExact0 = normRot < 0.05 || normRot > 359.95;

            if (isExact90) chain.Add("transpose=1");
            else if (isExact180) chain.Add("hflip,vflip");
            else if (isExact270) chain.Add("transpose=2");

            int effW = (isExact90 || isExact270) ? cropH : cropW;
            int effH = (isExact90 || isExact270) ? cropW : cropH;

            double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
            double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
            double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
            double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;

            int baseEffW = (isExact90 || isExact270) ? srcH : srcW;
            int baseEffH = (isExact90 || isExact270) ? srcW : srcH;
            double fitScale = clip.FitCover
                ? Math.Max((double)canvasW / baseEffW, (double)canvasH / baseEffH)
                : Math.Min((double)canvasW / baseEffW, (double)canvasH / baseEffH);
            double scaleX = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0);
            double scaleY = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0);
            int scaledW = Even(Math.Max(2, (int)Math.Round(effW * fitScale * scaleX)));
            int scaledH = Even(Math.Max(2, (int)Math.Round(effH * fitScale * scaleY)));

            int boxW = scaledW;
            int boxH = scaledH;
            chain.Add($"scale={scaledW}:{scaledH}:flags=lanczos");
            chain.Add("setsar=1");
            chain.Add($"fps={fpsStr}");
            chain.Add("format=rgba");

            double rad = clip.RotationDegrees * Math.PI / 180.0;
            if (!isExact0 && !isExact90 && !isExact180 && !isExact270)
            {
                double absCos = Math.Abs(Math.Cos(rad));
                double absSin = Math.Abs(Math.Sin(rad));
                boxW = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absCos + scaledH * absSin)));
                boxH = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absSin + scaledH * absCos)));
                string radStr = rad.ToString("0.######", CultureInfo.InvariantCulture);
                chain.Add($"rotate={radStr}:ow=rotw({radStr}):oh=roth({radStr}):c=0x00000000");
            }

            double flipX = clip.FlipHorizontal ? -1.0 : 1.0;
            double flipY = clip.FlipVertical ? -1.0 : 1.0;
            double localOffX = (cL - cR) * 0.5 * srcW * fitScale * scaleX * flipX;
            double localOffY = (cT - cB) * 0.5 * srcH * fitScale * scaleY * flipY;
            double shiftX = localOffX * Math.Cos(rad) - localOffY * Math.Sin(rad);
            double shiftY = localOffX * Math.Sin(rad) + localOffY * Math.Cos(rad);

            int ox = (int)Math.Round((canvasW - boxW) / 2.0 + (clip.PositionXPercent / 100.0) * canvasW + shiftX);
            int oy = (int)Math.Round((canvasH - boxH) / 2.0 + (clip.PositionYPercent / 100.0) * canvasH + shiftY);

            if (clip.BlendMode == ClipBlendMode.Normal)
            {
                if (clip.OpacityPercent < 99.95)
                {
                    double alpha = Math.Clamp(clip.OpacityPercent / 100.0, 0.0, 1.0);
                    chain.Add($"colorchannelmixer=aa={alpha.ToString("0.###", CultureInfo.InvariantCulture)}");
                }
                if (clip.VideoFadeInSeconds > 0.01)
                {
                    double fi = Math.Min(clip.VideoFadeInSeconds, Math.Max(0.01, clip.Duration));
                    chain.Add($"fade=t=in:st=0:d={fi.ToString("0.###", CultureInfo.InvariantCulture)}:alpha=1");
                }
                if (clip.VideoFadeOutSeconds > 0.01 && clip.Duration > 0.02)
                {
                    double fo = Math.Min(clip.VideoFadeOutSeconds, clip.Duration);
                    double st = Math.Max(0, clip.Duration - fo);
                    chain.Add($"fade=t=out:st={st.ToString("0.###", CultureInfo.InvariantCulture)}:d={fo.ToString("0.###", CultureInfo.InvariantCulture)}:alpha=1");
                }
                chain.Add($"setpts=PTS-STARTPTS+{FmtSec(clip.TimelineStart)}/TB");

                string layLbl = $"lay{i}";
                string nextBase = $"base{i + 1}";
                fc.Append($"[{inputIdx}:v]{string.Join(",", chain)}[{layLbl}];");
                fc.Append($"[{prevLabel}][{layLbl}]overlay=x={ox}:y={oy}:enable='between(t,{FmtSec(clip.TimelineStart)},{FmtSec(clip.TimelineEnd)})':eof_action=pass[{nextBase}];");
                prevLabel = nextBase;
            }
            else
            {
                // Blend mode (Screen / Multiply / Lighten): pad onto neutral bg then FFmpeg blend filter in gbrp/rgb space!
                string padColor = clip.BlendMode == ClipBlendMode.Multiply ? "white" : "black";
                string blendModeName = clip.BlendMode switch
                {
                    ClipBlendMode.Screen => "screen",
                    ClipBlendMode.Multiply => "multiply",
                    ClipBlendMode.Lighten => "lighten",
                    _ => "normal"
                };
                double allOp = Math.Clamp(clip.OpacityPercent / 100.0, 0.0, 1.0);
                chain.Add($"setpts=PTS-STARTPTS+{FmtSec(clip.TimelineStart)}/TB");

                string layLbl = $"lay{i}";
                string padBg = $"pbg{i}";
                string baseRgb = $"brgb{i}";
                string layRgb = $"lrgb{i}";
                string blended = $"blnd{i}";
                string nextBase = $"base{i + 1}";

                fc.Append($"[{inputIdx}:v]{string.Join(",", chain)}[{layLbl}];");
                fc.Append($"color=c={padColor}:s={canvasW}x{canvasH}:r={fpsStr}:d={FmtSec(totalDur)}[{padBg}];");
                fc.Append($"[{padBg}][{layLbl}]overlay=x={ox}:y={oy}:eof_action=pass,format=gbrp[{layRgb}];");
                fc.Append($"[{prevLabel}]format=gbrp[{baseRgb}];");
                fc.Append($"[{baseRgb}][{layRgb}]blend=all_mode={blendModeName}:all_opacity={allOp.ToString("0.###", CultureInfo.InvariantCulture)}:enable='between(t,{FmtSec(clip.TimelineStart)},{FmtSec(clip.TimelineEnd)})'[{blended}];");
                fc.Append($"[{blended}]format=yuv420p[{nextBase}];");
                prevLabel = nextBase;
            }
            inputIdx++;
        }

        fc.Append($"[{prevLabel}]format=yuv420p[vout]");

        bool hasMixedAudio = false;
        if (audioEntries.Count > 0)
        {
            var audioLabels = new List<string>();
            for (int i = 0; i < audioEntries.Count; i++)
            {
                var (ac, aAsset) = audioEntries[i];
                sb.Append($"-ss {FmtSec(ac.SourceIn)} -t {FmtSec(ac.SourceSpan)} -i \"{aAsset.FilePath}\" ");

                var afChain = BuildAudioFilterChain(ac.SpeedFactor, ac.VolumeDb, ac.FadeInSeconds, ac.FadeOutSeconds, ac.Duration, ac.IsReversed);
                long delayMs = Math.Max(0, (long)Math.Round(ac.TimelineStart * 1000.0));
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(afChain)) parts.Add(afChain);
                if (delayMs > 0) parts.Add($"adelay={delayMs}|{delayMs}");
                parts.Add("aformat=sample_rates=48000:channel_layouts=stereo");

                string aLbl = $"aud{i}";
                fc.Append($";[{inputIdx}:{ac.SourceStreamIndex}]{string.Join(",", parts)}[{aLbl}]");
                audioLabels.Add($"[{aLbl}]");
                inputIdx++;
            }

            if (audioLabels.Count == 1)
                fc.Append($";{audioLabels[0]}anull[aout]");
            else
                fc.Append($";{string.Join("", audioLabels)}amix=inputs={audioLabels.Count}:duration=longest:normalize=0[aout]");
            hasMixedAudio = true;
        }

        sb.Append($"-filter_complex \"{fc}\" -map \"[vout]\" ");
        if (hasMixedAudio) sb.Append("-map \"[aout]\" ");

        var vCodec = ResolveEncoderName(options);
        sb.Append($"-c:v {vCodec} ");
        int targetKbps = Math.Max(200, (int)Math.Round(options.TargetBitrateMbps * 1000.0));
        int maxKbps = Math.Max(targetKbps, (int)Math.Round(options.MaxBitrateMbps * 1000.0));
        if (vCodec.EndsWith("nvenc"))
        {
            var nvPreset = options.Preset switch { "ultrafast" => "p1", "fast" => "p4", "medium" => "p5", "slow" => "p6", _ => "p4" };
            sb.Append($"-preset {nvPreset} ");
            switch (options.RateControl)
            {
                case RateControlMode.Cbr: sb.Append($"-rc cbr -b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k "); break;
                case RateControlMode.Vbr: sb.Append($"-rc vbr -b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k "); break;
                default: sb.Append($"-rc vbr -cq {options.CrfValue} -b:v 0 "); break;
            }
        }
        else
        {
            sb.Append($"-preset {options.Preset} ");
            switch (options.RateControl)
            {
                case RateControlMode.Cbr: sb.Append($"-b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k "); break;
                case RateControlMode.Vbr: sb.Append($"-b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k "); break;
                default: sb.Append($"-crf {options.CrfValue} "); break;
            }
        }
        sb.Append("-pix_fmt yuv420p ");

        if (hasMixedAudio)
        {
            int aKbps = Math.Clamp(options.AudioBitrateKbps, 16, 512);
            var aCodec = options.AudioCodec.ToLowerInvariant();
            if (aCodec == "copy") aCodec = "aac";
            switch (aCodec)
            {
                case "flac": sb.Append("-c:a flac "); break;
                case "mp3": sb.Append($"-c:a libmp3lame -b:a {Math.Min(aKbps, 320)}k "); break;
                case "opus": sb.Append($"-c:a libopus -b:a {aKbps}k "); break;
                default: sb.Append($"-c:a aac -b:a {aKbps}k "); break;
            }
        }
        else
        {
            sb.Append("-an ");
        }

        sb.Append($"-t {FmtSec(totalDur)} ");
        if (ext is "mp4" or "mov") sb.Append("-movflags +faststart ");
        sb.Append($"\"{outputPath}\"");

        progress?.Report(new ExportProgressReport { Fraction = 0.05, Stage = "正在多轨画中画叠加渲染..." });
        await RunFfmpegAsync(ffmpeg, sb.ToString(), totalDur, progress, ct);
        progress?.Report(new ExportProgressReport { Fraction = 1.0, Stage = "多轨叠加导出完成" });
    }

    public static string BuildAudioFilterChain(
        double speedFactor,
        double volumeDb,
        double fadeInSec,
        double fadeOutSec,
        double outputDuration,
        bool reverse = false)
    {
        var filters = new List<string>();
        if (reverse)
            filters.Add("areverse");
        double s = Math.Clamp(speedFactor, 0.1, 8.0);
        if (Math.Abs(s - 1.0) > 0.001)
        {
            while (s > 2.0)
            {
                filters.Add("atempo=2.0");
                s /= 2.0;
            }
            while (s < 0.5)
            {
                filters.Add("atempo=0.5");
                s /= 0.5;
            }
            filters.Add($"atempo={s.ToString("0.#####", CultureInfo.InvariantCulture)}");
        }

        if (volumeDb <= -59.5)
        {
            filters.Add("volume=0");
        }
        else if (Math.Abs(volumeDb) > 0.05)
        {
            filters.Add($"volume={volumeDb.ToString("0.##", CultureInfo.InvariantCulture)}dB");
        }

        if (fadeInSec > 0.01)
        {
            double fi = Math.Min(fadeInSec, Math.Max(0.01, outputDuration));
            filters.Add($"afade=t=in:st=0:d={fi.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        if (fadeOutSec > 0.01 && outputDuration > 0.02)
        {
            double fo = Math.Min(fadeOutSec, outputDuration);
            double st = Math.Max(0, outputDuration - fo);
            filters.Add($"afade=t=out:st={st.ToString("0.###", CultureInfo.InvariantCulture)}:d={fo.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        return string.Join(",", filters);
    }

    private static int Even(int v) => Math.Max(2, (v / 2) * 2);

    private async Task ExportSmartCutSegmentAsync(
        TimelineClip seg,
        MediaAsset asset,
        double nextKf,
        List<TimelineClip> matchingAudio,
        List<TimelineClip> matchingSubs,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        string outputPath,
        string tempDir,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        // Use uniform MKV intermediate container so head (re-encoded) and body (stream-copied)
        // always share the exact same timebase (1/100000) during concat, avoiding MP4 timescale skew.
        var headFile = Path.Combine(tempDir, $"smart_head_{Guid.NewGuid():N}.mkv");
        var bodyFile = Path.Combine(tempDir, $"smart_body_{Guid.NewGuid():N}.mkv");

        var vStream = asset.Streams.FirstOrDefault(s => s.Index == seg.SourceStreamIndex) ?? asset.PrimaryVideo!;
        double headDur = Math.Max(0.04, nextKf - seg.SourceIn);
        double bodyDur = Math.Max(0.04, seg.SourceOut - nextKf);

        // Choose matching encoder for head segment
        string vCodec = vStream.CodecName.ToLowerInvariant() switch
        {
            "hevc" or "h265" => options.EncoderBackend == EncoderBackend.GpuNvenc ? "hevc_nvenc" : "libx265",
            "av1" => options.EncoderBackend == EncoderBackend.GpuNvenc ? "av1_nvenc" : "libx264",
            _ => options.EncoderBackend == EncoderBackend.GpuNvenc ? "h264_nvenc" : "libx264"
        };

        var encoderQualityArgs = vCodec.EndsWith("nvenc")
            ? $"-preset p4 -cq 18 -b:v 0"
            : $"-preset fast -crf 18";

        var pixFmt = string.IsNullOrWhiteSpace(vStream.PixelFormat) ? "yuv420p" : vStream.PixelFormat;
        if (vCodec == "h264_nvenc" && pixFmt.Contains("10")) pixFmt = "yuv420p";

        // Build input & map list for same-asset streams only (external tracks merged cleanly afterward if present)
        var sameAssetAudio = matchingAudio.Where(c => c.AssetId == asset.Id).Select(c => c.SourceStreamIndex).Distinct().ToList();
        var sameAssetSubs = options.TrackFilter == TrackExportFilter.All && ext is "mkv" or "mov" or "mp4"
            ? matchingSubs.Where(c => c.AssetId == asset.Id).Select(c => c.SourceStreamIndex).Distinct().ToList()
            : new List<int>();

        var mapsHead = new StringBuilder();
        mapsHead.Append($"-map 0:{vStream.Index} ");
        if (options.TrackFilter != TrackExportFilter.VideoOnly)
        {
            foreach (var ai in sameAssetAudio) mapsHead.Append($"-map 0:{ai} ");
        }
        foreach (var si in sameAssetSubs) mapsHead.Append($"-map 0:{si} ");

        // Always keep native subtitle codec in the MKV intermediate; convert to mov_text only when final is MP4
        var subCodecArg = "-c:s copy";
        var fpsArg = vStream.Fps > 0 ? $"-r {vStream.Fps.ToString("0.###", CultureInfo.InvariantCulture)}" : "";

        // 1. Re-encode ONLY the short head [SourceIn, nextKf)
        progress?.Report(new ExportProgressReport { Fraction = 0.05, Stage = $"Smart Cut 重编切口 {headDur:0.00}s..." });
        var headArgs = $"-y -ss {FmtSec(seg.SourceIn)} -i \"{asset.FilePath}\" -t {FmtSec(headDur)} {mapsHead} " +
                       $"-c:v {vCodec} {encoderQualityArgs} -pix_fmt {pixFmt} {fpsArg} " +
                       $"-c:a aac -b:a 192k {subCodecArg} -avoid_negative_ts make_zero \"{headFile}\"";

        try
        {
            await RunFfmpegAsync(ffmpeg, headArgs, headDur, new Progress<ExportProgressReport>(r =>
            {
                progress?.Report(new ExportProgressReport
                {
                    Fraction = 0.05 + r.Fraction * 0.35,
                    Stage = $"Smart Cut 重编切口 ({headDur:0.00}s)...",
                    SpeedText = r.SpeedText,
                    SizeText = r.SizeText
                });
            }), ct);
        }
        catch when (vCodec.EndsWith("nvenc"))
        {
            // Automatic safe CPU fallback for unusual codec/pix_fmt combinations
            var cpuCodec = vCodec.StartsWith("hevc") ? "libx265" : "libx264";
            headArgs = $"-y -ss {FmtSec(seg.SourceIn)} -i \"{asset.FilePath}\" -t {FmtSec(headDur)} {mapsHead} " +
                       $"-c:v {cpuCodec} -preset fast -crf 18 -pix_fmt {pixFmt} {fpsArg} " +
                       $"-c:a aac -b:a 192k {subCodecArg} -avoid_negative_ts make_zero \"{headFile}\"";
            await RunFfmpegAsync(ffmpeg, headArgs, headDur, progress, ct);
        }

        // 2. Stream-copy the rest [nextKf, SourceOut] losslessly
        progress?.Report(new ExportProgressReport { Fraction = 0.45, Stage = $"Smart Cut 无损直出主体 ({bodyDur:0.00}s)..." });
        var bodyArgs = $"-y -ss {FmtSec(nextKf)} -i \"{asset.FilePath}\" -t {FmtSec(bodyDur)} {mapsHead} " +
                       $"-c copy -avoid_negative_ts make_zero \"{bodyFile}\"";
        await RunFfmpegAsync(ffmpeg, bodyArgs, bodyDur, new Progress<ExportProgressReport>(r =>
        {
            progress?.Report(new ExportProgressReport
            {
                Fraction = 0.45 + r.Fraction * 0.4,
                Stage = $"Smart Cut 无损直出主体 ({bodyDur:0.00}s)...",
                SpeedText = r.SpeedText,
                SizeText = r.SizeText
            });
        }), ct);

        // 3. Concat head + body in uniform MKV container
        var mergedMkv = Path.Combine(tempDir, $"smart_merged_{Guid.NewGuid():N}.mkv");
        var extAudio = matchingAudio.Where(c => c.AssetId != asset.Id).ToList();
        var extSubs = options.TrackFilter == TrackExportFilter.All
            ? matchingSubs.Where(c => c.AssetId != asset.Id).ToList()
            : new List<TimelineClip>();

        bool needsFinalRemux = ext != "mkv" || extAudio.Count > 0 || extSubs.Count > 0;
        await ConcatFilesLosslessAsync(new[] { headFile, bodyFile },
            needsFinalRemux ? mergedMkv : outputPath,
            tempDir, ct);

        // 4. Remux to final container and/or mix external dropped tracks
        if (extAudio.Count > 0 || extSubs.Count > 0)
        {
            await MuxExternalTracksAsync(mergedMkv, seg, extAudio, extSubs, assets, ext, outputPath, ct);
        }
        else if (ext != "mkv")
        {
            var fastStart = ext is "mp4" or "mov" ? "-movflags +faststart" : "";
            var sCodec = ext == "mp4" && sameAssetSubs.Count > 0 ? "-c:s mov_text" : "-c:s copy";
            var remuxArgs = $"-y -i \"{mergedMkv}\" -map 0 -c:v copy -c:a copy {sCodec} {fastStart} \"{outputPath}\"";
            await RunFfmpegAsync(ffmpeg, remuxArgs, seg.Duration, null, ct);
        }

        progress?.Report(new ExportProgressReport { Fraction = 1.0, Stage = "Smart Cut 完成" });
    }

    private async Task RunSegmentFfmpegAsync(
        TimelineClip seg,
        MediaAsset asset,
        List<TimelineClip> matchingAudio,
        List<TimelineClip> matchingSubs,
        IReadOnlyDictionary<string, MediaAsset> assets,
        ExportOptions options,
        ProjectBaseline? baseline,
        string outputPath,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var inputFiles = new List<(string path, double seekStart, double duration)>();
        var maps = new List<string>();

        bool audioOnly = options.TrackFilter == TrackExportFilter.AudioOnly;
        bool videoOnly = options.TrackFilter == TrackExportFilter.VideoOnly;

        // Input 0: primary asset (seek & read using source span so speed adjustment stays accurate!)
        inputFiles.Add((asset.FilePath, seg.SourceIn, seg.SourceSpan));

        var primaryVideoStream = asset.Streams.FirstOrDefault(s => s.Index == seg.SourceStreamIndex) ?? asset.PrimaryVideo;
        bool useAspectFilter = options.Mode == ExportMode.Encode && !audioOnly && primaryVideoStream != null;

        if (!audioOnly && primaryVideoStream != null && !useAspectFilter)
        {
            maps.Add($"-map 0:{primaryVideoStream.Index}");
        }

        if (!videoOnly)
        {
            // Audio streams from input 0
            var sameAudio = matchingAudio.Where(c => c.AssetId == asset.Id).Select(c => c.SourceStreamIndex).Distinct().ToList();
            if (audioOnly && sameAudio.Count == 0 && seg.SourceStreamIndex >= 0)
            {
                var asInfo = asset.Streams.FirstOrDefault(s => s.Index == seg.SourceStreamIndex && s.Kind == StreamKind.Audio);
                if (asInfo != null) sameAudio.Add(asInfo.Index);
            }
            foreach (var ai in sameAudio)
                maps.Add($"-map 0:{ai}");

            // External audio assets
            var extAudio = matchingAudio.Where(c => c.AssetId != asset.Id).ToList();
            foreach (var ac in extAudio)
            {
                if (!assets.TryGetValue(ac.AssetId, out var aAsset)) continue;
                int inputIdx = inputFiles.Count;
                double offsetInClip = Math.Max(0, seg.TimelineStart - ac.TimelineStart);
                double srcStart = ac.SourceIn + offsetInClip;
                double dur = Math.Min(seg.Duration, ac.SourceOut - srcStart);
                if (dur <= 0.01) continue;
                inputFiles.Add((aAsset.FilePath, srcStart, dur));
                maps.Add($"-map {inputIdx}:{ac.SourceStreamIndex}");
            }
        }

        if (options.TrackFilter == TrackExportFilter.All && !audioOnly && ext is "mkv" or "mp4" or "mov")
        {
            var sameSubs = matchingSubs.Where(c => c.AssetId == asset.Id).Select(c => c.SourceStreamIndex).Distinct().ToList();
            foreach (var si in sameSubs)
                maps.Add($"-map 0:{si}");

            var extSubs = matchingSubs.Where(c => c.AssetId != asset.Id).ToList();
            foreach (var sc in extSubs)
            {
                if (!assets.TryGetValue(sc.AssetId, out var sAsset)) continue;
                int inputIdx = inputFiles.Count;
                inputFiles.Add((sAsset.FilePath, 0, seg.Duration));
                maps.Add($"-map {inputIdx}:{sc.SourceStreamIndex}");
            }
        }

        if (!useAspectFilter && maps.Count == 0)
            throw new InvalidOperationException("当前筛选条件（例如仅音频或全部轨道静音/隐藏）没有可导出的轨道。");

        string llInPre = "", llBsf = "", llMeta = "";
        if (options.Mode == ExportMode.Lossless && !audioOnly)
            BuildLosslessStreamTransformArgs(seg, primaryVideoStream, out llInPre, out llBsf, out llMeta);

        var sb = new StringBuilder("-y ");
        for (int ii = 0; ii < inputFiles.Count; ii++)
        {
            var inp = inputFiles[ii];
            string pre = (ii == 0 && !string.IsNullOrEmpty(llInPre)) ? llInPre : "";
            if (options.Mode == ExportMode.Lossless)
                sb.Append($"{pre}-ss {FmtSec(inp.seekStart)} -i \"{inp.path}\" ");
            else
                sb.Append($"-ss {FmtSec(inp.seekStart)} -t {FmtSec(inp.duration)} -i \"{inp.path}\" ");
        }

        if (options.Mode == ExportMode.Lossless)
        {
            sb.Append($"-t {FmtSec(seg.SourceSpan)} ");
        }

        if (useAspectFilter && primaryVideoStream != null)
        {
            int srcW = Math.Max(2, primaryVideoStream.Width);
            int srcH = Math.Max(2, primaryVideoStream.Height);
            int canvasW = Even(options.TargetWidth ?? baseline?.Width ?? srcW);
            int canvasH = Even(options.TargetHeight ?? baseline?.Height ?? srcH);
            double outFps = options.TargetFps ?? (primaryVideoStream.Fps > 0 ? primaryVideoStream.Fps : (baseline?.Fps > 0 ? baseline.Fps : 30.0));
            var fc = BuildAspectPreservingFilter(srcW, srcH, canvasW, canvasH, outFps, seg, applySpeed: true);
            sb.Append($"-filter_complex \"{fc}\" -map \"[vout]\" ");
        }

        if (maps.Count > 0)
            sb.Append(string.Join(" ", maps)).Append(' ');

        if (options.Mode == ExportMode.Lossless)
        {
            sb.Append($"-c copy {llBsf}{llMeta}");
            if (ext == "mp4" && maps.Any() && matchingSubs.Count > 0 && options.TrackFilter == TrackExportFilter.All)
                sb.Append("-c:s mov_text ");
            sb.Append("-avoid_negative_ts make_zero ");
        }
        else
        {
            if (!audioOnly)
            {
                var vCodec = ResolveEncoderName(options);
                sb.Append($"-c:v {vCodec} ");
                int targetKbps = Math.Max(200, (int)Math.Round(options.TargetBitrateMbps * 1000.0));
                int maxKbps = Math.Max(targetKbps, (int)Math.Round(options.MaxBitrateMbps * 1000.0));

                if (vCodec.EndsWith("nvenc"))
                {
                    var nvPreset = options.Preset switch
                    {
                        "ultrafast" => "p1",
                        "fast" => "p4",
                        "medium" => "p5",
                        "slow" => "p6",
                        _ => "p4"
                    };
                    sb.Append($"-preset {nvPreset} ");
                    switch (options.RateControl)
                    {
                        case RateControlMode.Cbr:
                            sb.Append($"-rc cbr -b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k ");
                            break;
                        case RateControlMode.Vbr:
                            sb.Append($"-rc vbr -b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k ");
                            break;
                        default:
                            sb.Append($"-rc vbr -cq {options.CrfValue} -b:v 0 ");
                            break;
                    }
                }
                else
                {
                    sb.Append($"-preset {options.Preset} ");
                    switch (options.RateControl)
                    {
                        case RateControlMode.Cbr:
                            sb.Append($"-b:v {targetKbps}k -minrate {targetKbps}k -maxrate {targetKbps}k -bufsize {targetKbps * 2}k ");
                            break;
                        case RateControlMode.Vbr:
                            sb.Append($"-b:v {targetKbps}k -maxrate {maxKbps}k -bufsize {maxKbps * 2}k ");
                            break;
                        default:
                            sb.Append($"-crf {options.CrfValue} ");
                            break;
                    }
                }

                // Aspect-preserving scale, position & fps are already handled by BuildAspectPreservingFilter!
                sb.Append("-pix_fmt yuv420p ");
            }
            else
            {
                sb.Append("-vn ");
            }

            if (!videoOnly)
            {
                // Pick matching audio clip edits if available, otherwise fall back to segment edits
                var audioRef = matchingAudio.FirstOrDefault(c => c.AssetId == asset.Id) ?? matchingAudio.FirstOrDefault() ?? seg;
                double effSpeed = seg.HasCustomSpeed ? seg.SpeedFactor : audioRef.SpeedFactor;
                var af = BuildAudioFilterChain(effSpeed, audioRef.VolumeDb, audioRef.FadeInSeconds, audioRef.FadeOutSeconds, seg.Duration, seg.IsReversed || audioRef.IsReversed);
                bool hasAudioFilter = !string.IsNullOrEmpty(af);

                int aKbps = Math.Clamp(options.AudioBitrateKbps, 16, 512);
                string aCodec = options.AudioCodec.ToLowerInvariant();
                if (hasAudioFilter && aCodec == "copy")
                {
                    // FFmpeg cannot apply -af with stream copy; auto-switch to AAC cleanly.
                    aCodec = "aac";
                }

                if (hasAudioFilter)
                    sb.Append($"-af \"{af}\" ");

                switch (aCodec)
                {
                    case "copy":
                        sb.Append("-c:a copy ");
                        break;
                    case "flac":
                        sb.Append("-c:a flac ");
                        break;
                    case "mp3":
                        sb.Append($"-c:a libmp3lame -b:a {Math.Min(aKbps, 320)}k ");
                        break;
                    case "opus":
                        sb.Append($"-c:a libopus -b:a {aKbps}k ");
                        break;
                    default:
                        sb.Append($"-c:a aac -b:a {aKbps}k ");
                        break;
                }
            }
            else
            {
                sb.Append("-an ");
            }

            if (options.TrackFilter == TrackExportFilter.All && !audioOnly && ext is "mkv" or "mp4" or "mov")
                sb.Append(ext == "mp4" ? "-c:s mov_text " : "-c:s copy ");
            else
                sb.Append("-sn ");
        }

        if (ext == "mp4" || ext == "mov" || ext == "m4a")
            sb.Append("-movflags +faststart ");

        sb.Append($"\"{outputPath}\"");

        await RunFfmpegAsync(ffmpeg, sb.ToString(), seg.Duration, progress, ct);
    }

    private async Task MuxExternalTracksAsync(
        string baseVideoFile,
        TimelineClip seg,
        List<TimelineClip> extAudio,
        List<TimelineClip> extSubs,
        IReadOnlyDictionary<string, MediaAsset> assets,
        string ext,
        string outputPath,
        CancellationToken ct)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var sb = new StringBuilder($"-y -i \"{baseVideoFile}\" ");
        var maps = new List<string> { "-map 0" };
        int idx = 1;

        foreach (var ac in extAudio)
        {
            if (!assets.TryGetValue(ac.AssetId, out var aAsset)) continue;
            double offset = Math.Max(0, seg.TimelineStart - ac.TimelineStart);
            double srcStart = ac.SourceIn + offset;
            double dur = Math.Min(seg.Duration, ac.SourceOut - srcStart);
            if (dur <= 0.01) continue;
            sb.Append($"-ss {FmtSec(srcStart)} -i \"{aAsset.FilePath}\" -t {FmtSec(dur)} ");
            maps.Add($"-map {idx}:{ac.SourceStreamIndex}");
            idx++;
        }

        foreach (var sc in extSubs)
        {
            if (!assets.TryGetValue(sc.AssetId, out var sAsset)) continue;
            sb.Append($"-i \"{sAsset.FilePath}\" ");
            maps.Add($"-map {idx}:{sc.SourceStreamIndex}");
            idx++;
        }

        sb.Append(string.Join(" ", maps)).Append(" -c copy ");
        if (ext == "mp4" && extSubs.Count > 0) sb.Append("-c:s mov_text ");
        sb.Append($"\"{outputPath}\"");
        await RunFfmpegAsync(ffmpeg, sb.ToString(), seg.Duration, null, ct);
    }

    private static string ResolveEncoderName(ExportOptions options)
    {
        return (options.EncoderBackend, options.VideoCodec.ToLowerInvariant()) switch
        {
            (EncoderBackend.GpuNvenc, "hevc") => "hevc_nvenc",
            (EncoderBackend.GpuNvenc, "av1") => "av1_nvenc",
            (EncoderBackend.GpuNvenc, _) => "h264_nvenc",
            (EncoderBackend.CpuSoftware, "hevc") => "libx265",
            (EncoderBackend.CpuSoftware, "av1") => "libsvtav1",
            _ => "libx264"
        };
    }

    public async Task ConcatFilesLosslessAsync(
        IReadOnlyList<string> files,
        string outputPath,
        string tempDir,
        CancellationToken ct = default)
    {
        if (files.Count == 1)
        {
            File.Copy(files[0], outputPath, true);
            return;
        }

        var listFile = Path.Combine(tempDir, $"concat_{Guid.NewGuid():N}.txt");
        var lines = files.Select(f => $"file '{f.Replace("\\", "/").Replace("'", "'\\''")}'");
        // CRITICAL: UTF-8 without BOM so FFmpeg concat demuxer reads Chinese paths cleanly!
        await File.WriteAllLinesAsync(listFile, lines, new UTF8Encoding(false), ct);

        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var args = $"-y -f concat -safe 0 -i \"{listFile}\" -map 0 -c copy \"{outputPath}\"";
        await RunFfmpegAsync(ffmpeg, args, 0, null, ct);
    }

    public async Task ExtractTrackAsync(MediaAsset asset, MediaStreamInfo stream, string outputPath, CancellationToken ct = default)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var ext = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
        var args = stream.Kind == StreamKind.Subtitle && ext == "srt" && !string.Equals(stream.CodecName, "subrip", StringComparison.OrdinalIgnoreCase)
            ? $"-y -i \"{asset.FilePath}\" -map 0:{stream.Index} -c:s srt \"{outputPath}\""
            : $"-y -i \"{asset.FilePath}\" -map 0:{stream.Index} -c copy \"{outputPath}\"";

        await RunFfmpegAsync(ffmpeg, args, asset.Duration, null, ct);
    }

    public static string GetRecommendedTrackExtension(MediaStreamInfo stream)
    {
        if (stream.Kind == StreamKind.Subtitle)
        {
            return stream.CodecName.ToLowerInvariant() switch
            {
                "ass" or "ssa" => ".ass",
                "subrip" or "srt" => ".srt",
                "webvtt" => ".vtt",
                "hdmv_pgs_subtitle" => ".sup",
                _ => ".mkv"
            };
        }

        if (stream.Kind == StreamKind.Audio)
        {
            return stream.CodecName.ToLowerInvariant() switch
            {
                "aac" => ".m4a",
                "mp3" => ".mp3",
                "flac" => ".flac",
                "opus" => ".opus",
                "vorbis" => ".ogg",
                "ac3" => ".ac3",
                "eac3" => ".eac3",
                "dts" => ".dts",
                "pcm_s16le" or "pcm_s24le" => ".wav",
                _ => ".mka"
            };
        }

        return ".mkv";
    }

    public async Task CaptureSnapshotAsync(string videoPath, double timeSeconds, string outputPath, CancellationToken ct = default)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var qArg = outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "" : "-q:v 2";
        var args = $"-y -ss {FmtSec(timeSeconds)} -i \"{videoPath}\" -frames:v 1 {qArg} \"{outputPath}\"";
        await RunFfmpegAsync(ffmpeg, args, 0, null, ct);
    }

    /// <summary>
    /// Captures the full composited canvas frame (canvasW x canvasH) with all visible layers,
    /// transforms, crop, rotation, scale, position, opacity, and blend modes matching live preview.
    /// </summary>
    public async Task CaptureCanvasSnapshotAsync(
        IReadOnlyList<ActivePreviewLayer> activeLayers,
        double playheadSeconds,
        int canvasW,
        int canvasH,
        string outputPath,
        CancellationToken ct = default)
    {
        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        canvasW = Even(Math.Max(16, canvasW));
        canvasH = Even(Math.Max(16, canvasH));
        var qArg = outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "" : "-q:v 2";

        if (activeLayers.Count == 0)
        {
            var emptyArgs = $"-y -f lavfi -i color=c=black:s={canvasW}x{canvasH}:r=1:d=1 -frames:v 1 {qArg} \"{outputPath}\"";
            await RunFfmpegAsync(ffmpeg, emptyArgs, 0, null, ct);
            return;
        }

        var sb = new StringBuilder("-y ");
        var fc = new StringBuilder();
        fc.Append($"color=c=black:s={canvasW}x{canvasH}:r=1:d=1,format=rgba[base0];");
        string prevLabel = "base0";

        for (int i = 0; i < activeLayers.Count; i++)
        {
            var layer = activeLayers[i];
            var clip = layer.Clip;
            var asset = layer.Asset;

            if (asset.IsImage)
            {
                sb.Append($"-i \"{asset.FilePath}\" ");
            }
            else
            {
                double srcTime = clip.TimelineToSourceTime(playheadSeconds);
                sb.Append($"-ss {FmtSec(Math.Max(0, srcTime))} -i \"{asset.FilePath}\" ");
            }

            int srcW = Math.Max(2, asset.PrimaryVideo?.Width ?? canvasW);
            int srcH = Math.Max(2, asset.PrimaryVideo?.Height ?? canvasH);

            var chain = new List<string> { "trim=end_frame=1", "setpts=PTS-STARTPTS" };
            var (cropFilter, cropW, cropH) = BuildCropInfo(clip, srcW, srcH);
            if (!string.IsNullOrEmpty(cropFilter)) chain.Add(cropFilter);

            if (clip.FlipHorizontal) chain.Add("hflip");
            if (clip.FlipVertical) chain.Add("vflip");

            double normRot = ((clip.RotationDegrees % 360.0) + 360.0) % 360.0;
            bool isExact90 = Math.Abs(normRot - 90.0) < 0.05;
            bool isExact180 = Math.Abs(normRot - 180.0) < 0.05;
            bool isExact270 = Math.Abs(normRot - 270.0) < 0.05;
            bool isExact0 = normRot < 0.05 || normRot > 359.95;

            if (isExact90) chain.Add("transpose=1");
            else if (isExact180) chain.Add("hflip,vflip");
            else if (isExact270) chain.Add("transpose=2");

            int effW = (isExact90 || isExact270) ? cropH : cropW;
            int effH = (isExact90 || isExact270) ? cropW : cropH;

            double cL = Math.Clamp(clip.CropLeftPercent, 0, 49) / 100.0;
            double cR = Math.Clamp(clip.CropRightPercent, 0, 49) / 100.0;
            double cT = Math.Clamp(clip.CropTopPercent, 0, 49) / 100.0;
            double cB = Math.Clamp(clip.CropBottomPercent, 0, 49) / 100.0;

            int baseEffW = (isExact90 || isExact270) ? srcH : srcW;
            int baseEffH = (isExact90 || isExact270) ? srcW : srcH;
            double fitScale = clip.FitCover
                ? Math.Max((double)canvasW / baseEffW, (double)canvasH / baseEffH)
                : Math.Min((double)canvasW / baseEffW, (double)canvasH / baseEffH);
            double scaleX = Math.Clamp(clip.ScaleXPercent / 100.0, 0.05, 5.0);
            double scaleY = Math.Clamp(clip.ScaleYPercent / 100.0, 0.05, 5.0);
            int scaledW = Even(Math.Max(2, (int)Math.Round(effW * fitScale * scaleX)));
            int scaledH = Even(Math.Max(2, (int)Math.Round(effH * fitScale * scaleY)));

            int boxW = scaledW;
            int boxH = scaledH;
            chain.Add($"scale={scaledW}:{scaledH}:flags=lanczos");
            chain.Add("setsar=1");
            chain.Add("format=rgba");

            double rad = clip.RotationDegrees * Math.PI / 180.0;
            if (!isExact0 && !isExact90 && !isExact180 && !isExact270)
            {
                double absCos = Math.Abs(Math.Cos(rad));
                double absSin = Math.Abs(Math.Sin(rad));
                boxW = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absCos + scaledH * absSin)));
                boxH = Even(Math.Max(2, (int)Math.Ceiling(scaledW * absSin + scaledH * absCos)));
                string radStr = rad.ToString("0.######", CultureInfo.InvariantCulture);
                chain.Add($"rotate={radStr}:ow=rotw({radStr}):oh=roth({radStr}):c=0x00000000");
            }

            double flipX = clip.FlipHorizontal ? -1.0 : 1.0;
            double flipY = clip.FlipVertical ? -1.0 : 1.0;
            double localOffX = (cL - cR) * 0.5 * srcW * fitScale * scaleX * flipX;
            double localOffY = (cT - cB) * 0.5 * srcH * fitScale * scaleY * flipY;
            double shiftX = localOffX * Math.Cos(rad) - localOffY * Math.Sin(rad);
            double shiftY = localOffX * Math.Sin(rad) + localOffY * Math.Cos(rad);

            int ox = (int)Math.Round((canvasW - boxW) / 2.0 + (clip.PositionXPercent / 100.0) * canvasW + shiftX);
            int oy = (int)Math.Round((canvasH - boxH) / 2.0 + (clip.PositionYPercent / 100.0) * canvasH + shiftY);
            double alpha = Math.Clamp(layer.EffectiveOpacityPercent / 100.0, 0.0, 1.0);

            string layLbl = $"lay{i}";
            string nextBase = $"base{i + 1}";

            if (clip.BlendMode == ClipBlendMode.Normal)
            {
                if (alpha < 0.9995)
                    chain.Add($"colorchannelmixer=aa={alpha.ToString("0.###", CultureInfo.InvariantCulture)}");

                fc.Append($"[{i}:v]{string.Join(",", chain)}[{layLbl}];");
                fc.Append($"[{prevLabel}][{layLbl}]overlay=x={ox}:y={oy}:eof_action=pass[{nextBase}];");
            }
            else
            {
                string padColor = clip.BlendMode == ClipBlendMode.Multiply ? "white" : "black";
                string blendModeName = clip.BlendMode switch
                {
                    ClipBlendMode.Screen => "screen",
                    ClipBlendMode.Multiply => "multiply",
                    ClipBlendMode.Lighten => "lighten",
                    _ => "normal"
                };
                string padBg = $"pbg{i}";
                string baseRgb = $"brgb{i}";
                string layRgb = $"lrgb{i}";
                string blended = $"blnd{i}";

                fc.Append($"[{i}:v]{string.Join(",", chain)}[{layLbl}];");
                fc.Append($"color=c={padColor}:s={canvasW}x{canvasH}:r=1:d=1[{padBg}];");
                fc.Append($"[{padBg}][{layLbl}]overlay=x={ox}:y={oy}:eof_action=pass,format=gbrp[{layRgb}];");
                fc.Append($"[{prevLabel}]format=gbrp[{baseRgb}];");
                fc.Append($"[{baseRgb}][{layRgb}]blend=all_mode={blendModeName}:all_opacity={alpha.ToString("0.###", CultureInfo.InvariantCulture)}:shortest=1[{blended}];");
                fc.Append($"[{blended}]format=rgba[{nextBase}];");
            }
            prevLabel = nextBase;
        }

        fc.Append($"[{prevLabel}]format=rgb24[vout]");
        sb.Append($"-filter_complex \"{fc}\" -map \"[vout]\" -frames:v 1 {qArg} \"{outputPath}\"");
        await RunFfmpegAsync(ffmpeg, sb.ToString(), 0, null, ct);
    }

    private static async Task RunFfmpegAsync(
        string ffmpeg,
        string args,
        double expectedDuration,
        IProgress<ExportProgressReport>? progress,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = new Process { StartInfo = psi };
        var stderrLog = new StringBuilder();

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            stderrLog.AppendLine(e.Data);
            if (stderrLog.Length > 12000)
                stderrLog.Remove(0, stderrLog.Length - 8000);

            if (progress == null) return;

            var tm = TimeRegex.Match(e.Data);
            double frac = 0;
            if (tm.Success && expectedDuration > 0.01)
            {
                double h = double.Parse(tm.Groups[1].Value, CultureInfo.InvariantCulture);
                double m = double.Parse(tm.Groups[2].Value, CultureInfo.InvariantCulture);
                double s = double.Parse(tm.Groups[3].Value, CultureInfo.InvariantCulture);
                double ms = double.Parse("0." + tm.Groups[4].Value, CultureInfo.InvariantCulture);
                frac = Math.Clamp((h * 3600 + m * 60 + s + ms) / expectedDuration, 0, 0.99);
            }

            var sm = SpeedRegex.Match(e.Data);
            var szm = SizeRegex.Match(e.Data);
            if (tm.Success || sm.Success || szm.Success)
            {
                progress.Report(new ExportProgressReport
                {
                    Fraction = frac,
                    Stage = "处理中...",
                    SpeedText = sm.Success ? sm.Groups[1].Value : "",
                    SizeText = szm.Success ? szm.Groups[1].Value : ""
                });
            }
        };

        proc.Start();
        proc.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        await proc.WaitForExitAsync(ct);

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException(ct);

        if (proc.ExitCode != 0)
        {
            var tail = stderrLog.ToString();
            if (tail.Length > 1200) tail = tail[^1200..];
            throw new InvalidOperationException($"FFmpeg 执行失败 (退出码 {proc.ExitCode}):\n{tail}");
        }
    }

    private static List<TimelineClip> GetPrimaryVideoClips(List<TimelineTrack> activeVideoTracks)
    {
        if (activeVideoTracks.Count == 0) return new();
        return activeVideoTracks
            .SelectMany(t => t.Clips)
            .Where(c => c.Duration > 0.01)
            .OrderBy(c => c.TimelineStart)
            .ToList();
    }

    private static string FmtSec(double sec) =>
        Math.Max(0, sec).ToString("0.######", CultureInfo.InvariantCulture);
}
