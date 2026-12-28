using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QueJian.Models;

namespace QueJian.Controls;

/// <summary>
/// High-refresh (120–200 FPS) custom DrawingContext multi-track NLE timeline control.
/// Aggressively cached (brushes, FormattedText, frozen waveform StreamGeometries, zero-LINQ OnRender)
/// for sub-millisecond frame rendering. Supports cross-track dragging, strict same-track non-overlap,
/// dynamic 1/4-width zoom out, bottom-up video layering (V1 bottom -> V2/V3 top), Solo (S) button,
/// and Chinese hover ToolTips on track controls.
/// </summary>
public sealed class HighFpsTimelineControl : FrameworkElement
{
    public const double HeaderWidth = 296;
    public const double RulerHeight = 30;
    public const string MediaAssetDragFormat = "QueJian.MediaAssetId";
    private const double AbsoluteMinPixelsPerSecond = 0.01;
    private const double MaxPixelsPerSecond = 450;
    private const double SnapThresholdPx = 10;
    private const double EdgeTrimHitPx = 7;

    // Theme-aware brushes & pens (swapped cleanly by ApplyTheme without per-frame GC)
    private Brush BgCanvasBrush = Freeze(new SolidColorBrush(Color.FromRgb(18, 18, 21)));
    private Brush BgRulerBrush = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 32)));
    private Brush BgHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 32)));
    private Brush BgTrackEvenBrush = Freeze(new SolidColorBrush(Color.FromRgb(21, 21, 26)));
    private Brush BgTrackOddBrush = Freeze(new SolidColorBrush(Color.FromRgb(25, 25, 31)));
    private readonly Brush BgBadgeVideo = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private readonly Brush BgBadgeAudio = Freeze(new SolidColorBrush(Color.FromRgb(13, 148, 136)));
    private readonly Brush BgBadgeSub = Freeze(new SolidColorBrush(Color.FromRgb(217, 119, 6)));
    private Brush DimOverlayBrush = Freeze(new SolidColorBrush(Color.FromArgb(145, 8, 8, 12)));
    private Brush MarqueeFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(42, 59, 130, 246)));
    private readonly Brush WaveformBrush = Freeze(new SolidColorBrush(Color.FromArgb(190, 110, 231, 183)));
    private readonly Brush ClipLabelBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(168, 10, 12, 18)));
    private readonly Brush ImageTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(40, 24, 16, 48)));
    private readonly Brush VideoTintBrush = Freeze(new SolidColorBrush(Color.FromArgb(55, 8, 14, 28)));
    private readonly Brush DropTargetHighlightBrush = Freeze(new SolidColorBrush(Color.FromArgb(38, 59, 130, 246)));
    private readonly Brush DropGhostFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(72, 59, 130, 246)));
    private readonly Brush ReversePillBrush = Freeze(new SolidColorBrush(Color.FromArgb(220, 147, 51, 234)));
    private readonly Brush MarkerBrush = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));
    private readonly Brush MarkerLabelBgBrush = Freeze(new SolidColorBrush(Color.FromArgb(215, 180, 83, 9)));
    private Brush BtnOffBrush = Freeze(new SolidColorBrush(Color.FromRgb(38, 38, 48)));
    private Brush BtnOffTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(228, 228, 231)));
    private readonly Brush BtnMuteOnBrush = Freeze(new SolidColorBrush(Color.FromRgb(220, 38, 38)));
    private readonly Brush BtnHideOnBrush = Freeze(new SolidColorBrush(Color.FromRgb(217, 119, 6)));
    private readonly Brush BtnLockOnBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
    private readonly Brush BtnSoloOnBrush = Freeze(new SolidColorBrush(Color.FromRgb(202, 138, 4)));
    private Brush BtnExtractBrush = Freeze(new SolidColorBrush(Color.FromRgb(30, 58, 95)));
    private Brush PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
    private Brush TextLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 242, 244)));
    private Brush TextSubBrush = Freeze(new SolidColorBrush(Color.FromRgb(161, 161, 170)));
    private Brush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(113, 113, 122)));
    private readonly Brush WhiteBrush = Brushes.White;

    private Pen DividerPen = FreezePen(Color.FromRgb(44, 44, 54), 1);
    private Pen RulerTickMajorPen = FreezePen(Color.FromRgb(113, 113, 122), 1);
    private Pen RulerTickMinorPen = FreezePen(Color.FromRgb(58, 58, 70), 1);
    private readonly Pen SelectedClipPen = FreezePen(Color.FromRgb(250, 204, 21), 2);
    private Pen UnselectedClipPen = FreezePen(Color.FromArgb(110, 255, 255, 255), 0.8);
    private Pen PlayheadPen = FreezePen(Color.FromRgb(59, 130, 246), 2);
    private readonly Pen KeyframePen = FreezePen(Color.FromArgb(215, 251, 191, 36), 1.2);
    private readonly Pen SnapLinePen = FreezePen(Color.FromRgb(250, 204, 21), 1.5);
    private readonly Pen RazorPen = FreezePen(Color.FromRgb(239, 68, 68), 1.5, new double[] { 4, 3 });
    private Pen MarqueePen = FreezePen(Color.FromRgb(59, 130, 246), 1.2);
    private Pen BtnBorderPen = FreezePen(Color.FromRgb(64, 64, 78), 0.8);
    private readonly Pen DropTargetPen = FreezePen(Color.FromRgb(59, 130, 246), 1.8);
    private readonly Pen DropGhostPen = FreezePen(Color.FromRgb(96, 165, 250), 1.8, new double[] { 5, 3 });
    private readonly Pen MarkerLinePen = FreezePen(Color.FromArgb(150, 245, 158, 11), 1.2, new double[] { 4, 4 });

    // High-FPS Render Caches (zero per-frame allocations!)
    private readonly Dictionary<string, Brush> _clipBrushCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string text, int size10, int brushKey, bool mono), FormattedText> _textCache = new(256);
    private readonly Dictionary<(string clipId, int widthBucket, int srcHash), StreamGeometry> _waveformGeoCache = new(64);
    private readonly List<RectangleGeometry> _clipGeoPool = new(32);
    private int _clipGeoPoolIdx;
    private readonly StreamGeometry _playheadChevronGeo;
    private readonly TranslateTransform _playheadTransform = new();
    private double _cachedDpi = 1.0;

    private static readonly Typeface UiTypeface = new("Microsoft YaHei UI");
    private static readonly Typeface MonoTypeface = new("Consolas");

    private List<TimelineTrack> _tracks = new();
    private List<TimelineMarker> _markers = new();
    private Dictionary<string, MediaAsset> _assets = new();

    // Internal clipboard for Ctrl+C / Ctrl+V copy-paste
    private readonly List<(TrackKind Kind, string TrackId, int TrackIndex, TimelineClip Clip)> _clipboard = new();

    // Media Bin drag-and-drop ghost preview
    private MediaAsset? _dropGhostAsset;
    private double _dropGhostTime;
    private int _dropGhostTrackIndex = -1;

    private double _pixelsPerSecond = 85;
    private double _scrollX;
    private double _scrollY;
    private double _playheadSeconds;
    private double? _snapIndicatorTime;
    private double? _razorHoverTime;
    private bool _isPlaying;

    // Interaction state
    private enum DragMode { None, Scrub, MoveClip, TrimLeft, TrimRight, Marquee, Pan, ResizeTrackHeight }
    private DragMode _dragMode = DragMode.None;
    private Point _dragStartPt;
    private Point _dragCurrentPt;
    private double _panStartScrollX;
    private double _panStartScrollY;
    private TimelineClip? _activeDragClip;
    private TimelineTrack? _activeDragTrack;
    private TimelineTrack? _resizingTrack;
    private double _resizeTrackOriginHeight;
    private int _dragHoverTrackIndex = -1;
    private readonly Dictionary<string, double> _moveStartTimes = new();
    private double _trimOriginIn;
    private double _trimOriginOut;
    private double _trimOriginTimelineStart;
    private TimelineSnapshot? _pendingUndoSnapshot;
    private HeaderBtnKind _lastTooltipBtn = HeaderBtnKind.None;

    // High-FPS telemetry
    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
    private int _renderFrameCount;
    private double _currentUiFps;
    private double _lastFpsReportTime;

    private bool _dirty = true;
    private bool _continuousRedraw;
    private double _lastZoomTime;
    private double _cachedTotalDuration;
    private bool _totalDurationDirty = true;
    private double? _fixedCanvasDuration;

    public double? FixedCanvasDuration
    {
        get => _fixedCanvasDuration;
        set
        {
            _fixedCanvasDuration = value is > 0.05 ? value : null;
            _totalDurationDirty = true;
            RequestRedraw();
        }
    }

    public void InvalidateDurationCache() => _totalDurationDirty = true;

    public EditTool CurrentTool { get; set; } = EditTool.Select;
    public bool SnapEnabled { get; set; } = true;
    public bool AutoFillGapEnabled { get; set; }
    public bool LinkedEditEnabled { get; set; } = true;
    public bool ShowKeyframes { get; set; } = true;
    public bool ShowWaveforms { get; set; } = true;
    public bool ShowThumbnails { get; set; } = true;

    public double MaxZoomPps => MaxPixelsPerSecond;

    public double GetEffectiveMinPixelsPerSecond()
    {
        double availW = Math.Max(200, ActualWidth - HeaderWidth);
        double totalDur = GetTotalTimelineDuration();
        if (totalDur <= 0.5) return 0.5;
        return Math.Clamp((availW * 0.25) / totalDur, AbsoluteMinPixelsPerSecond, 8.0);
    }

    public double PixelsPerSecond
    {
        get => _pixelsPerSecond;
        set
        {
            double minPps = GetEffectiveMinPixelsPerSecond();
            var clamped = Math.Clamp(value, minPps, MaxPixelsPerSecond);
            if (Math.Abs(clamped - _pixelsPerSecond) > 0.0005)
            {
                _pixelsPerSecond = clamped;
                _lastZoomTime = _fpsWatch.Elapsed.TotalSeconds;
                RequestRedraw();
                ZoomChanged?.Invoke(_pixelsPerSecond);
            }
        }
    }

    public double PlayheadSeconds
    {
        get => _playheadSeconds;
        set
        {
            var clamped = Math.Max(0, value);
            if (Math.Abs(clamped - _playheadSeconds) > 0.0001)
            {
                _playheadSeconds = clamped;
                EnsurePlayheadVisibleDuringPlayback();
                RequestRedraw();
            }
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            _isPlaying = value;
            _continuousRedraw = value;
            RequestRedraw();
        }
    }

    public double CurrentUiFps => _currentUiFps;

    // Scrollbars two-way sync API
    public double ScrollX
    {
        get => _scrollX;
        set
        {
            double clamped = Math.Clamp(value, 0, GetMaxScrollX());
            if (Math.Abs(clamped - _scrollX) > 0.2)
            {
                _scrollX = clamped;
                RequestRedraw();
            }
        }
    }

    public double ScrollY
    {
        get => _scrollY;
        set
        {
            double clamped = Math.Clamp(value, 0, GetMaxScrollY());
            if (Math.Abs(clamped - _scrollY) > 0.2)
            {
                _scrollY = clamped;
                RequestRedraw();
            }
        }
    }

    public double GetViewportWidth() => Math.Max(50, ActualWidth - HeaderWidth);
    public double GetViewportHeight() => Math.Max(50, ActualHeight - RulerHeight);

    public double GetTotalTracksHeight()
    {
        double sum = 0;
        for (int i = 0; i < _tracks.Count; i++) sum += _tracks[i].Height;
        return sum;
    }

    public double GetMaxScrollX()
    {
        double contentW = (GetTotalTimelineDuration() + 8.0) * _pixelsPerSecond;
        return Math.Max(0, contentW - GetViewportWidth());
    }

    public double GetMaxScrollY() => Math.Max(0, GetTotalTracksHeight() + 40 - GetViewportHeight());

    public void AdjustAllTrackHeights(double deltaPx)
    {
        for (int i = 0; i < _tracks.Count; i++)
            _tracks[i].Height = Math.Clamp(_tracks[i].Height + deltaPx, 38, 180);
        _scrollY = Math.Clamp(_scrollY, 0, GetMaxScrollY());
        _waveformGeoCache.Clear();
        ScrollMetricsChanged?.Invoke();
        RequestRedraw();
    }

    public void ResetAllTrackHeights()
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            var tr = _tracks[i];
            tr.Height = tr.Kind == TrackKind.Subtitle ? 48 : (tr.Kind == TrackKind.Video ? 68 : 60);
        }
        _scrollY = Math.Clamp(_scrollY, 0, GetMaxScrollY());
        _waveformGeoCache.Clear();
        ScrollMetricsChanged?.Invoke();
        RequestRedraw();
    }

    // Events to notify MainWindow
    public event Action<double>? PlayheadScrubbed;
    public event Action? ScrubEnded;
    public event Action? ScrollMetricsChanged;
    public event Action<TimelineSnapshot>? UndoCheckpointRequested;
    public event Action? TimelineModified;
    public event Action? SelectionChanged;
    public event Action<TimelineClip?>? ActiveClipSelectionChanged;
    public event Action<double>? ZoomChanged;
    public event Action<double>? FpsUpdated;
    public event Action<TimelineTrack>? TrackExtractRequested;
    public event Action<TimelineTrack>? TrackRenameRequested;
    public event Action<TimelineTrack>? TrackDeleteRequested;
    public event Action? AddVideoTrackRequested;
    public event Action? AddAudioTrackRequested;
    public event Action<TimelineTrack>? TrackStateChanged;
    public event Action<string[]>? FilesDropped;
    public event Action<MediaAsset, double, int>? MediaAssetDroppedOnTimeline;
    public event Action<double>? MarkerAddRequested;
    public event Action<TimelineMarker>? MarkerRenameRequested;
    public event Action<TimelineMarker>? MarkerDeleteRequested;
    public event Action? FreezeFrameRequested;
    public event Action? ToggleReverseRequested;

    public HighFpsTimelineControl()
    {
        Focusable = true;
        AllowDrop = true;
        ClipToBounds = true;
        SnapsToDevicePixels = false;
        ToolTipService.SetInitialShowDelay(this, 220);
        ToolTipService.SetShowDuration(this, 6000);

        _playheadChevronGeo = new StreamGeometry();
        using (var ctx = _playheadChevronGeo.Open())
        {
            ctx.BeginFigure(new Point(-6, 0), true, true);
            ctx.LineTo(new Point(6, 0), true, false);
            ctx.LineTo(new Point(6, 9), true, false);
            ctx.LineTo(new Point(0, 16), true, false);
            ctx.LineTo(new Point(-6, 9), true, false);
        }
        _playheadChevronGeo.Freeze();

        Loaded += (_, _) => CompositionTarget.Rendering += OnCompositionRendering;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnCompositionRendering;
        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnFileDrop;
    }

    public void ApplyTheme(bool isDark)
    {
        if (isDark)
        {
            BgCanvasBrush = Freeze(new SolidColorBrush(Color.FromRgb(18, 18, 21)));
            BgRulerBrush = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 32)));
            BgHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(26, 26, 32)));
            BgTrackEvenBrush = Freeze(new SolidColorBrush(Color.FromRgb(21, 21, 26)));
            BgTrackOddBrush = Freeze(new SolidColorBrush(Color.FromRgb(25, 25, 31)));
            DimOverlayBrush = Freeze(new SolidColorBrush(Color.FromArgb(145, 8, 8, 12)));
            MarqueeFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(42, 59, 130, 246)));
            BtnOffBrush = Freeze(new SolidColorBrush(Color.FromRgb(38, 38, 48)));
            BtnOffTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(228, 228, 231)));
            BtnExtractBrush = Freeze(new SolidColorBrush(Color.FromRgb(30, 58, 95)));
            PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
            TextLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(241, 242, 244)));
            TextSubBrush = Freeze(new SolidColorBrush(Color.FromRgb(161, 161, 170)));
            TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(113, 113, 122)));
            DividerPen = FreezePen(Color.FromRgb(44, 44, 54), 1);
            RulerTickMajorPen = FreezePen(Color.FromRgb(113, 113, 122), 1);
            RulerTickMinorPen = FreezePen(Color.FromRgb(58, 58, 70), 1);
            UnselectedClipPen = FreezePen(Color.FromArgb(110, 255, 255, 255), 0.8);
            PlayheadPen = FreezePen(Color.FromRgb(59, 130, 246), 2);
            MarqueePen = FreezePen(Color.FromRgb(59, 130, 246), 1.2);
            BtnBorderPen = FreezePen(Color.FromRgb(64, 64, 78), 0.8);
        }
        else
        {
            BgCanvasBrush = Freeze(new SolidColorBrush(Color.FromRgb(243, 244, 246)));
            BgRulerBrush = Freeze(new SolidColorBrush(Color.FromRgb(229, 231, 235)));
            BgHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(249, 250, 251)));
            BgTrackEvenBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 255, 255)));
            BgTrackOddBrush = Freeze(new SolidColorBrush(Color.FromRgb(244, 246, 249)));
            DimOverlayBrush = Freeze(new SolidColorBrush(Color.FromArgb(115, 226, 232, 240)));
            MarqueeFillBrush = Freeze(new SolidColorBrush(Color.FromArgb(38, 37, 99, 235)));
            BtnOffBrush = Freeze(new SolidColorBrush(Color.FromRgb(235, 238, 243)));
            BtnOffTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(39, 39, 42)));
            BtnExtractBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
            PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(37, 99, 235)));
            TextLightBrush = Freeze(new SolidColorBrush(Color.FromRgb(24, 24, 27)));
            TextSubBrush = Freeze(new SolidColorBrush(Color.FromRgb(82, 82, 91)));
            TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(113, 113, 122)));
            DividerPen = FreezePen(Color.FromRgb(212, 216, 224), 1);
            RulerTickMajorPen = FreezePen(Color.FromRgb(113, 113, 122), 1);
            RulerTickMinorPen = FreezePen(Color.FromRgb(185, 192, 204), 1);
            UnselectedClipPen = FreezePen(Color.FromArgb(90, 15, 23, 42), 0.8);
            PlayheadPen = FreezePen(Color.FromRgb(37, 99, 235), 2);
            MarqueePen = FreezePen(Color.FromRgb(37, 99, 235), 1.2);
            BtnBorderPen = FreezePen(Color.FromRgb(203, 213, 225), 0.8);
        }
        _textCache.Clear();
        RequestRedraw();
    }

    public void BindData(List<TimelineTrack> tracks, Dictionary<string, MediaAsset> assets, List<TimelineMarker>? markers = null)
    {
        _tracks = tracks;
        _assets = assets;
        if (markers != null) _markers = markers;
        _waveformGeoCache.Clear();
        _totalDurationDirty = true;
        RequestRedraw();
    }

    public void BindMarkers(List<TimelineMarker> markers)
    {
        _markers = markers;
        RequestRedraw();
    }

    public bool HasClipboardClips => _clipboard.Count > 0;

    public void InvalidateWaveformCache() => _waveformGeoCache.Clear();

    public void RequestRedraw()
    {
        _dirty = true;
        _totalDurationDirty = true;
        InvalidateVisual();
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        _renderFrameCount++;
        double elapsed = _fpsWatch.Elapsed.TotalSeconds;
        if (elapsed - _lastFpsReportTime >= 0.45)
        {
            _currentUiFps = _renderFrameCount / Math.Max(0.001, elapsed - _lastFpsReportTime);
            _renderFrameCount = 0;
            _lastFpsReportTime = elapsed;
            FpsUpdated?.Invoke(_currentUiFps);
        }

        if (_continuousRedraw || _dirty || _dragMode != DragMode.None)
        {
            _dirty = false;
            InvalidateVisual();
        }
    }

    public void FitToContent()
    {
        double maxEnd = GetTotalTimelineDuration();
        double availW = Math.Max(200, ActualWidth - HeaderWidth - 40);
        if (maxEnd <= 0.5)
        {
            PixelsPerSecond = 85;
            _scrollX = 0;
            RequestRedraw();
            return;
        }

        PixelsPerSecond = Math.Clamp(availW / maxEnd, GetEffectiveMinPixelsPerSecond(), MaxPixelsPerSecond);
        _scrollX = 0;
        RequestRedraw();
    }

    public double GetTotalTimelineDuration()
    {
        if (!_totalDurationDirty) return _cachedTotalDuration;
        double max = 0;
        for (int i = 0; i < _tracks.Count; i++)
        {
            var clips = _tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
            {
                double end = clips[j].TimelineEnd;
                if (end > max) max = end;
            }
        }
        if (_fixedCanvasDuration is > 0.05 && _fixedCanvasDuration.Value > max)
            max = _fixedCanvasDuration.Value;
        _cachedTotalDuration = max;
        _totalDurationDirty = false;
        return max;
    }

    public void UpdateCursorForTool()
    {
        Cursor = CurrentTool == EditTool.Razor ? Cursors.Cross : Cursors.Arrow;
    }

    private void EnsurePlayheadVisibleDuringPlayback()
    {
        if (!_isPlaying || ActualWidth <= HeaderWidth + 40) return;
        double viewW = ActualWidth - HeaderWidth;
        double px = TimeToX(_playheadSeconds);
        if (px > ActualWidth - 40)
            _scrollX = Math.Max(0, _playheadSeconds * _pixelsPerSecond - viewW * 0.2);
        else if (px < HeaderWidth + 8)
            _scrollX = Math.Max(0, _playheadSeconds * _pixelsPerSecond - 20);
    }

    private double TimeToX(double seconds) => HeaderWidth + seconds * _pixelsPerSecond - _scrollX;
    private double XToTime(double x) => Math.Max(0, (x - HeaderWidth + _scrollX) / _pixelsPerSecond);

    private double GetTrackTopY(int trackIndex)
    {
        double y = RulerHeight - _scrollY;
        for (int i = 0; i < trackIndex && i < _tracks.Count; i++)
            y += _tracks[i].Height;
        return y;
    }

    private int HitTestTrackIndex(double y)
    {
        if (y < RulerHeight) return -1;
        double curY = RulerHeight - _scrollY;
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (y >= curY && y < curY + _tracks[i].Height) return i;
            curY += _tracks[i].Height;
        }
        return -1;
    }

    private (TimelineTrack track, TimelineClip clip, bool nearLeft, bool nearRight)? HitTestClip(Point pt)
    {
        if (pt.X < HeaderWidth || pt.Y < RulerHeight) return null;
        int ti = HitTestTrackIndex(pt.Y);
        if (ti < 0) return null;
        var track = _tracks[ti];
        for (int i = track.Clips.Count - 1; i >= 0; i--)
        {
            var clip = track.Clips[i];
            double x1 = TimeToX(clip.TimelineStart);
            double x2 = TimeToX(clip.TimelineEnd);
            if (pt.X >= x1 - 2 && pt.X <= x2 + 2)
            {
                bool nearLeft = Math.Abs(pt.X - x1) <= EdgeTrimHitPx && (x2 - x1) > 18;
                bool nearRight = Math.Abs(pt.X - x2) <= EdgeTrimHitPx && (x2 - x1) > 18;
                return (track, clip, nearLeft, nearRight);
            }
        }
        return null;
    }

    private double ApplySnap(double candidateTime, IEnumerable<string>? excludeClipIds = null, bool showLine = true)
    {
        if (!SnapEnabled)
        {
            if (showLine) _snapIndicatorTime = null;
            return candidateTime;
        }

        double bestDistPx = SnapThresholdPx;
        double? bestTime = null;
        HashSet<string>? exclude = excludeClipIds != null ? new HashSet<string>(excludeClipIds) : null;

        void Consider(double t)
        {
            double dist = Math.Abs((t - candidateTime) * _pixelsPerSecond);
            if (dist < bestDistPx)
            {
                bestDistPx = dist;
                bestTime = t;
            }
        }

        Consider(0);
        Consider(_playheadSeconds);

        for (int i = 0; i < _markers.Count; i++)
            Consider(_markers[i].TimeSeconds);

        for (int i = 0; i < _tracks.Count; i++)
        {
            var tr = _tracks[i];
            for (int j = 0; j < tr.Clips.Count; j++)
            {
                var c = tr.Clips[j];
                if (exclude != null && exclude.Contains(c.Id)) continue;
                Consider(c.TimelineStart);
                Consider(c.TimelineEnd);

                if (ShowKeyframes && tr.Kind == TrackKind.Video && _assets.TryGetValue(c.AssetId, out var asset))
                {
                    var kfs = asset.Keyframes;
                    for (int k = 0; k < kfs.Count; k++)
                    {
                        double kf = kfs[k];
                        if (kf >= c.SourceIn && kf <= c.SourceOut)
                            Consider(c.SourceToTimelineTime(kf));
                    }
                }
            }
        }

        if (showLine) _snapIndicatorTime = bestTime;
        return bestTime ?? candidateTime;
    }

    /// <summary>
    /// Strict non-overlap solver for a single clip moving to desiredStart on a given track.
    /// Snaps flush against stationary neighbors or returns fallbackStart if no gap fits.
    /// </summary>
    private static double ResolveMoveOverlap(
        TimelineTrack track,
        HashSet<string> movingIds,
        double desiredStart,
        double duration,
        double fallbackStart)
    {
        desiredStart = Math.Max(0, desiredStart);
        var stationary = new List<TimelineClip>(track.Clips.Count);
        for (int i = 0; i < track.Clips.Count; i++)
        {
            var c = track.Clips[i];
            if (!movingIds.Contains(c.Id)) stationary.Add(c);
        }
        if (stationary.Count == 0) return desiredStart;
        stationary.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));

        bool OverlapsAny(double start)
        {
            double end = start + duration;
            for (int i = 0; i < stationary.Count; i++)
            {
                if (start < stationary[i].TimelineEnd - 0.002 && end > stationary[i].TimelineStart + 0.002)
                    return true;
            }
            return false;
        }

        if (!OverlapsAny(desiredStart)) return desiredStart;

        double bestCandidate = fallbackStart;
        double bestDist = double.MaxValue;
        bool found = false;

        for (int i = 0; i < stationary.Count; i++)
        {
            var st = stationary[i];
            double leftCand = Math.Max(0, st.TimelineStart - duration);
            if (!OverlapsAny(leftCand))
            {
                double d = Math.Abs(leftCand - desiredStart);
                if (d < bestDist) { bestDist = d; bestCandidate = leftCand; found = true; }
            }

            double rightCand = st.TimelineEnd;
            if (!OverlapsAny(rightCand))
            {
                double d = Math.Abs(rightCand - desiredStart);
                if (d < bestDist) { bestDist = d; bestCandidate = rightCand; found = true; }
            }
        }

        if (found) return bestCandidate;
        return !OverlapsAny(fallbackStart) ? fallbackStart : stationary[^1].TimelineEnd;
    }

    /// <summary>
    /// Ensures zero overlaps on a clip's track after its speed/duration changed by pushing later clips right.
    /// </summary>
    public void ResolveOverlapsAfterResize(TimelineClip resizedClip)
    {
        TimelineTrack? track = null;
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (_tracks[i].Id == resizedClip.TrackId) { track = _tracks[i]; break; }
        }
        if (track == null || track.Clips.Count <= 1) return;

        track.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        for (int i = 1; i < track.Clips.Count; i++)
        {
            var prev = track.Clips[i - 1];
            var cur = track.Clips[i];
            if (cur.TimelineStart < prev.TimelineEnd - 0.001)
                cur.TimelineStart = prev.TimelineEnd;
        }
        RequestRedraw();
    }

    private List<TimelineClip> GetLinkedOrSingle(TimelineClip clip)
    {
        if (!LinkedEditEnabled || string.IsNullOrWhiteSpace(clip.LinkGroupId))
            return new List<TimelineClip> { clip };

        var list = new List<TimelineClip>();
        for (int i = 0; i < _tracks.Count; i++)
        {
            var clips = _tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
            {
                if (clips[j].LinkGroupId == clip.LinkGroupId)
                    list.Add(clips[j]);
            }
        }
        return list.Count > 0 ? list : new List<TimelineClip> { clip };
    }

    public void ClearSelection()
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            var clips = _tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
                clips[j].IsSelected = false;
        }
    }

    public TimelineClip? GetPrimarySelectedClip()
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            var clips = _tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
                if (clips[j].IsSelected) return clips[j];
        }
        return null;
    }

    private void RaiseSelectionChanged()
    {
        SelectionChanged?.Invoke();
        ActiveClipSelectionChanged?.Invoke(GetPrimarySelectedClip());
    }

    public List<TimelineClip> GetSelectedClips()
    {
        var list = new List<TimelineClip>();
        for (int i = 0; i < _tracks.Count; i++)
        {
            var clips = _tracks[i].Clips;
            for (int j = 0; j < clips.Count; j++)
                if (clips[j].IsSelected) list.Add(clips[j]);
        }
        return list;
    }

    private void PushUndoNow(string desc)
    {
        UndoCheckpointRequested?.Invoke(TimelineSnapshot.Capture(_tracks, _playheadSeconds, desc, _markers));
    }

    private void SplitAtTime(double splitTime, TimelineTrack? specificTrack)
    {
        var targets = new List<(TimelineTrack track, TimelineClip clip)>();
        var candidateTracks = specificTrack != null && !LinkedEditEnabled
            ? new[] { specificTrack }
            : _tracks.ToArray();

        foreach (var tr in candidateTracks)
        {
            if (tr.IsLocked) continue;
            foreach (var c in tr.Clips)
            {
                if (splitTime > c.TimelineStart + 0.04 && splitTime < c.TimelineEnd - 0.04)
                    targets.Add((tr, c));
            }
        }

        if (targets.Count == 0) return;

        PushUndoNow("剃刀分割");
        var newLinkGroupMap = new Dictionary<string, string>();
        ClearSelection();

        foreach (var (tr, orig) in targets)
        {
            double splitSrc = orig.TimelineToSourceTime(splitTime);
            string rightLink = "";
            if (!string.IsNullOrWhiteSpace(orig.LinkGroupId))
            {
                if (!newLinkGroupMap.TryGetValue(orig.LinkGroupId, out rightLink!))
                {
                    rightLink = Guid.NewGuid().ToString("N");
                    newLinkGroupMap[orig.LinkGroupId] = rightLink;
                }
            }

            var right = orig.Clone();
            right.Id = Guid.NewGuid().ToString("N");
            right.TimelineStart = splitTime;
            right.SourceIn = splitSrc;
            right.LinkGroupId = rightLink;
            right.IsSelected = true;

            orig.SourceOut = splitSrc;
            orig.IsSelected = false;

            tr.Clips.Add(right);
            tr.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        }

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
    }

    public void SplitAtPlayhead() => SplitAtTime(_playheadSeconds, null);

    public int CopySelectedClips()
    {
        var selected = GetSelectedClips();
        if (selected.Count == 0) return 0;

        var copySet = new HashSet<string>();
        foreach (var s in selected)
            foreach (var lc in GetLinkedOrSingle(s))
                copySet.Add(lc.Id);

        _clipboard.Clear();
        for (int ti = 0; ti < _tracks.Count; ti++)
        {
            var tr = _tracks[ti];
            foreach (var c in tr.Clips)
            {
                if (copySet.Contains(c.Id))
                    _clipboard.Add((tr.Kind, tr.Id, ti, c.Clone()));
            }
        }
        return _clipboard.Count;
    }

    public int PasteClipsAtPlayhead(double? targetTime = null)
    {
        if (_clipboard.Count == 0) return 0;

        double anchor = Math.Max(0, targetTime ?? _playheadSeconds);
        double minStart = _clipboard.Min(item => item.Clip.TimelineStart);
        double shift = anchor - minStart;

        PushUndoNow("粘贴片段");
        ClearSelection();
        var linkMap = new Dictionary<string, string>();
        var pasted = new List<(TimelineTrack track, TimelineClip clip)>();

        foreach (var (kind, trackId, trackIndex, template) in _clipboard)
        {
            TimelineTrack? targetTrack = _tracks.FirstOrDefault(t => t.Id == trackId && t.Kind == kind && !t.IsLocked);
            if (targetTrack == null && trackIndex >= 0 && trackIndex < _tracks.Count && _tracks[trackIndex].Kind == kind && !_tracks[trackIndex].IsLocked)
                targetTrack = _tracks[trackIndex];
            targetTrack ??= _tracks.FirstOrDefault(t => t.Kind == kind && !t.IsLocked);
            if (targetTrack == null) continue;

            var copy = template.Clone();
            copy.Id = Guid.NewGuid().ToString("N");
            copy.TrackId = targetTrack.Id;
            double desired = Math.Max(0, template.TimelineStart + shift);
            copy.TimelineStart = ResolveMoveOverlap(targetTrack, new HashSet<string>(), desired, copy.Duration, desired);
            copy.IsSelected = true;

            if (!string.IsNullOrWhiteSpace(template.LinkGroupId))
            {
                if (!linkMap.TryGetValue(template.LinkGroupId, out var newLink))
                {
                    newLink = Guid.NewGuid().ToString("N");
                    linkMap[template.LinkGroupId] = newLink;
                }
                copy.LinkGroupId = newLink;
            }

            targetTrack.Clips.Add(copy);
            targetTrack.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
            pasted.Add((targetTrack, copy));
        }

        if (pasted.Count == 0) return 0;

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
        return pasted.Count;
    }

    public bool DuplicateSelectedClips()
    {
        var selected = GetSelectedClips();
        if (selected.Count == 0) return false;

        double maxEnd = selected.Max(c => c.TimelineEnd);
        double minStart = selected.Min(c => c.TimelineStart);
        double offset = Math.Max(0.1, maxEnd - minStart);

        PushUndoNow("复制选中片段");
        var linkMap = new Dictionary<string, string>();
        ClearSelection();

        var newlyCreated = new List<(TimelineTrack track, TimelineClip clip)>();
        foreach (var tr in _tracks)
        {
            if (tr.IsLocked) continue;
            foreach (var orig in selected.Where(c => c.TrackId == tr.Id).ToList())
            {
                var copy = orig.Clone();
                copy.Id = Guid.NewGuid().ToString("N");
                copy.TimelineStart = ResolveMoveOverlap(tr, new HashSet<string>(), orig.TimelineStart + offset, copy.Duration, orig.TimelineStart + offset);
                copy.IsSelected = true;
                if (!string.IsNullOrWhiteSpace(orig.LinkGroupId))
                {
                    if (!linkMap.TryGetValue(orig.LinkGroupId, out var newLink))
                    {
                        newLink = Guid.NewGuid().ToString("N");
                        linkMap[orig.LinkGroupId] = newLink;
                    }
                    copy.LinkGroupId = newLink;
                }
                newlyCreated.Add((tr, copy));
            }
        }

        if (newlyCreated.Count == 0) return false;

        foreach (var (tr, copy) in newlyCreated)
        {
            tr.Clips.Add(copy);
            tr.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        }

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
        return true;
    }

    public bool UnlinkSelectedClips()
    {
        var selected = GetSelectedClips();
        if (selected.Count == 0) return false;

        var linkGroups = selected
            .Where(c => !string.IsNullOrWhiteSpace(c.LinkGroupId))
            .Select(c => c.LinkGroupId)
            .ToHashSet();
        if (linkGroups.Count == 0) return false;

        PushUndoNow("解除音画联动");
        foreach (var tr in _tracks)
        {
            foreach (var c in tr.Clips)
            {
                if (linkGroups.Contains(c.LinkGroupId))
                    c.LinkGroupId = string.Empty;
            }
        }

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
        return true;
    }

    public bool ResetSelectedClipsAttributes()
    {
        var selected = GetSelectedClips();
        if (selected.Count == 0) return false;

        PushUndoNow("重置画面变换与变速");
        foreach (var c in selected)
        {
            c.LockAspectScale = true;
            c.ScaleXPercent = 100.0;
            c.ScaleYPercent = 100.0;
            c.PositionXPercent = 0.0;
            c.PositionYPercent = 0.0;
            c.FitCover = false;
            c.RotationDegrees = 0;
            c.FlipHorizontal = false;
            c.FlipVertical = false;
            c.CropTopPercent = 0;
            c.CropBottomPercent = 0;
            c.CropLeftPercent = 0;
            c.CropRightPercent = 0;
            c.BlendMode = ClipBlendMode.Normal;
            c.OpacityPercent = 100.0;
            c.VideoFadeInSeconds = 0.0;
            c.VideoFadeOutSeconds = 0.0;
            c.SpeedPercent = 100.0;
            c.IsReversed = false;
            c.VolumeDb = 0.0;
            c.FadeInSeconds = 0.0;
            c.FadeOutSeconds = 0.0;
            ResolveOverlapsAfterResize(c);
        }

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
        return true;
    }

    public bool DeleteSelectedClips()
    {
        var selected = GetSelectedClips();
        if (selected.Count == 0) return false;

        var selectedIds = selected.Select(c => c.Id).ToHashSet();
        var affectedTracks = new HashSet<TimelineTrack>();
        foreach (var tr in _tracks)
        {
            if (tr.IsLocked) continue;
            if (tr.Clips.Any(c => selectedIds.Contains(c.Id)))
                affectedTracks.Add(tr);
        }

        if (affectedTracks.Count == 0) return false;

        PushUndoNow("删除片段");
        foreach (var tr in affectedTracks)
        {
            tr.Clips.RemoveAll(c => selectedIds.Contains(c.Id));
            if (AutoFillGapEnabled)
                CloseGapsOnTrack(tr);
        }

        TimelineModified?.Invoke();
        RaiseSelectionChanged();
        RequestRedraw();
        return true;
    }

    public void CloseAllGaps()
    {
        bool anyChange = false;
        foreach (var tr in _tracks)
        {
            if (tr.IsLocked || tr.Clips.Count == 0) continue;
            var sorted = tr.Clips.OrderBy(c => c.TimelineStart).ToList();
            double cursor = 0;
            foreach (var c in sorted)
            {
                if (Math.Abs(c.TimelineStart - cursor) > 0.001) { anyChange = true; break; }
                cursor += c.Duration;
            }
            if (anyChange) break;
        }

        if (!anyChange) return;
        PushUndoNow("自动填空消除空隙");
        foreach (var tr in _tracks)
        {
            if (!tr.IsLocked) CloseGapsOnTrack(tr);
        }

        TimelineModified?.Invoke();
        RequestRedraw();
    }

    private static void CloseGapsOnTrack(TimelineTrack track)
    {
        track.Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
        double cursor = 0;
        foreach (var c in track.Clips)
        {
            c.TimelineStart = cursor;
            cursor += c.Duration;
        }
    }

    #region Header Button Hit-Testing & Hover ToolTips
    private enum HeaderBtnKind { None, Mute, Hide, Lock, Solo, Extract }

    private static Rect GetHeaderButtonRect(double trackTopY, HeaderBtnKind btn)
    {
        double y = trackTopY + 33;
        double h = 20;
        return btn switch
        {
            HeaderBtnKind.Mute => new Rect(8, y, 22, h),
            HeaderBtnKind.Hide => new Rect(33, y, 22, h),
            HeaderBtnKind.Lock => new Rect(58, y, 22, h),
            HeaderBtnKind.Solo => new Rect(83, y, 22, h),
            HeaderBtnKind.Extract => new Rect(109, y, 38, h),
            _ => Rect.Empty
        };
    }

    private (TimelineTrack track, HeaderBtnKind btn)? HitTestHeaderButton(Point pt)
    {
        if (pt.X > HeaderWidth || pt.Y < RulerHeight) return null;
        int ti = HitTestTrackIndex(pt.Y);
        if (ti < 0) return null;
        double topY = GetTrackTopY(ti);
        var tr = _tracks[ti];

        if (GetHeaderButtonRect(topY, HeaderBtnKind.Mute).Contains(pt)) return (tr, HeaderBtnKind.Mute);
        if (GetHeaderButtonRect(topY, HeaderBtnKind.Hide).Contains(pt)) return (tr, HeaderBtnKind.Hide);
        if (GetHeaderButtonRect(topY, HeaderBtnKind.Lock).Contains(pt)) return (tr, HeaderBtnKind.Lock);
        if (GetHeaderButtonRect(topY, HeaderBtnKind.Solo).Contains(pt)) return (tr, HeaderBtnKind.Solo);
        if (GetHeaderButtonRect(topY, HeaderBtnKind.Extract).Contains(pt)) return (tr, HeaderBtnKind.Extract);
        return null;
    }

    private TimelineTrack? HitTestTrackBottomEdge(Point pt)
    {
        if (pt.X > HeaderWidth || pt.Y < RulerHeight) return null;
        double curY = RulerHeight - _scrollY;
        for (int i = 0; i < _tracks.Count; i++)
        {
            double bottom = curY + _tracks[i].Height;
            if (Math.Abs(pt.Y - bottom) <= 4.5)
                return _tracks[i];
            curY = bottom;
        }
        return null;
    }

    private void UpdateHeaderHoverToolTip(HeaderBtnKind btn)
    {
        if (btn == _lastTooltipBtn) return;
        _lastTooltipBtn = btn;
        ToolTip = btn switch
        {
            HeaderBtnKind.Mute => "静音 (Mute)：关闭此轨道声音（预览与导出均生效）",
            HeaderBtnKind.Hide => "隐藏 (Hide)：隐藏此轨道画面或字幕（预览与导出均生效）",
            HeaderBtnKind.Lock => "锁定 (Lock)：锁定此轨道，防止误切、误拖或误删",
            HeaderBtnKind.Solo => "独奏 (Solo)：仅保留点亮独奏的同类轨道，其余同类轨道自动静音/隐藏",
            HeaderBtnKind.Extract => "无损抽轨：将此轨道单独无损提取保存为一个文件",
            _ => null
        };
    }
    #endregion

    #region Mouse Interaction
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var pt = e.GetPosition(this);

        if (e.ChangedButton == MouseButton.Middle)
        {
            _dragMode = DragMode.Pan;
            _dragStartPt = pt;
            _panStartScrollX = _scrollX;
            _panStartScrollY = _scrollY;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Right)
        {
            ShowTimelineContextMenu(pt);
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        // Header interactions (row height resize + buttons + double-click rename)
        if (pt.X < HeaderWidth && pt.Y >= RulerHeight)
        {
            var edgeTrack = HitTestTrackBottomEdge(pt);
            if (edgeTrack != null)
            {
                _pendingUndoSnapshot = TimelineSnapshot.Capture(_tracks, _playheadSeconds, "调整轨道行高", _markers);
                _resizingTrack = edgeTrack;
                _resizeTrackOriginHeight = edgeTrack.Height;
                _dragStartPt = pt;
                _dragCurrentPt = pt;
                _dragMode = DragMode.ResizeTrackHeight;
                CaptureMouse();
                e.Handled = true;
                return;
            }

            var btnHit = HitTestHeaderButton(pt);
            if (btnHit.HasValue)
            {
                var (tr, btn) = btnHit.Value;
                switch (btn)
                {
                    case HeaderBtnKind.Mute:
                        tr.IsMuted = !tr.IsMuted;
                        TrackStateChanged?.Invoke(tr);
                        break;
                    case HeaderBtnKind.Hide:
                        tr.IsHidden = !tr.IsHidden;
                        TrackStateChanged?.Invoke(tr);
                        break;
                    case HeaderBtnKind.Lock:
                        tr.IsLocked = !tr.IsLocked;
                        TrackStateChanged?.Invoke(tr);
                        break;
                    case HeaderBtnKind.Solo:
                        tr.IsSolo = !tr.IsSolo;
                        TrackStateChanged?.Invoke(tr);
                        break;
                    case HeaderBtnKind.Extract:
                        TrackExtractRequested?.Invoke(tr);
                        break;
                }
                RequestRedraw();
                e.Handled = true;
                return;
            }

            if (e.ClickCount == 2)
            {
                int ti = HitTestTrackIndex(pt.Y);
                if (ti >= 0) TrackRenameRequested?.Invoke(_tracks[ti]);
            }
            e.Handled = true;
            return;
        }

        // Ruler scrub / marker jump
        if (pt.Y < RulerHeight && pt.X >= HeaderWidth)
        {
            var hitMarker = HitTestMarker(pt);
            if (hitMarker != null)
            {
                _playheadSeconds = hitMarker.TimeSeconds;
                PlayheadScrubbed?.Invoke(hitMarker.TimeSeconds);
                ScrubEnded?.Invoke();
                RequestRedraw();
                e.Handled = true;
                return;
            }

            _dragMode = DragMode.Scrub;
            CaptureMouse();
            var t = ApplySnap(XToTime(pt.X));
            _playheadSeconds = t;
            PlayheadScrubbed?.Invoke(t);
            RequestRedraw();
            e.Handled = true;
            return;
        }

        // Razor tool click
        if (CurrentTool == EditTool.Razor && pt.X >= HeaderWidth && pt.Y >= RulerHeight)
        {
            double rawT = XToTime(pt.X);
            double splitT = ApplySnap(rawT);
            int ti = HitTestTrackIndex(pt.Y);
            SplitAtTime(splitT, ti >= 0 ? _tracks[ti] : null);
            e.Handled = true;
            return;
        }

        // Select tool interactions
        var hit = HitTestClip(pt);
        if (hit.HasValue)
        {
            var (tr, clip, nearLeft, nearRight) = hit.Value;
            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

            if (!clip.IsSelected)
            {
                if (!ctrl) ClearSelection();
                foreach (var lc in GetLinkedOrSingle(clip))
                    lc.IsSelected = true;
                RaiseSelectionChanged();
            }
            else if (ctrl)
            {
                foreach (var lc in GetLinkedOrSingle(clip))
                    lc.IsSelected = false;
                RaiseSelectionChanged();
                RequestRedraw();
                return;
            }

            if (tr.IsLocked)
            {
                RequestRedraw();
                return;
            }

            _pendingUndoSnapshot = TimelineSnapshot.Capture(_tracks, _playheadSeconds, nearLeft || nearRight ? "修剪片段" : "移动片段", _markers);
            _activeDragClip = clip;
            _activeDragTrack = tr;
            _dragHoverTrackIndex = _tracks.IndexOf(tr);
            _dragStartPt = pt;
            _dragCurrentPt = pt;

            if (nearLeft)
            {
                _dragMode = DragMode.TrimLeft;
                _trimOriginIn = clip.SourceIn;
                _trimOriginOut = clip.SourceOut;
                _trimOriginTimelineStart = clip.TimelineStart;
            }
            else if (nearRight)
            {
                _dragMode = DragMode.TrimRight;
                _trimOriginIn = clip.SourceIn;
                _trimOriginOut = clip.SourceOut;
                _trimOriginTimelineStart = clip.TimelineStart;
            }
            else
            {
                // Alt+Left-drag clones selected clips (leaving originals in place)
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
                {
                    _pendingUndoSnapshot = TimelineSnapshot.Capture(_tracks, _playheadSeconds, "Alt拖拽克隆片段", _markers);
                    var originals = GetSelectedClips();
                    var linkMap = new Dictionary<string, string>();
                    var newClips = new List<(TimelineTrack track, TimelineClip clone)>();
                    TimelineClip? newPrimary = null;

                    ClearSelection();
                    foreach (var orig in originals)
                    {
                        var oTrack = _tracks.FirstOrDefault(t => t.Id == orig.TrackId);
                        if (oTrack == null || oTrack.IsLocked) continue;

                        var clone = orig.Clone();
                        clone.Id = Guid.NewGuid().ToString("N");
                        clone.IsSelected = true;
                        if (!string.IsNullOrWhiteSpace(orig.LinkGroupId))
                        {
                            if (!linkMap.TryGetValue(orig.LinkGroupId, out var newLink))
                            {
                                newLink = Guid.NewGuid().ToString("N");
                                linkMap[orig.LinkGroupId] = newLink;
                            }
                            clone.LinkGroupId = newLink;
                        }
                        newClips.Add((oTrack, clone));
                        if (ReferenceEquals(orig, clip)) newPrimary = clone;
                    }

                    foreach (var (oTrack, clone) in newClips)
                        oTrack.Clips.Add(clone);

                    if (newPrimary != null)
                    {
                        _activeDragClip = newPrimary;
                        clip = newPrimary;
                    }
                    RaiseSelectionChanged();
                }

                _dragMode = DragMode.MoveClip;
                _moveStartTimes.Clear();
                foreach (var sc in GetSelectedClips())
                    _moveStartTimes[sc.Id] = sc.TimelineStart;
            }

            CaptureMouse();
            RequestRedraw();
            e.Handled = true;
        }
        else
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                ClearSelection();
            _dragMode = DragMode.Marquee;
            _dragStartPt = pt;
            _dragCurrentPt = pt;
            CaptureMouse();
            RaiseSelectionChanged();
            RequestRedraw();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pt = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            var hdrHit = pt.X < HeaderWidth ? HitTestHeaderButton(pt) : null;
            UpdateHeaderHoverToolTip(hdrHit?.btn ?? HeaderBtnKind.None);

            if (CurrentTool == EditTool.Razor && pt.X >= HeaderWidth && pt.Y >= RulerHeight)
            {
                _razorHoverTime = ApplySnap(XToTime(pt.X));
                Cursor = Cursors.Cross;
                RequestRedraw();
            }
            else
            {
                if (_razorHoverTime.HasValue)
                {
                    _razorHoverTime = null;
                    _snapIndicatorTime = null;
                    RequestRedraw();
                }

                var hit = HitTestClip(pt);
                if (pt.X < HeaderWidth && HitTestTrackBottomEdge(pt) != null)
                    Cursor = Cursors.SizeNS;
                else if (hit.HasValue && !hit.Value.track.IsLocked && (hit.Value.nearLeft || hit.Value.nearRight))
                    Cursor = Cursors.SizeWE;
                else if (hdrHit.HasValue)
                    Cursor = Cursors.Hand;
                else if (pt.Y < RulerHeight && pt.X >= HeaderWidth)
                    Cursor = Cursors.SizeWE;
                else
                    Cursor = CurrentTool == EditTool.Razor ? Cursors.Cross : Cursors.Arrow;
            }
            return;
        }

        _dragCurrentPt = pt;

        switch (_dragMode)
        {
            case DragMode.ResizeTrackHeight:
                if (_resizingTrack != null)
                {
                    _resizingTrack.Height = Math.Clamp(_resizeTrackOriginHeight + (pt.Y - _dragStartPt.Y), 38, 180);
                    _waveformGeoCache.Clear();
                    ScrollMetricsChanged?.Invoke();
                    RequestRedraw();
                }
                break;

            case DragMode.Pan:
                _scrollX = Math.Clamp(_panStartScrollX - (pt.X - _dragStartPt.X), 0, GetMaxScrollX());
                _scrollY = Math.Clamp(_panStartScrollY - (pt.Y - _dragStartPt.Y), 0, GetMaxScrollY());
                ScrollMetricsChanged?.Invoke();
                RequestRedraw();
                break;

            case DragMode.Scrub:
            {
                double t = ApplySnap(XToTime(pt.X));
                _playheadSeconds = t;
                PlayheadScrubbed?.Invoke(t);
                RequestRedraw();
                break;
            }

            case DragMode.MoveClip:
            {
                if (_activeDragClip == null || _activeDragTrack == null) break;

                // Free cross-track vertical transfer across unlocked tracks of the same kind!
                int hoveredIdx = HitTestTrackIndex(pt.Y);
                if (hoveredIdx >= 0 && hoveredIdx < _tracks.Count)
                {
                    var targetTrack = _tracks[hoveredIdx];
                    if (targetTrack.Kind == _activeDragTrack.Kind && !targetTrack.IsLocked && targetTrack.Id != _activeDragTrack.Id)
                    {
                        _activeDragTrack.Clips.Remove(_activeDragClip);
                        _activeDragClip.TrackId = targetTrack.Id;
                        targetTrack.Clips.Add(_activeDragClip);
                        _activeDragTrack = targetTrack;
                        _dragHoverTrackIndex = hoveredIdx;
                    }
                    else
                    {
                        _dragHoverTrackIndex = _tracks.IndexOf(_activeDragTrack);
                    }
                }

                double deltaSec = (pt.X - _dragStartPt.X) / _pixelsPerSecond;
                double originStart = _moveStartTimes.GetValueOrDefault(_activeDragClip.Id, _activeDragClip.TimelineStart);
                double desired = Math.Max(0, originStart + deltaSec);
                var movingIds = new HashSet<string>(_moveStartTimes.Keys);
                double snapped = ApplySnap(desired, movingIds);

                double resolvedPrimary = ResolveMoveOverlap(_activeDragTrack, movingIds, snapped, _activeDragClip.Duration, _activeDragClip.TimelineStart);
                double appliedDelta = resolvedPrimary - originStart;

                for (int ti = 0; ti < _tracks.Count; ti++)
                {
                    var tr = _tracks[ti];
                    if (tr.IsLocked) continue;
                    for (int ci = 0; ci < tr.Clips.Count; ci++)
                    {
                        var c = tr.Clips[ci];
                        if (!_moveStartTimes.TryGetValue(c.Id, out var st)) continue;
                        double candidate = Math.Max(0, st + appliedDelta);
                        c.TimelineStart = ResolveMoveOverlap(tr, movingIds, candidate, c.Duration, c.TimelineStart);
                    }
                }
                RequestRedraw();
                break;
            }

            case DragMode.TrimLeft:
            {
                if (_activeDragClip == null || _activeDragTrack == null) break;
                bool isImg = _assets.TryGetValue(_activeDragClip.AssetId, out var lAsset) && lAsset.IsImage;
                double newStart = ApplySnap(XToTime(pt.X), new[] { _activeDragClip.Id });

                double minAllowedStart = 0;
                for (int i = 0; i < _activeDragTrack.Clips.Count; i++)
                {
                    var other = _activeDragTrack.Clips[i];
                    if (other.Id != _activeDragClip.Id && other.TimelineEnd <= _trimOriginTimelineStart + 0.01)
                        minAllowedStart = Math.Max(minAllowedStart, other.TimelineEnd);
                }
                newStart = Math.Max(minAllowedStart, newStart);

                double delta = newStart - _trimOriginTimelineStart;
                if (isImg)
                {
                    double origEnd = _trimOriginTimelineStart + (_trimOriginOut - _trimOriginIn);
                    double newTimelineStart = Math.Clamp(_trimOriginTimelineStart + delta, minAllowedStart, origEnd - 0.2);
                    double newDur = Math.Clamp(origEnd - newTimelineStart, 0.2, 3600.0);
                    _activeDragClip.TimelineStart = origEnd - newDur;
                    _activeDragClip.SourceIn = 0;
                    _activeDragClip.SourceOut = newDur;
                }
                else
                {
                    double sf = _activeDragClip.SpeedFactor;
                    double deltaSrc = delta * sf;
                    double newIn = _trimOriginIn + deltaSrc;
                    if (newIn < 0) newIn = 0;
                    double maxIn = Math.Max(0, _trimOriginOut - 0.05 * sf);
                    if (newIn > maxIn) newIn = maxIn;
                    delta = (newIn - _trimOriginIn) / sf;

                    double finalStart = Math.Max(minAllowedStart, _trimOriginTimelineStart + delta);
                    _activeDragClip.TimelineStart = finalStart;
                    _activeDragClip.SourceIn = _trimOriginIn + (finalStart - _trimOriginTimelineStart) * sf;
                }
                RaiseSelectionChanged();
                RequestRedraw();
                break;
            }

            case DragMode.TrimRight:
            {
                if (_activeDragClip == null || _activeDragTrack == null) break;
                bool isImg = _assets.TryGetValue(_activeDragClip.AssetId, out var asset) && asset.IsImage;
                double maxDur = isImg ? 3600.0 : (asset != null ? asset.Duration : 36000.0);
                double newEnd = ApplySnap(XToTime(pt.X), new[] { _activeDragClip.Id });

                double maxAllowedEnd = double.MaxValue;
                for (int i = 0; i < _activeDragTrack.Clips.Count; i++)
                {
                    var other = _activeDragTrack.Clips[i];
                    if (other.Id != _activeDragClip.Id && other.TimelineStart >= _trimOriginTimelineStart + 0.01)
                        maxAllowedEnd = Math.Min(maxAllowedEnd, other.TimelineStart);
                }
                newEnd = Math.Min(maxAllowedEnd, newEnd);

                if (isImg)
                {
                    double newOut = Math.Clamp(_trimOriginIn + (newEnd - _trimOriginTimelineStart), _trimOriginIn + 0.2, maxDur);
                    _activeDragClip.SourceOut = newOut;
                }
                else
                {
                    double sf = _activeDragClip.SpeedFactor;
                    double newOut = Math.Clamp(_trimOriginIn + (newEnd - _trimOriginTimelineStart) * sf, _trimOriginIn + 0.05 * sf, maxDur);
                    _activeDragClip.SourceOut = newOut;
                }
                RaiseSelectionChanged();
                RequestRedraw();
                break;
            }

            case DragMode.Marquee:
            {
                var rect = new Rect(
                    Math.Min(_dragStartPt.X, _dragCurrentPt.X),
                    Math.Min(_dragStartPt.Y, _dragCurrentPt.Y),
                    Math.Abs(_dragCurrentPt.X - _dragStartPt.X),
                    Math.Abs(_dragCurrentPt.Y - _dragStartPt.Y));

                for (int ti = 0; ti < _tracks.Count; ti++)
                {
                    double ty = GetTrackTopY(ti);
                    var tr = _tracks[ti];
                    for (int ci = 0; ci < tr.Clips.Count; ci++)
                    {
                        var c = tr.Clips[ci];
                        double x1 = TimeToX(c.TimelineStart);
                        double x2 = TimeToX(c.TimelineEnd);
                        var cRect = new Rect(x1, ty + 4, Math.Max(2, x2 - x1), tr.Height - 8);
                        c.IsSelected = rect.IntersectsWith(cRect);
                    }
                }
                RequestRedraw();
                break;
            }
        }
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragMode == DragMode.None) return;

        bool wasScrub = _dragMode == DragMode.Scrub;
        bool wasEdit = _dragMode is DragMode.MoveClip or DragMode.TrimLeft or DragMode.TrimRight or DragMode.ResizeTrackHeight;
        double movedDist = Math.Abs(_dragCurrentPt.X - _dragStartPt.X) + Math.Abs(_dragCurrentPt.Y - _dragStartPt.Y);

        if (wasEdit && _pendingUndoSnapshot != null && movedDist > 2)
        {
            UndoCheckpointRequested?.Invoke(_pendingUndoSnapshot);
            for (int i = 0; i < _tracks.Count; i++)
                _tracks[i].Clips.Sort((a, b) => a.TimelineStart.CompareTo(b.TimelineStart));
            TimelineModified?.Invoke();
        }
        else if (_dragMode == DragMode.Marquee)
        {
            RaiseSelectionChanged();
        }

        _dragMode = DragMode.None;
        _pendingUndoSnapshot = null;
        _activeDragClip = null;
        _activeDragTrack = null;
        _resizingTrack = null;
        _dragHoverTrackIndex = -1;
        _snapIndicatorTime = null;
        ReleaseMouseCapture();
        ScrollMetricsChanged?.Invoke();
        RequestRedraw();

        if (wasScrub)
            ScrubEnded?.Invoke();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var pt = e.GetPosition(this);

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            // Alt + Wheel: globally zoom ALL track row heights!
            AdjustAllTrackHeights(e.Delta > 0 ? 6 : -6);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _scrollX = Math.Clamp(_scrollX - e.Delta * 0.8, 0, GetMaxScrollX());
            ScrollMetricsChanged?.Invoke();
            RequestRedraw();
            e.Handled = true;
            return;
        }

        // Bare wheel over left Track Header area scrolls tracks vertically!
        if (pt.X < HeaderWidth && pt.Y >= RulerHeight)
        {
            _scrollY = Math.Clamp(_scrollY - e.Delta * 0.45, 0, GetMaxScrollY());
            ScrollMetricsChanged?.Invoke();
            RequestRedraw();
            e.Handled = true;
            return;
        }

        double anchorTime = XToTime(Math.Max(HeaderWidth, pt.X));
        double factor = e.Delta > 0 ? 1.18 : 1 / 1.18;
        PixelsPerSecond = Math.Clamp(_pixelsPerSecond * factor, GetEffectiveMinPixelsPerSecond(), MaxPixelsPerSecond);
        double anchorScreenX = Math.Max(HeaderWidth, pt.X);
        _scrollX = Math.Clamp(anchorTime * _pixelsPerSecond - (anchorScreenX - HeaderWidth), 0, GetMaxScrollX());
        ScrollMetricsChanged?.Invoke();
        RequestRedraw();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHeaderHoverToolTip(HeaderBtnKind.None);
        if (_razorHoverTime.HasValue)
        {
            _razorHoverTime = null;
            _snapIndicatorTime = null;
            RequestRedraw();
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(MediaAssetDragFormat) &&
            e.Data.GetData(MediaAssetDragFormat) is string assetId &&
            _assets.TryGetValue(assetId, out var asset))
        {
            var pt = e.GetPosition(this);
            double rawT = Math.Max(0, XToTime(Math.Max(HeaderWidth, pt.X)));
            _dropGhostTime = ApplySnap(rawT, showLine: true);
            _dropGhostAsset = asset;
            _dropGhostTrackIndex = HitTestTrackIndex(pt.Y);
            e.Effects = DragDropEffects.Copy;
            RequestRedraw();
            e.Handled = true;
            return;
        }

        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        if (_dropGhostAsset != null)
        {
            _dropGhostAsset = null;
            _dropGhostTrackIndex = -1;
            _snapIndicatorTime = null;
            RequestRedraw();
        }
    }

    private TimelineMarker? HitTestMarker(Point pt)
    {
        if (pt.Y > RulerHeight + 4 || pt.X < HeaderWidth) return null;
        for (int i = _markers.Count - 1; i >= 0; i--)
        {
            var m = _markers[i];
            double mx = TimeToX(m.TimeSeconds);
            if (Math.Abs(pt.X - mx) <= 10)
                return m;
        }
        return null;
    }

    private void ShowTimelineContextMenu(Point pt)
    {
        // Right-clicking a Ruler Marker -> rename/delete menu
        var markerHit = HitTestMarker(pt);
        if (markerHit != null)
        {
            var mMenu = new ContextMenu { PlacementTarget = this };
            var renMarker = new MenuItem { Header = $"✏ 重命名标记「{markerHit.Label}」" };
            renMarker.Click += (_, _) => MarkerRenameRequested?.Invoke(markerHit);
            mMenu.Items.Add(renMarker);

            var delMarker = new MenuItem { Header = "🗑 删除此标记点" };
            delMarker.Click += (_, _) => MarkerDeleteRequested?.Invoke(markerHit);
            mMenu.Items.Add(delMarker);

            mMenu.IsOpen = true;
            return;
        }

        // Right-clicking on Left Track Header -> Track management menu (with Delete Track!)
        if (pt.X < HeaderWidth && pt.Y >= RulerHeight)
        {
            int ti = HitTestTrackIndex(pt.Y);
            var hMenu = new ContextMenu { PlacementTarget = this };

            var addV = new MenuItem { Header = "⬆ 在上方新增视频轨道" };
            addV.Click += (_, _) => AddVideoTrackRequested?.Invoke();
            hMenu.Items.Add(addV);

            var addA = new MenuItem { Header = "⬇ 新增音频轨道" };
            addA.Click += (_, _) => AddAudioTrackRequested?.Invoke();
            hMenu.Items.Add(addA);

            if (ti >= 0 && ti < _tracks.Count)
            {
                var tr = _tracks[ti];
                hMenu.Items.Add(new Separator());

                var renItem = new MenuItem { Header = $"✏ 重命名轨道「{tr.Name}」" };
                renItem.Click += (_, _) => TrackRenameRequested?.Invoke(tr);
                hMenu.Items.Add(renItem);

                var extItem = new MenuItem { Header = "✂ 无损单独抽轨", IsEnabled = tr.Clips.Count > 0 };
                extItem.Click += (_, _) => TrackExtractRequested?.Invoke(tr);
                hMenu.Items.Add(extItem);

                var resetH = new MenuItem { Header = "↕ 重置全部轨道行高" };
                resetH.Click += (_, _) => ResetAllTrackHeights();
                hMenu.Items.Add(resetH);

                hMenu.Items.Add(new Separator());

                var delTr = new MenuItem { Header = $"🗑 删除轨道「{tr.Name}」" };
                delTr.Click += (_, _) => TrackDeleteRequested?.Invoke(tr);
                hMenu.Items.Add(delTr);
            }

            hMenu.IsOpen = true;
            return;
        }

        var hit = HitTestClip(pt);
        if (hit.HasValue && !hit.Value.clip.IsSelected)
        {
            ClearSelection();
            foreach (var lc in GetLinkedOrSingle(hit.Value.clip))
                lc.IsSelected = true;
            RaiseSelectionChanged();
            RequestRedraw();
        }

        var selected = GetSelectedClips();
        bool hasSelection = selected.Count > 0;
        bool hasLinked = selected.Any(c => !string.IsNullOrWhiteSpace(c.LinkGroupId));

        var menu = new ContextMenu { PlacementTarget = this };

        if (hit.HasValue)
        {
            double splitT = ApplySnap(XToTime(pt.X), showLine: false);
            var splitItem = new MenuItem { Header = "✂ 在此处分割片段", InputGestureText = "右键点" };
            splitItem.Click += (_, _) => SplitAtTime(splitT, hit.Value.track);
            menu.Items.Add(splitItem);
        }

        var copyItem = new MenuItem { Header = "📋 复制选中片段", IsEnabled = hasSelection, InputGestureText = "Ctrl+C" };
        copyItem.Click += (_, _) => CopySelectedClips();
        menu.Items.Add(copyItem);

        var pasteItem = new MenuItem { Header = "📌 粘贴到播放头", IsEnabled = HasClipboardClips, InputGestureText = "Ctrl+V" };
        pasteItem.Click += (_, _) => PasteClipsAtPlayhead();
        menu.Items.Add(pasteItem);

        var dupItem = new MenuItem { Header = "📄 原地顺延复制", IsEnabled = hasSelection, InputGestureText = "Ctrl+D" };
        dupItem.Click += (_, _) => DuplicateSelectedClips();
        menu.Items.Add(dupItem);

        var revItem = new MenuItem { Header = "⏪ 切换倒放（视频/音频）", IsEnabled = hasSelection };
        revItem.Click += (_, _) => ToggleReverseRequested?.Invoke();
        menu.Items.Add(revItem);

        var freezeItem = new MenuItem { Header = "📷 定格当前帧为图片片段", InputGestureText = "Shift+F" };
        freezeItem.Click += (_, _) => FreezeFrameRequested?.Invoke();
        menu.Items.Add(freezeItem);

        double markerTargetTime = pt.X >= HeaderWidth ? ApplySnap(XToTime(pt.X), showLine: false) : _playheadSeconds;
        var addMarkerItem = new MenuItem { Header = "🚩 在此处添加标记点", InputGestureText = "M" };
        addMarkerItem.Click += (_, _) => MarkerAddRequested?.Invoke(markerTargetTime);
        menu.Items.Add(addMarkerItem);

        var unlinkItem = new MenuItem { Header = "🔗 解除音画联动", IsEnabled = hasLinked };
        unlinkItem.Click += (_, _) => UnlinkSelectedClips();
        menu.Items.Add(unlinkItem);

        menu.Items.Add(new Separator());

        var resetItem = new MenuItem { Header = "↺ 重置画面变换与变速", IsEnabled = hasSelection };
        resetItem.Click += (_, _) => ResetSelectedClipsAttributes();
        menu.Items.Add(resetItem);

        var delItem = new MenuItem { Header = "🗑 删除选中片段", IsEnabled = hasSelection, InputGestureText = "Del" };
        delItem.Click += (_, _) => DeleteSelectedClips();
        menu.Items.Add(delItem);

        menu.IsOpen = true;
    }

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(MediaAssetDragFormat) &&
            e.Data.GetData(MediaAssetDragFormat) is string assetId &&
            _assets.TryGetValue(assetId, out var asset))
        {
            var pt = e.GetPosition(this);
            double dropT = ApplySnap(Math.Max(0, XToTime(Math.Max(HeaderWidth, pt.X))), showLine: false);
            int targetIdx = HitTestTrackIndex(pt.Y);
            _dropGhostAsset = null;
            _dropGhostTrackIndex = -1;
            _snapIndicatorTime = null;
            MediaAssetDroppedOnTimeline?.Invoke(asset, dropT, targetIdx);
            RequestRedraw();
            e.Handled = true;
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            FilesDropped?.Invoke(files);
        e.Handled = true;
    }
    #endregion

    #region High-FPS Zero-Allocation DrawingContext Renderer
    private RectangleGeometry GetPooledClipGeo(Rect rect, double radius = 0)
    {
        if (_clipGeoPoolIdx >= _clipGeoPool.Count)
            _clipGeoPool.Add(new RectangleGeometry());
        var geo = _clipGeoPool[_clipGeoPoolIdx++];
        geo.Rect = rect;
        geo.RadiusX = radius;
        geo.RadiusY = radius;
        return geo;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        _clipGeoPoolIdx = 0;

        bool rapidMotion = _dragMode != DragMode.None || (_fpsWatch.Elapsed.TotalSeconds - _lastZoomTime) < 0.25;
        RenderOptions.SetBitmapScalingMode(this, rapidMotion ? BitmapScalingMode.LowQuality : BitmapScalingMode.Linear);

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (Math.Abs(dpi - _cachedDpi) > 0.001)
        {
            _cachedDpi = dpi;
            _textCache.Clear();
        }

        dc.DrawRectangle(BgCanvasBrush, null, new Rect(0, 0, w, h));

        var trackAreaRect = new Rect(HeaderWidth, RulerHeight, Math.Max(0, w - HeaderWidth), Math.Max(0, h - RulerHeight));
        dc.PushClip(GetPooledClipGeo(trackAreaRect));
        DrawTrackLanesAndClips(dc, w, h, dpi);
        DrawMarkerLines(dc, w, h);
        DrawDropGhostPreview(dc, w, h, dpi);
        dc.Pop();

        var headerAreaRect = new Rect(0, RulerHeight, HeaderWidth, Math.Max(0, h - RulerHeight));
        dc.PushClip(GetPooledClipGeo(headerAreaRect));
        DrawTrackHeaders(dc, dpi);
        dc.Pop();

        DrawRuler(dc, w, dpi);
        DrawMarkerFlagsOnRuler(dc, w, dpi);

        dc.DrawRectangle(BgRulerBrush, null, new Rect(0, 0, HeaderWidth, RulerHeight));
        var cornerText = GetCachedText("轨道控制 · 顶部图层优先", 11, 1, TextSubBrush, dpi, false);
        dc.DrawText(cornerText, new Point(10, 7));

        dc.DrawLine(DividerPen, new Point(HeaderWidth, 0), new Point(HeaderWidth, h));
        dc.DrawLine(DividerPen, new Point(0, RulerHeight), new Point(w, RulerHeight));

        if (_snapIndicatorTime.HasValue)
        {
            double sx = TimeToX(_snapIndicatorTime.Value);
            if (sx >= HeaderWidth && sx <= w)
                dc.DrawLine(SnapLinePen, new Point(sx, 0), new Point(sx, h));
        }

        if (CurrentTool == EditTool.Razor && _razorHoverTime.HasValue)
        {
            double rx = TimeToX(_razorHoverTime.Value);
            if (rx >= HeaderWidth && rx <= w)
                dc.DrawLine(RazorPen, new Point(rx, RulerHeight), new Point(rx, h));
        }

        double px = TimeToX(_playheadSeconds);
        if (px >= HeaderWidth - 1 && px <= w + 1)
        {
            dc.DrawLine(PlayheadPen, new Point(px, 0), new Point(px, h));
            _playheadTransform.X = px;
            dc.PushTransform(_playheadTransform);
            dc.DrawGeometry(PlayheadBrush, null, _playheadChevronGeo);
            dc.Pop();
        }

        if (_dragMode == DragMode.Marquee)
        {
            var mRect = new Rect(
                Math.Min(_dragStartPt.X, _dragCurrentPt.X),
                Math.Min(_dragStartPt.Y, _dragCurrentPt.Y),
                Math.Abs(_dragCurrentPt.X - _dragStartPt.X),
                Math.Abs(_dragCurrentPt.Y - _dragStartPt.Y));
            dc.DrawRectangle(MarqueeFillBrush, MarqueePen, mRect);
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        _scrollX = Math.Clamp(_scrollX, 0, GetMaxScrollX());
        _scrollY = Math.Clamp(_scrollY, 0, GetMaxScrollY());
        ScrollMetricsChanged?.Invoke();
    }

    private void DrawRuler(DrawingContext dc, double width, double dpi)
    {
        dc.DrawRectangle(BgRulerBrush, null, new Rect(HeaderWidth, 0, Math.Max(0, width - HeaderWidth), RulerHeight));

        double stepSec = ChooseRulerStep(_pixelsPerSecond);
        double subStepSec = stepSec / 4.0;
        double startTime = Math.Max(0, Math.Floor(XToTime(HeaderWidth) / stepSec) * stepSec);
        double endTime = XToTime(width) + stepSec;

        for (double t = startTime; t <= endTime; t += stepSec)
        {
            double x = TimeToX(t);
            if (x >= HeaderWidth && x <= width)
            {
                dc.DrawLine(RulerTickMajorPen, new Point(x, RulerHeight - 11), new Point(x, RulerHeight));
                var label = GetCachedText(FormatRulerTime(t), 10, 1, TextSubBrush, dpi, true);
                dc.DrawText(label, new Point(x + 4, 4));
            }

            for (int k = 1; k < 4; k++)
            {
                double sx = TimeToX(t + k * subStepSec);
                if (sx >= HeaderWidth && sx <= width)
                    dc.DrawLine(RulerTickMinorPen, new Point(sx, RulerHeight - 5), new Point(sx, RulerHeight));
            }
        }
    }

    private void DrawTrackLanesAndClips(DrawingContext dc, double width, double height, double dpi)
    {
        if (_tracks.Count == 0)
        {
            var hint = GetCachedText("点击「导入媒体」或直接将视频 / 图片 / MKV / 音频 / 字幕拖拽到此处", 13, 2, TextMutedBrush, dpi, false);
            dc.DrawText(hint, new Point(HeaderWidth + Math.Max(20, (width - HeaderWidth - hint.Width) / 2), RulerHeight + Math.Max(20, (height - RulerHeight - hint.Height) / 2)));
            return;
        }

        bool anyVideoSolo = false, anyAudioSolo = false;
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (_tracks[i].Kind == TrackKind.Video && _tracks[i].IsSolo) anyVideoSolo = true;
            if (_tracks[i].Kind == TrackKind.Audio && _tracks[i].IsSolo) anyAudioSolo = true;
        }

        double curY = RulerHeight - _scrollY;
        for (int ti = 0; ti < _tracks.Count; ti++)
        {
            var tr = _tracks[ti];
            double th = tr.Height;
            if (curY + th >= RulerHeight && curY <= height)
            {
                var laneRect = new Rect(HeaderWidth, curY, Math.Max(0, width - HeaderWidth), th);
                dc.DrawRectangle(ti % 2 == 0 ? BgTrackEvenBrush : BgTrackOddBrush, null, laneRect);

                if (_dragMode == DragMode.MoveClip && _dragHoverTrackIndex == ti)
                    dc.DrawRectangle(DropTargetHighlightBrush, DropTargetPen, laneRect);

                var clips = tr.Clips;
                for (int ci = 0; ci < clips.Count; ci++)
                {
                    var clip = clips[ci];
                    double x1 = TimeToX(clip.TimelineStart);
                    double x2 = TimeToX(clip.TimelineEnd);
                    if (x2 < HeaderWidth || x1 > width) continue;

                    double clipW = Math.Max(4, x2 - x1);
                    var clipRect = new Rect(x1, curY + 4, clipW, th - 8);
                    DrawClip(dc, tr, clip, clipRect, dpi);
                }

                bool dimmedBySolo = (tr.Kind == TrackKind.Video && anyVideoSolo && !tr.IsSolo) ||
                                    (tr.Kind == TrackKind.Audio && anyAudioSolo && !tr.IsSolo);
                if (tr.IsMuted || tr.IsHidden || dimmedBySolo)
                    dc.DrawRectangle(DimOverlayBrush, null, laneRect);

                dc.DrawLine(DividerPen, new Point(HeaderWidth, curY + th), new Point(width, curY + th));
            }
            curY += th;
        }
    }

    private Brush GetClipBrush(string hex)
    {
        if (_clipBrushCache.TryGetValue(hex, out var cached)) return cached;
        var baseColor = ParseHexColor(hex, Color.FromRgb(37, 99, 235));
        var brush = Freeze(new SolidColorBrush(Color.FromArgb(225, baseColor.R, baseColor.G, baseColor.B)));
        _clipBrushCache[hex] = brush;
        return brush;
    }

    private StreamGeometry GetOrBuildWaveformGeometry(TimelineClip clip, float[] peaks, double bucketSec, double width, double height)
    {
        int widthBucket = Math.Max(8, ((int)Math.Round(width) / 12) * 12);
        int srcHash = HashCode.Combine(Math.Round(clip.SourceIn, 2), Math.Round(clip.SourceOut, 2), (int)Math.Round(height));
        var key = (clip.Id, widthBucket, srcHash);
        if (_waveformGeoCache.TryGetValue(key, out var cached)) return cached;

        if (_waveformGeoCache.Count > 128) _waveformGeoCache.Clear();

        var geo = new StreamGeometry();
        double midY = height * 0.56;
        double maxAmp = height * 0.38;
        int wPx = Math.Max(4, widthBucket);
        int stepPx = Math.Max(1, wPx / 260);

        using (var ctx = geo.Open())
        {
            for (int px = 0; px < wPx; px += stepPx)
            {
                double t = clip.SourceIn + (px / (double)wPx) * clip.SourceSpan;
                int pi = Math.Clamp((int)(t / bucketSec), 0, peaks.Length - 1);
                double bh = Math.Max(1.2, peaks[pi] * maxAmp);
                double bw = Math.Max(1.0, stepPx - 0.35);

                ctx.BeginFigure(new Point(px, midY - bh), true, true);
                ctx.LineTo(new Point(px + bw, midY - bh), false, false);
                ctx.LineTo(new Point(px + bw, midY + bh), false, false);
                ctx.LineTo(new Point(px, midY + bh), false, false);
            }
        }
        geo.Freeze();
        _waveformGeoCache[key] = geo;
        return geo;
    }

    private void DrawMarkerLines(DrawingContext dc, double width, double height)
    {
        for (int i = 0; i < _markers.Count; i++)
        {
            double mx = TimeToX(_markers[i].TimeSeconds);
            if (mx >= HeaderWidth && mx <= width)
                dc.DrawLine(MarkerLinePen, new Point(mx, RulerHeight), new Point(mx, height));
        }
    }

    private void DrawMarkerFlagsOnRuler(DrawingContext dc, double width, double dpi)
    {
        for (int i = 0; i < _markers.Count; i++)
        {
            var m = _markers[i];
            double mx = TimeToX(m.TimeSeconds);
            if (mx < HeaderWidth - 8 || mx > width + 8) continue;

            // Draw crisp amber flag marker on ruler
            var flagRect = new Rect(mx - 4, RulerHeight - 13, 8, 8);
            dc.DrawRoundedRectangle(MarkerBrush, null, flagRect, 2, 2);

            if (!string.IsNullOrWhiteSpace(m.Label))
            {
                var ft = GetCachedText(m.Label, 9.2, 4, WhiteBrush, dpi, false);
                double bw = Math.Min(92, ft.Width + 8);
                var pillRect = new Rect(mx + 5, 2, bw, 13);
                if (pillRect.Right <= width)
                {
                    dc.DrawRoundedRectangle(MarkerLabelBgBrush, null, pillRect, 3, 3);
                    dc.PushClip(GetPooledClipGeo(pillRect));
                    dc.DrawText(ft, new Point(pillRect.X + 4, pillRect.Y + 0.5));
                    dc.Pop();
                }
            }
        }
    }

    private void DrawDropGhostPreview(DrawingContext dc, double width, double height, double dpi)
    {
        if (_dropGhostAsset == null) return;

        double yTop = RulerHeight + 4;
        double laneH = 56;
        if (_dropGhostTrackIndex >= 0 && _dropGhostTrackIndex < _tracks.Count)
        {
            double curY = RulerHeight - _scrollY;
            for (int i = 0; i < _dropGhostTrackIndex; i++)
                curY += _tracks[i].Height;
            yTop = curY + 4;
            laneH = Math.Max(26, _tracks[_dropGhostTrackIndex].Height - 8);
        }

        double x1 = Math.Max(HeaderWidth, TimeToX(_dropGhostTime));
        double dur = Math.Max(0.5, _dropGhostAsset.Duration);
        double wPx = Math.Max(24, dur * _pixelsPerSecond);
        var ghostRect = new Rect(x1, yTop, Math.Min(wPx, Math.Max(24, width - x1)), laneH);
        dc.DrawRoundedRectangle(DropGhostFillBrush, DropGhostPen, ghostRect, 5, 5);

        string tip = $"+ {_dropGhostAsset.FileName} @ {MediaAsset.FormatTime(_dropGhostTime)}";
        var ft = GetCachedText(tip, 10.5, 4, WhiteBrush, dpi, false);
        dc.PushClip(GetPooledClipGeo(ghostRect));
        dc.DrawText(ft, new Point(ghostRect.X + 6, ghostRect.Y + 5));
        dc.Pop();
    }

    private void DrawClip(DrawingContext dc, TimelineTrack tr, TimelineClip clip, Rect rect, double dpi)
    {
        dc.DrawRoundedRectangle(GetClipBrush(clip.ColorHex), null, rect, 5, 5);

        if (_assets.TryGetValue(clip.AssetId, out var asset))
        {
            dc.PushClip(GetPooledClipGeo(rect, 5));

            if (ShowThumbnails && tr.Kind == TrackKind.Video && asset.Thumbnails.Count > 0)
            {
                if (asset.IsImage)
                {
                    var bmp = asset.Thumbnails[0];
                    double tileW = Math.Max(42, rect.Height * (bmp.PixelWidth / Math.Max(1.0, bmp.PixelHeight)));
                    int tiles = Math.Min(48, (int)Math.Ceiling(rect.Width / tileW));
                    for (int i = 0; i < tiles; i++)
                        dc.DrawImage(bmp, new Rect(rect.X + i * tileW, rect.Y, tileW + 0.5, rect.Height));
                    dc.DrawRectangle(ImageTintBrush, null, rect);
                }
                else if (asset.Duration > 0.05)
                {
                    double tileW = Math.Max(36, rect.Height * 1.45);
                    int tiles = Math.Min(48, (int)Math.Ceiling(rect.Width / tileW));
                    for (int i = 0; i < tiles; i++)
                    {
                        double tx = rect.X + i * tileW;
                        double fracTime = clip.SourceIn + ((tx - rect.X + tileW * 0.5) / Math.Max(1, rect.Width)) * clip.SourceSpan;
                        int thumbIdx = Math.Clamp((int)(fracTime / asset.Duration * asset.Thumbnails.Count), 0, asset.Thumbnails.Count - 1);
                        dc.DrawImage(asset.Thumbnails[thumbIdx], new Rect(tx, rect.Y, tileW + 0.5, rect.Height));
                    }
                    dc.DrawRectangle(VideoTintBrush, null, rect);
                }
            }

            if (ShowWaveforms && tr.Kind == TrackKind.Audio &&
                asset.WaveformPeaksByStream.TryGetValue(clip.SourceStreamIndex, out var peaks) && peaks.Length > 0)
            {
                double bucketSec = Math.Max(0.01, asset.WaveformBucketSeconds);
                var geo = GetOrBuildWaveformGeometry(clip, peaks, bucketSec, rect.Width, rect.Height);
                double widthBucket = Math.Max(8, ((int)Math.Round(rect.Width) / 12) * 12);
                double sx = rect.Width / widthBucket;
                dc.PushTransform(new TranslateTransform(rect.X, rect.Y));
                if (Math.Abs(sx - 1.0) > 0.01) dc.PushTransform(new ScaleTransform(sx, 1.0));
                dc.DrawGeometry(WaveformBrush, null, geo);
                if (Math.Abs(sx - 1.0) > 0.01) dc.Pop();
                dc.Pop();
            }

            if (ShowKeyframes && tr.Kind == TrackKind.Video && asset.Keyframes.Count > 0)
            {
                var kfs = asset.Keyframes;
                for (int k = 0; k < kfs.Count; k++)
                {
                    double kf = kfs[k];
                    if (kf < clip.SourceIn || kf > clip.SourceOut) continue;
                    double kx = TimeToX(clip.SourceToTimelineTime(kf));
                    if (kx >= rect.X && kx <= rect.Right)
                    {
                        dc.DrawLine(KeyframePen, new Point(kx, rect.Y), new Point(kx, rect.Y + 9));
                        dc.DrawLine(KeyframePen, new Point(kx, rect.Bottom - 9), new Point(kx, rect.Bottom));
                    }
                }
            }

            if (rect.Width > 32)
            {
                double xOffset = rect.X + 3;
                if (clip.IsReversed && rect.Width > 54)
                {
                    var revFt = GetCachedText("⏪ 倒放", 9.5, 4, WhiteBrush, dpi, false);
                    double rw = revFt.Width + 8;
                    dc.DrawRoundedRectangle(ReversePillBrush, null, new Rect(xOffset, rect.Y + 3, rw, 16), 3, 3);
                    dc.DrawText(revFt, new Point(xOffset + 4, rect.Y + 4));
                    xOffset += rw + 3;
                }

                var prefix = asset.IsImage ? "[图片] " : "";
                var speedTag = !asset.IsImage && clip.HasCustomSpeed ? $" [{clip.SpeedPercent:0.#}%]" : "";
                var labelStr = $"{prefix}{clip.Label}{speedTag} ({MediaAsset.FormatTime(clip.Duration)})";
                var labelText = GetCachedText(labelStr, 10.5, 4, WhiteBrush, dpi, false);
                double avail = rect.Right - xOffset - 3;
                if (avail > 14)
                {
                    double lw = Math.Min(avail, labelText.Width + 8);
                    dc.DrawRoundedRectangle(ClipLabelBgBrush, null, new Rect(xOffset, rect.Y + 3, lw, 16), 3, 3);
                    dc.PushClip(GetPooledClipGeo(new Rect(xOffset + 2, rect.Y + 3, Math.Max(0, lw - 4), 16)));
                    dc.DrawText(labelText, new Point(xOffset + 4, rect.Y + 4));
                    dc.Pop();
                }
            }

            dc.Pop();
        }

        dc.DrawRoundedRectangle(null, clip.IsSelected ? SelectedClipPen : UnselectedClipPen, rect, 5, 5);
    }

    private void DrawTrackHeaders(DrawingContext dc, double dpi)
    {
        double curY = RulerHeight - _scrollY;

        int totalVideoTracks = 0;
        for (int i = 0; i < _tracks.Count; i++)
            if (_tracks[i].Kind == TrackKind.Video) totalVideoTracks++;

        int vSeen = 0, aIdx = 0, sIdx = 0;

        for (int i = 0; i < _tracks.Count; i++)
        {
            var tr = _tracks[i];
            double th = tr.Height;
            var (badge, badgeBrush) = tr.Kind switch
            {
                TrackKind.Video => ($"V{totalVideoTracks - vSeen++}", BgBadgeVideo),
                TrackKind.Audio => ($"A{++aIdx}", BgBadgeAudio),
                _ => ($"S{++sIdx}", BgBadgeSub)
            };

            if (curY + th >= RulerHeight && curY <= ActualHeight)
            {
                dc.DrawRectangle(BgHeaderBrush, null, new Rect(0, curY, HeaderWidth, th));
                dc.DrawRoundedRectangle(badgeBrush, null, new Rect(8, curY + 8, 28, 19), 4, 4);
                var bText = GetCachedText(badge, 10.5, 4, WhiteBrush, dpi, true);
                dc.DrawText(bText, new Point(8 + (28 - bText.Width) / 2, curY + 11));

                dc.PushClip(GetPooledClipGeo(new Rect(42, curY + 4, HeaderWidth - 48, 26)));
                var titleText = GetCachedText(tr.Name, 11.5, 0, TextLightBrush, dpi, false);
                dc.DrawText(titleText, new Point(42, curY + 6));
                dc.Pop();

                if (!string.IsNullOrWhiteSpace(tr.SubLabel))
                {
                    double subAvail = Math.Max(30, HeaderWidth - 158);
                    var subText = GetCachedText(tr.SubLabel, 9.5, 2, TextMutedBrush, dpi, false, maxWidth: subAvail);
                    dc.DrawText(subText, new Point(152, curY + 37));
                }

                DrawHeaderBtn(dc, GetHeaderButtonRect(curY, HeaderBtnKind.Mute), "M", tr.IsMuted ? BtnMuteOnBrush : BtnOffBrush, tr.IsMuted ? WhiteBrush : BtnOffTextBrush, tr.IsMuted ? 4 : 3, dpi);
                DrawHeaderBtn(dc, GetHeaderButtonRect(curY, HeaderBtnKind.Hide), "H", tr.IsHidden ? BtnHideOnBrush : BtnOffBrush, tr.IsHidden ? WhiteBrush : BtnOffTextBrush, tr.IsHidden ? 4 : 3, dpi);
                DrawHeaderBtn(dc, GetHeaderButtonRect(curY, HeaderBtnKind.Lock), "L", tr.IsLocked ? BtnLockOnBrush : BtnOffBrush, tr.IsLocked ? WhiteBrush : BtnOffTextBrush, tr.IsLocked ? 4 : 3, dpi);
                DrawHeaderBtn(dc, GetHeaderButtonRect(curY, HeaderBtnKind.Solo), "S", tr.IsSolo ? BtnSoloOnBrush : BtnOffBrush, tr.IsSolo ? WhiteBrush : BtnOffTextBrush, tr.IsSolo ? 4 : 3, dpi);
                DrawHeaderBtn(dc, GetHeaderButtonRect(curY, HeaderBtnKind.Extract), "抽轨", BtnExtractBrush, WhiteBrush, 4, dpi);

                dc.DrawLine(DividerPen, new Point(0, curY + th), new Point(HeaderWidth, curY + th));
            }
            curY += th;
        }
    }

    private void DrawHeaderBtn(DrawingContext dc, Rect rect, string text, Brush fill, Brush textBrush, int brushKey, double dpi)
    {
        dc.DrawRoundedRectangle(fill, BtnBorderPen, rect, 3, 3);
        var ft = GetCachedText(text, 9.8, brushKey, textBrush, dpi, false);
        dc.DrawText(ft, new Point(rect.X + (rect.Width - ft.Width) / 2, rect.Y + (rect.Height - ft.Height) / 2));
    }

    private FormattedText GetCachedText(string text, double size, int brushKey, Brush brush, double dpi, bool mono, double maxWidth = 0)
    {
        int mwBucket = maxWidth > 0 ? (int)Math.Round(maxWidth) : 0;
        var key = (text, (int)Math.Round(size * 10), brushKey + mwBucket * 100, mono);
        if (_textCache.TryGetValue(key, out var cached)) return cached;
        if (_textCache.Count > 512) _textCache.Clear();
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            mono ? MonoTypeface : UiTypeface, size, brush, dpi);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        _textCache[key] = ft;
        return ft;
    }

    private static double ChooseRulerStep(double pps)
    {
        if (pps >= 200) return 0.5;
        if (pps >= 90) return 1;
        if (pps >= 45) return 2;
        if (pps >= 22) return 5;
        if (pps >= 10) return 10;
        if (pps >= 3.5) return 30;
        if (pps >= 1.6) return 60;
        if (pps >= 0.7) return 120;
        if (pps >= 0.3) return 300;
        if (pps >= 0.14) return 600;
        if (pps >= 0.05) return 1800;
        return 3600;
    }

    private static string FormatRulerTime(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return sec % 1 != 0 ? $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private static Color ParseHexColor(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    private static Pen FreezePen(Color color, double thickness, double[]? dashes = null)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        var p = new Pen(b, thickness);
        if (dashes != null) p.DashStyle = new DashStyle(dashes, 0);
        p.Freeze();
        return p;
    }
    #endregion
}
