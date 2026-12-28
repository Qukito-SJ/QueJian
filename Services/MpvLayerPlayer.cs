using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QueJian.Models;
using QueJian.Native;

namespace QueJian.Services;

/// <summary>
/// Non-blocking double-buffered libmpv video layer renderer.
/// Decodes and renders BGRA frames + SIMD/parallel blend-mode alpha on a dedicated
/// background render thread so the WPF UI thread never blocks even on 2GB+ 1080p60/4K files.
/// Audio is completely decoupled to MpvAudioPlayer (aid=no here).
/// </summary>
public sealed class MpvLayerPlayer : IDisposable
{
    private static readonly IntPtr BgraFormatPtr = LibMpv.ToUtf8Ptr("bgra");
    private readonly LibMpv.MpvRenderParam[] _renderParams = new LibMpv.MpvRenderParam[6];

    private IntPtr _mpv = IntPtr.Zero;
    private IntPtr _renderCtx = IntPtr.Zero;
    private LibMpv.MpvRenderUpdateCallback? _updateCallback; // Pinned against GC
    private volatile bool _disposed;
    private bool _useGpuDecode = true;
    private string _currentPath = string.Empty;

    // Dedicated background render thread + double buffer
    private Thread? _renderThread;
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly object _bufferLock = new();
    private readonly object _reqLock = new();

    private int _reqMaxW = 1280;
    private int _reqMaxH = 720;
    private int _reqSrcW;
    private int _reqSrcH;
    private ClipBlendMode _reqBlend = ClipBlendMode.Normal;
    private bool _reqForce;
    private int _fileGeneration;
    private int _hasPendingUpdate;

    private byte[] _backBuffer = Array.Empty<byte>();
    private byte[] _frontBuffer = Array.Empty<byte>();
    private int _frontW;
    private int _frontH;
    private int _frontStride;
    private int _frontGen;
    private int _frontVersion;
    private int _presentedVersion;
    private bool _frontReady;

    // UI-thread bitmap
    private WriteableBitmap? _bitmap;
    private int _bmpWidth;
    private int _bmpHeight;

    // Dirty-checking caches
    private double _lastSpeed = double.NaN;
    private bool _lastPaused = true;
    private bool? _lastBackward;
    private string _lastVid = string.Empty;
    private string _lastSid = string.Empty;
    private double _lastSeekTarget = double.NaN;
    private bool _lastSeekExact;
    private long _lastSeekTicks;

    public bool IsReady => _mpv != IntPtr.Zero && _renderCtx != IntPtr.Zero && !_disposed;
    public string CurrentFilePath => _currentPath;
    public WriteableBitmap? FrameBitmap => _bitmap;
    public string LastError { get; private set; } = string.Empty;

    public bool Initialize(bool useGpuDecode)
    {
        _useGpuDecode = useGpuDecode;
        try
        {
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")))
            {
                LastError = "未找到 libmpv-2.dll";
                return false;
            }

            _mpv = LibMpv.mpv_create();
            if (_mpv == IntPtr.Zero)
            {
                LastError = "mpv_create 失败";
                return false;
            }

            LibMpv.SetOptionString(_mpv, "vo", "libmpv");
            LibMpv.SetOptionString(_mpv, "hwdec", _useGpuDecode ? "d3d11va-copy" : "no");
            LibMpv.SetOptionString(_mpv, "hwdec-codecs", "all");
            LibMpv.SetOptionString(_mpv, "aid", "no"); // Audio decoupled to MpvAudioPlayer!
            LibMpv.SetOptionString(_mpv, "keep-open", "yes");
            LibMpv.SetOptionString(_mpv, "idle", "yes");
            LibMpv.SetOptionString(_mpv, "hr-seek", "yes");
            LibMpv.SetOptionString(_mpv, "hr-seek-framedrop", "yes");
            LibMpv.SetOptionString(_mpv, "sws-scaler", "fast-bilinear");
            LibMpv.SetOptionString(_mpv, "demuxer-max-bytes", "100MiB");
            LibMpv.SetOptionString(_mpv, "demuxer-max-back-bytes", "120MiB");
            LibMpv.SetOptionString(_mpv, "demuxer-readahead-secs", "15");
            LibMpv.SetOptionString(_mpv, "vd-lavc-threads", "0");
            LibMpv.SetOptionString(_mpv, "osd-level", "0");
            LibMpv.SetOptionString(_mpv, "osc", "no");
            LibMpv.SetOptionString(_mpv, "sub-auto", "no");
            LibMpv.SetOptionString(_mpv, "pause", "yes");

            int err = LibMpv.mpv_initialize(_mpv);
            if (err < 0)
            {
                LastError = $"mpv_initialize: {LibMpv.ErrorString(err)}";
                LibMpv.mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
                return false;
            }

            var pApiType = LibMpv.ToUtf8Ptr("sw");
            try
            {
                var paramsArr = new LibMpv.MpvRenderParam[]
                {
                    new() { Type = LibMpv.MPV_RENDER_PARAM_API_TYPE, Data = pApiType },
                    new() { Type = LibMpv.MPV_RENDER_PARAM_INVALID, Data = IntPtr.Zero }
                };

                err = LibMpv.mpv_render_context_create(out _renderCtx, _mpv, paramsArr);
                if (err < 0)
                {
                    LastError = $"mpv_render_context_create: {LibMpv.ErrorString(err)}";
                    LibMpv.mpv_terminate_destroy(_mpv);
                    _mpv = IntPtr.Zero;
                    return false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pApiType);
            }

            _updateCallback = _ =>
            {
                Interlocked.Exchange(ref _hasPendingUpdate, 1);
                if (!_disposed) _wakeEvent.Set();
            };
            LibMpv.mpv_render_context_set_update_callback(_renderCtx, _updateCallback, IntPtr.Zero);

            _renderThread = new Thread(RenderLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "QueJian.MpvLayerRender"
            };
            _renderThread.Start();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public void LoadFile(string path, double startSeconds, bool startPaused, int srcW = 0, int srcH = 0)
    {
        if (!IsReady || string.IsNullOrWhiteSpace(path)) return;
        _currentPath = path;
        _lastPaused = startPaused;
        _lastVid = string.Empty;
        _lastSid = string.Empty;
        _lastBackward = null;
        _lastSeekTarget = double.NaN;

        lock (_reqLock)
        {
            _fileGeneration++;
            _reqSrcW = Math.Max(0, srcW);
            _reqSrcH = Math.Max(0, srcH);
            _reqForce = true;
        }
        lock (_bufferLock)
        {
            _frontReady = false;
        }
        _bitmap = null;
        _bmpWidth = 0;
        _bmpHeight = 0;

        LibMpv.SetPropertyFlag(_mpv, "pause", startPaused);
        if (startSeconds > 0.001)
        {
            var startOpt = $"start={startSeconds.ToString("0.###", CultureInfo.InvariantCulture)}";
            LibMpv.Command(_mpv, "loadfile", path, "replace", "-1", startOpt);
        }
        else
        {
            LibMpv.Command(_mpv, "loadfile", path, "replace");
        }
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public void Seek(double seconds, bool exact = false)
    {
        if (!IsReady) return;
        if (seconds < 0) seconds = 0;

        long nowTicks = Environment.TickCount64;
        if (!double.IsNaN(_lastSeekTarget) &&
            exact == _lastSeekExact &&
            Math.Abs(seconds - _lastSeekTarget) < 0.004 &&
            nowTicks - _lastSeekTicks < 120)
        {
            return;
        }

        _lastSeekTarget = seconds;
        _lastSeekExact = exact;
        _lastSeekTicks = nowTicks;

        LibMpv.Command(_mpv, "seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute+keyframes");
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public void SetPaused(bool paused)
    {
        if (!IsReady || _lastPaused == paused) return;
        _lastPaused = paused;
        LibMpv.SetPropertyFlag(_mpv, "pause", paused);
    }

    public void SetSpeed(double speed)
    {
        if (!IsReady) return;
        speed = Math.Clamp(speed, 0.1, 8.0);
        if (!double.IsNaN(_lastSpeed) && Math.Abs(_lastSpeed - speed) < 0.001) return;
        _lastSpeed = speed;
        LibMpv.SetPropertyDouble(_mpv, "speed", speed);
    }

    public void SetPlayDirection(bool backward)
    {
        if (!IsReady || _lastBackward == backward) return;
        _lastBackward = backward;
        LibMpv.SetPropertyString(_mpv, "play-direction", backward ? "backward" : "forward");
    }

    public void SetVideoTrack(string vid)
    {
        if (!IsReady || _lastVid == vid) return;
        _lastVid = vid;
        LibMpv.SetPropertyString(_mpv, "vid", string.IsNullOrWhiteSpace(vid) ? "auto" : vid);
        lock (_reqLock) { _reqForce = true; }
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public void SetSubtitleTrack(string sid)
    {
        if (!IsReady || _lastSid == sid) return;
        _lastSid = sid;
        LibMpv.SetPropertyString(_mpv, "sid", sid);
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public void FrameStep()
    {
        if (!IsReady) return;
        LibMpv.Command(_mpv, "frame-step");
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public void FrameBackStep()
    {
        if (!IsReady) return;
        LibMpv.Command(_mpv, "frame-back-step");
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    public double GetTimePos()
    {
        if (!IsReady) return 0;
        return LibMpv.TryGetPropertyDouble(_mpv, "time-pos", out var pos) ? pos : 0;
    }

    public void SetHardwareDecoding(bool useGpu)
    {
        _useGpuDecode = useGpu;
        if (!IsReady) return;
        LibMpv.SetPropertyString(_mpv, "hwdec", useGpu ? "d3d11va-copy" : "no");
    }

    public string GetActiveHwdec()
    {
        if (!IsReady) return "离线";
        var cur = LibMpv.GetPropertyString(_mpv, "hwdec-current");
        if (string.IsNullOrWhiteSpace(cur) || cur == "no")
            return _useGpuDecode ? "软解" : "CPU";
        return cur.Replace("-copy", "");
    }

    public double GetVideoFps()
    {
        if (!IsReady) return 0;
        if (LibMpv.TryGetPropertyDouble(_mpv, "estimated-vf-fps", out var fps) && fps > 0) return fps;
        if (LibMpv.TryGetPropertyDouble(_mpv, "container-fps", out var cfps) && cfps > 0) return cfps;
        return 0;
    }

    public void Stop()
    {
        if (!IsReady) return;
        _currentPath = string.Empty;
        lock (_bufferLock) { _frontReady = false; }
        _bitmap = null;
        LibMpv.Command(_mpv, "stop");
    }

    public void RequestRender(int maxWidth, int maxHeight, int srcW, int srcH, ClipBlendMode blendMode, bool forceRender = false)
    {
        if (_disposed) return;
        bool changed;
        lock (_reqLock)
        {
            changed = forceRender ||
                      _reqMaxW != maxWidth ||
                      _reqMaxH != maxHeight ||
                      _reqBlend != blendMode ||
                      (srcW > 0 && _reqSrcW != srcW) ||
                      (srcH > 0 && _reqSrcH != srcH);

            _reqMaxW = Math.Max(64, maxWidth);
            _reqMaxH = Math.Max(64, maxHeight);
            if (srcW > 0) _reqSrcW = srcW;
            if (srcH > 0) _reqSrcH = srcH;
            _reqBlend = blendMode;
            if (forceRender || changed) _reqForce = true;
        }
        if (changed) _wakeEvent.Set();
    }

    public void ForceRedrawNextTick()
    {
        lock (_reqLock) { _reqForce = true; }
        Interlocked.Exchange(ref _hasPendingUpdate, 1);
        _wakeEvent.Set();
    }

    private void RenderLoop()
    {
        ClipBlendMode lastRenderedBlend = ClipBlendMode.Normal;
        int lastW = 0, lastH = 0, lastGen = -1;
        long lastRenderTicks = 0;
        double cachedFps = 60.0;
        long lastFpsProbeTicks = 0;

        while (!_disposed)
        {
            _wakeEvent.WaitOne(20);
            if (_disposed) break;

            var ctx = _renderCtx;
            var mpv = _mpv;
            if (ctx == IntPtr.Zero || mpv == IntPtr.Zero || string.IsNullOrEmpty(_currentPath))
                continue;

            int maxW, maxH, srcW, srcH, gen;
            ClipBlendMode blend;
            bool force;
            lock (_reqLock)
            {
                maxW = _reqMaxW;
                maxH = _reqMaxH;
                srcW = _reqSrcW;
                srcH = _reqSrcH;
                blend = _reqBlend;
                gen = _fileGeneration;
                force = _reqForce;
                _reqForce = false;
            }

            bool pending = Interlocked.Exchange(ref _hasPendingUpdate, 0) != 0;
            bool styleChanged = blend != lastRenderedBlend || gen != lastGen;

            long nowTicks = Environment.TickCount64;
            if (nowTicks - lastFpsProbeTicks > 1500)
            {
                lastFpsProbeTicks = nowTicks;
                double f = GetVideoFps();
                if (f > 5 && f <= 240) cachedFps = f;
            }

            // Adaptive FPS pacing cuts idle CPU wakeups on large videos when paused or between frames
            double minIntervalMs = Math.Clamp(1000.0 / Math.Max(24.0, cachedFps) * 0.85, 5.0, 32.0);
            if (!force && !styleChanged && !pending && (nowTicks - lastRenderTicks) < minIntervalMs)
                continue;

            ulong flags = LibMpv.mpv_render_context_update(ctx);
            bool mpvNeedsUpdate = (flags & LibMpv.MPV_RENDER_UPDATE_FRAME) != 0;

            if (!force && !pending && !styleChanged && !mpvNeedsUpdate)
                continue;

            // Authoritative aspect ratio from MediaAsset first -> prevents stretching on track/clip switches!
            if (srcW <= 0 || srcH <= 0)
            {
                if (LibMpv.TryGetPropertyInt64(mpv, "dwidth", out var dw) && dw > 0 &&
                    LibMpv.TryGetPropertyInt64(mpv, "dheight", out var dh) && dh > 0)
                {
                    srcW = (int)dw;
                    srcH = (int)dh;
                }
                else if (LibMpv.TryGetPropertyInt64(mpv, "width", out var w0) && w0 > 0 &&
                         LibMpv.TryGetPropertyInt64(mpv, "height", out var h0) && h0 > 0)
                {
                    srcW = (int)w0;
                    srcH = (int)h0;
                }
                else
                {
                    continue;
                }
            }

            double scale = Math.Min(1.0, Math.Min((double)maxW / srcW, (double)maxH / srcH));
            int targetW = Math.Max(4, ((int)Math.Round(srcW * scale) / 4) * 4);
            int targetH = Math.Max(4, ((int)Math.Round(srcH * scale) / 4) * 4);
            if (!force && !mpvNeedsUpdate && !pending && !styleChanged && targetW == lastW && targetH == lastH)
                continue;

            int stride = targetW * 4;
            int requiredBytes = stride * targetH;
            if (_backBuffer.Length < requiredBytes)
                _backBuffer = new byte[requiredBytes];

            RenderFrameIntoBuffer(ctx, _backBuffer, targetW, targetH, stride, blend);

            lock (_bufferLock)
            {
                if (gen != _fileGeneration) continue; // Discard stale frame from previous file
                var tmp = _frontBuffer;
                _frontBuffer = _backBuffer;
                _backBuffer = tmp;
                _frontW = targetW;
                _frontH = targetH;
                _frontStride = stride;
                _frontGen = gen;
                _frontReady = true;
                _frontVersion++;
            }

            lastRenderedBlend = blend;
            lastW = targetW;
            lastH = targetH;
            lastGen = gen;
            lastRenderTicks = Environment.TickCount64;
        }
    }

    private unsafe void RenderFrameIntoBuffer(IntPtr ctx, byte[] buf, int targetW, int targetH, int stride, ClipBlendMode blendMode)
    {
        int* sizeArr = stackalloc int[2];
        sizeArr[0] = targetW;
        sizeArr[1] = targetH;
        nuint strideVal = (nuint)stride;
        int blockForTime = 0;

        fixed (byte* pBuf = buf)
        {
            _renderParams[0] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_SW_SIZE, Data = (IntPtr)sizeArr };
            _renderParams[1] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_SW_FORMAT, Data = BgraFormatPtr };
            _renderParams[2] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_SW_STRIDE, Data = (IntPtr)(&strideVal) };
            _renderParams[3] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_SW_POINTER, Data = (IntPtr)pBuf };
            _renderParams[4] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_BLOCK_FOR_TARGET_TIME, Data = (IntPtr)(&blockForTime) };
            _renderParams[5] = new LibMpv.MpvRenderParam { Type = LibMpv.MPV_RENDER_PARAM_INVALID, Data = IntPtr.Zero };

            LibMpv.mpv_render_context_render(ctx, _renderParams);

            if (blendMode != ClipBlendMode.Normal)
                ApplyFastBlendAlpha(pBuf, targetW, targetH, stride, blendMode);
            else
                EnsureOpaqueIfNeeded(pBuf, targetW, targetH, stride);
        }
    }

    /// <summary>
    /// Ultra-fast UI-thread consumer (~0.2ms memcpy). Never blocks on libmpv decode or blending!
    /// Only recreates WriteableBitmap atomically when a complete new frame of a different size arrives.
    /// </summary>
    public unsafe bool PresentLatestFrameIfReady()
    {
        if (!_frontReady || _frontVersion == _presentedVersion)
            return false;

        int w, h, stride, ver;
        lock (_bufferLock)
        {
            if (!_frontReady || _frontVersion == _presentedVersion || _frontGen != _fileGeneration)
                return false;

            w = _frontW;
            h = _frontH;
            stride = _frontStride;
            ver = _frontVersion;

            if (_bitmap == null || _bmpWidth != w || _bmpHeight != h)
            {
                _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
                _bmpWidth = w;
                _bmpHeight = h;
            }

            _bitmap.Lock();
            try
            {
                int dstStride = _bitmap.BackBufferStride;
                byte* dst = (byte*)_bitmap.BackBuffer;
                fixed (byte* src = _frontBuffer)
                {
                    if (dstStride == stride)
                    {
                        long total = (long)stride * h;
                        Buffer.MemoryCopy(src, dst, total, total);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(src + y * stride, dst + y * dstStride, dstStride, stride);
                    }
                }
                _bitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                _bitmap.Unlock();
            }

            _presentedVersion = ver;
        }
        return true;
    }

    private static unsafe void EnsureOpaqueIfNeeded(byte* ptr, int width, int height, int stride)
    {
        if (height <= 0 || width <= 0) return;
        byte a0 = ptr[3];
        byte a1 = ptr[(width - 1) * 4 + 3];
        if (a0 != 0 || a1 != 0) return;

        var alphaMask = new Vector<uint>(0xFF000000u);
        int vecLen = Vector<uint>.Count;
        IntPtr basePtr = (IntPtr)ptr;

        if (height >= 360)
        {
            int bands = (height + 31) / 32;
            Parallel.For(0, bands, band =>
            {
                int yStart = band * 32;
                int yEnd = Math.Min(height, yStart + 32);
                byte* pBase = (byte*)basePtr;
                for (int y = yStart; y < yEnd; y++)
                    FillOpaqueRow((uint*)(pBase + y * stride), width, alphaMask, vecLen);
            });
        }
        else
        {
            for (int y = 0; y < height; y++)
                FillOpaqueRow((uint*)(ptr + y * stride), width, alphaMask, vecLen);
        }
    }

    private static unsafe void FillOpaqueRow(uint* row, int width, Vector<uint> alphaMask, int vecLen)
    {
        int x = 0;
        for (; x <= width - vecLen; x += vecLen)
        {
            var v = *(Vector<uint>*)(row + x);
            *(Vector<uint>*)(row + x) = System.Numerics.Vector.BitwiseOr(v, alphaMask);
        }
        for (; x < width; x++)
            row[x] |= 0xFF000000u;
    }

    public static unsafe void ApplyFastBlendAlpha(byte* ptr, int width, int height, int stride, ClipBlendMode mode)
    {
        if (mode == ClipBlendMode.Normal || width <= 0 || height <= 0) return;

        IntPtr basePtr = (IntPtr)ptr;
        bool isScreenLike = mode == ClipBlendMode.Screen || mode == ClipBlendMode.Lighten;

        if (height >= 240)
        {
            int bands = (height + 31) / 32;
            Parallel.For(0, bands, band =>
            {
                int yStart = band * 32;
                int yEnd = Math.Min(height, yStart + 32);
                byte* pBase = (byte*)basePtr;
                for (int y = yStart; y < yEnd; y++)
                    ProcessBlendRow(pBase + y * stride, width, isScreenLike);
            });
        }
        else
        {
            for (int y = 0; y < height; y++)
                ProcessBlendRow(ptr + y * stride, width, isScreenLike);
        }
    }

    private static unsafe void ProcessBlendRow(byte* row, int width, bool isScreenLike)
    {
        byte* end = row + width * 4;
        if (isScreenLike)
        {
            while (row < end)
            {
                byte b = row[0];
                byte g = row[1];
                byte r = row[2];
                int maxC = r >= g ? (r >= b ? r : b) : (g >= b ? g : b);
                row[3] = (byte)maxC;
                if (maxC == 0) *(uint*)row = 0u;
                row += 4;
            }
        }
        else
        {
            while (row < end)
            {
                byte b = row[0];
                byte g = row[1];
                byte r = row[2];
                int minC = r <= g ? (r <= b ? r : b) : (g <= b ? g : b);
                int a = 255 - minC;
                row[3] = (byte)a;
                int mul = a * 257;
                row[0] = (byte)((b * mul + 32768) >> 16);
                row[1] = (byte)((g * mul + 32768) >> 16);
                row[2] = (byte)((r * mul + 32768) >> 16);
                row += 4;
            }
        }
    }

    public static unsafe BitmapSource CreateBlendedImageCopy(BitmapSource source, ClipBlendMode mode)
    {
        if (mode == ClipBlendMode.Normal) return source;
        var conv = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        int w = conv.PixelWidth;
        int h = conv.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        conv.CopyPixels(pixels, stride, 0);

        fixed (byte* p = pixels)
            ApplyFastBlendAlpha(p, w, h, stride, mode);

        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wakeEvent.Set();
        try { _renderThread?.Join(500); } catch { }

        if (_renderCtx != IntPtr.Zero)
        {
            LibMpv.mpv_render_context_set_update_callback(_renderCtx, null, IntPtr.Zero);
            LibMpv.mpv_render_context_free(_renderCtx);
            _renderCtx = IntPtr.Zero;
        }
        if (_mpv != IntPtr.Zero)
        {
            LibMpv.mpv_terminate_destroy(_mpv);
            _mpv = IntPtr.Zero;
        }
        _wakeEvent.Dispose();
        _updateCallback = null;
    }
}
