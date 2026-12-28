using System.Text.Json.Serialization;

namespace QueJian.Models;

public enum TrackKind
{
    Video,
    Audio,
    Subtitle
}

public enum EditTool
{
    Select,
    Razor
}

public enum ExportMode
{
    Lossless,
    Encode
}

public enum TrackExportFilter
{
    All,
    VideoOnly,
    AudioOnly
}

public enum RateControlMode
{
    Vbr,
    Cbr,
    Crf
}

public enum EncoderBackend
{
    GpuNvenc,
    CpuSoftware
}

public enum MultiVideoExportMode
{
    SeparateTracks, // 独立多轨封装（播放器可切换视频轨，重导回雀剪仍为多轨）
    CompositePiP    // 画中画叠层合成（压制成单条叠加画面）
}

public enum ClipBlendMode
{
    Normal,
    Screen,   // 滤色（去纯黑背景）
    Multiply, // 正片叠底（去纯白背景）
    Lighten   // 变亮
}

public sealed class TimelineMarker
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public double TimeSeconds { get; set; }
    public string Label { get; set; } = "标记";
    public string ColorHex { get; set; } = "#F59E0B";

    public TimelineMarker Clone() => new()
    {
        Id = Id,
        TimeSeconds = TimeSeconds,
        Label = Label,
        ColorHex = ColorHex
    };
}

public sealed class TimelineClip
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AssetId { get; set; } = string.Empty;
    public int SourceStreamIndex { get; set; }
    public int SourceTypeRelativeIndex { get; set; }
    public string TrackId { get; set; } = string.Empty;
    public string LinkGroupId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double TimelineStart { get; set; }
    public double SourceIn { get; set; }
    public double SourceOut { get; set; }
    public string ColorHex { get; set; } = "#2563EB";
    public bool IsSelected { get; set; }

    // Aspect-preserving transform properties (applied in real-time preview & encode export)
    public bool LockAspectScale { get; set; } = true;
    public double ScaleXPercent { get; set; } = 100.0;
    public double ScaleYPercent { get; set; } = 100.0;
    public double ScalePercent
    {
        get => ScaleXPercent;
        set
        {
            ScaleXPercent = value;
            if (LockAspectScale) ScaleYPercent = value;
        }
    }
    public double PositionXPercent { get; set; } = 0.0;
    public double PositionYPercent { get; set; } = 0.0;
    public bool FitCover { get; set; }
    public double RotationDegrees { get; set; } = 0.0; // -180..+180 degrees
    public bool FlipHorizontal { get; set; }
    public bool FlipVertical { get; set; }
    public double OpacityPercent { get; set; } = 100.0; // 0..100%
    public double VideoFadeInSeconds { get; set; } = 0.0;
    public double VideoFadeOutSeconds { get; set; } = 0.0;
    public double CropTopPercent { get; set; } = 0.0; // 0..49%
    public double CropBottomPercent { get; set; } = 0.0;
    public double CropLeftPercent { get; set; } = 0.0;
    public double CropRightPercent { get; set; } = 0.0;
    public ClipBlendMode BlendMode { get; set; } = ClipBlendMode.Normal;

    // Speed & duration properties (bidirectional linkage)
    public double SpeedPercent { get; set; } = 100.0; // 10..800% (magnitude)
    public bool IsReversed { get; set; }              // 倒放（视频/音频均生效）

    // Audio gain & fade properties (applied in preview & encode export)
    public double VolumeDb { get; set; } = 0.0; // -60..+24 dB (<= -59.5 = mute)
    public double FadeInSeconds { get; set; } = 0.0;
    public double FadeOutSeconds { get; set; } = 0.0;

    [JsonIgnore]
    public double SourceSpan => Math.Max(0.01, SourceOut - SourceIn);

    [JsonIgnore]
    public double SpeedFactor => Math.Clamp(SpeedPercent, 10.0, 800.0) / 100.0;

    [JsonIgnore]
    public bool HasCustomSpeed => Math.Abs(SpeedPercent - 100.0) > 0.05;

    [JsonIgnore]
    public bool HasCustomAudio =>
        Math.Abs(VolumeDb) > 0.05 ||
        FadeInSeconds > 0.01 ||
        FadeOutSeconds > 0.01;

    [JsonIgnore]
    public bool HasCustomTransform =>
        FitCover ||
        Math.Abs(RotationDegrees) > 0.05 ||
        FlipHorizontal ||
        FlipVertical ||
        BlendMode != ClipBlendMode.Normal ||
        CropTopPercent > 0.05 ||
        CropBottomPercent > 0.05 ||
        CropLeftPercent > 0.05 ||
        CropRightPercent > 0.05 ||
        Math.Abs(ScaleXPercent - 100.0) > 0.05 ||
        Math.Abs(ScaleYPercent - 100.0) > 0.05 ||
        Math.Abs(PositionXPercent) > 0.05 ||
        Math.Abs(PositionYPercent) > 0.05 ||
        OpacityPercent < 99.95 ||
        VideoFadeInSeconds > 0.01 ||
        VideoFadeOutSeconds > 0.01;

    [JsonIgnore]
    public double Duration => Math.Max(0.05, SourceSpan / SpeedFactor);

    [JsonIgnore]
    public double TimelineEnd => TimelineStart + Duration;

    public double TimelineToSourceTime(double timelineSec)
    {
        double elapsed = Math.Max(0, timelineSec - TimelineStart) * SpeedFactor;
        double src = IsReversed ? SourceOut - elapsed : SourceIn + elapsed;
        return Math.Clamp(src, SourceIn, SourceOut);
    }

    public double SourceToTimelineTime(double sourceSec)
    {
        double dist = IsReversed ? Math.Max(0, SourceOut - sourceSec) : Math.Max(0, sourceSec - SourceIn);
        return TimelineStart + dist / SpeedFactor;
    }

    public TimelineClip Clone() => new()
    {
        Id = Id,
        AssetId = AssetId,
        SourceStreamIndex = SourceStreamIndex,
        SourceTypeRelativeIndex = SourceTypeRelativeIndex,
        TrackId = TrackId,
        LinkGroupId = LinkGroupId,
        Label = Label,
        TimelineStart = TimelineStart,
        SourceIn = SourceIn,
        SourceOut = SourceOut,
        ColorHex = ColorHex,
        IsSelected = IsSelected,
        LockAspectScale = LockAspectScale,
        ScaleXPercent = ScaleXPercent,
        ScaleYPercent = ScaleYPercent,
        PositionXPercent = PositionXPercent,
        PositionYPercent = PositionYPercent,
        FitCover = FitCover,
        RotationDegrees = RotationDegrees,
        FlipHorizontal = FlipHorizontal,
        FlipVertical = FlipVertical,
        OpacityPercent = OpacityPercent,
        VideoFadeInSeconds = VideoFadeInSeconds,
        VideoFadeOutSeconds = VideoFadeOutSeconds,
        CropTopPercent = CropTopPercent,
        CropBottomPercent = CropBottomPercent,
        CropLeftPercent = CropLeftPercent,
        CropRightPercent = CropRightPercent,
        BlendMode = BlendMode,
        SpeedPercent = SpeedPercent,
        IsReversed = IsReversed,
        VolumeDb = VolumeDb,
        FadeInSeconds = FadeInSeconds,
        FadeOutSeconds = FadeOutSeconds
    };
}

public sealed class TimelineTrack
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string SubLabel { get; set; } = string.Empty;
    public TrackKind Kind { get; set; }
    public bool IsMuted { get; set; }
    public bool IsHidden { get; set; }
    public bool IsLocked { get; set; }
    public bool IsSolo { get; set; }
    public double Height { get; set; } = 64;
    public List<TimelineClip> Clips { get; set; } = new();

    public TimelineTrack Clone() => new()
    {
        Id = Id,
        Name = Name,
        SubLabel = SubLabel,
        Kind = Kind,
        IsMuted = IsMuted,
        IsHidden = IsHidden,
        IsLocked = IsLocked,
        IsSolo = IsSolo,
        Height = Height,
        Clips = Clips.Select(c => c.Clone()).ToList()
    };
}

public sealed class TimelineSnapshot
{
    public List<TimelineTrack> Tracks { get; set; } = new();
    public List<TimelineMarker> Markers { get; set; } = new();
    public double PlayheadSeconds { get; set; }
    public string Description { get; set; } = string.Empty;

    public static TimelineSnapshot Capture(
        IEnumerable<TimelineTrack> tracks,
        double playhead,
        string description = "",
        IEnumerable<TimelineMarker>? markers = null)
    {
        return new TimelineSnapshot
        {
            Tracks = tracks.Select(t => t.Clone()).ToList(),
            Markers = markers?.Select(m => m.Clone()).ToList() ?? new List<TimelineMarker>(),
            PlayheadSeconds = playhead,
            Description = description
        };
    }

    public List<TimelineTrack> RestoreTracks() => Tracks.Select(t => t.Clone()).ToList();
    public List<TimelineMarker> RestoreMarkers() => Markers.Select(m => m.Clone()).ToList();
}

public sealed class UndoRedoManager
{
    private readonly Stack<TimelineSnapshot> _undo = new();
    private readonly Stack<TimelineSnapshot> _redo = new();
    private readonly int _maxSteps;

    public UndoRedoManager(int maxSteps = 100)
    {
        _maxSteps = maxSteps;
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    public void PushUndo(TimelineSnapshot snapshot)
    {
        _undo.Push(snapshot);
        _redo.Clear();

        if (_undo.Count > _maxSteps)
        {
            var items = _undo.ToArray().Take(_maxSteps).Reverse().ToList();
            _undo.Clear();
            foreach (var item in items) _undo.Push(item);
        }
    }

    public TimelineSnapshot? Undo(TimelineSnapshot current)
    {
        if (_undo.Count == 0) return null;
        _redo.Push(current);
        return _undo.Pop();
    }

    public TimelineSnapshot? Redo(TimelineSnapshot current)
    {
        if (_redo.Count == 0) return null;
        _undo.Push(current);
        return _redo.Pop();
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

public sealed class ExportOptions
{
    public ExportMode Mode { get; set; } = ExportMode.Lossless;
    public MultiVideoExportMode MultiVideoMode { get; set; } = MultiVideoExportMode.SeparateTracks;
    public bool UseSmartCut { get; set; }
    public bool BatchSeparateSegments { get; set; }
    public TrackExportFilter TrackFilter { get; set; } = TrackExportFilter.All;
    public string ContainerFormat { get; set; } = "mkv";

    // Encode options (Mbps for CBR/VBR matching Premiere/NLE convention)
    public EncoderBackend EncoderBackend { get; set; } = EncoderBackend.GpuNvenc;
    public string VideoCodec { get; set; } = "h264"; // h264, hevc, av1
    public RateControlMode RateControl { get; set; } = RateControlMode.Vbr;
    public double TargetBitrateMbps { get; set; } = 15.0;
    public double MaxBitrateMbps { get; set; } = 22.0;
    public int CrfValue { get; set; } = 21;
    public string Preset { get; set; } = "fast";
    public int? TargetWidth { get; set; }
    public int? TargetHeight { get; set; }
    public double? TargetFps { get; set; }
    public string AudioCodec { get; set; } = "aac"; // aac, copy, flac, mp3, opus
    public int AudioBitrateKbps { get; set; } = 192;
}

public sealed class ExportEstimate
{
    public long EstimatedBytes { get; set; }
    public double TotalDurationSeconds { get; set; }
    public int SegmentCount { get; set; }
    public string SummaryText { get; set; } = string.Empty;
    public string DetailText { get; set; } = string.Empty;
}

public sealed class ExportProgressReport
{
    public double Fraction { get; set; } // 0..1
    public string Stage { get; set; } = string.Empty;
    public string SpeedText { get; set; } = string.Empty;
    public string SizeText { get; set; } = string.Empty;
}

public sealed class ProjectFileData
{
    public string Version { get; set; } = "1.7.0";
    public string AppName { get; set; } = "雀剪";
    public ProjectBaseline? Baseline { get; set; }
    public List<string> MediaFilePaths { get; set; } = new();
    public Dictionary<string, string> MediaIdByPath { get; set; } = new();
    public List<TimelineTrack> Tracks { get; set; } = new();
    public List<TimelineMarker> Markers { get; set; } = new();
    public double PlayheadSeconds { get; set; }
    public bool SnapEnabled { get; set; } = true;
    public bool AutoFillGapEnabled { get; set; }
}
