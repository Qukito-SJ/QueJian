using System.Globalization;
using System.IO;
using QueJian.Native;

namespace QueJian.Services;

/// <summary>
/// Lightweight audio-only libmpv engine (vo=null, vid=no) enabling true multi-track live audio mixing
/// (e.g., multi-track game/voice audio + external BGM) with full -60..+24 dB gain control,
/// real-time fade envelopes, Mute/Solo, speed & reverse direction.
/// </summary>
public sealed class MpvAudioPlayer : IDisposable
{
    private IntPtr _mpv = IntPtr.Zero;
    private bool _disposed;
    private string _currentPath = string.Empty;

    // Dirty-checking caches
    private string _lastAid = string.Empty;
    private double _lastSpeed = double.NaN;
    private double _lastVolume = double.NaN;
    private bool _lastPaused = true;
    private bool _lastMuted;
    private bool? _lastBackward;

    public bool IsReady => _mpv != IntPtr.Zero && !_disposed;
    public string CurrentFilePath => _currentPath;

    public bool Initialize()
    {
        try
        {
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll")))
                return false;

            _mpv = LibMpv.mpv_create();
            if (_mpv == IntPtr.Zero) return false;

            LibMpv.SetOptionString(_mpv, "vo", "null");
            LibMpv.SetOptionString(_mpv, "vid", "no");
            LibMpv.SetOptionString(_mpv, "audio-display", "no");
            LibMpv.SetOptionString(_mpv, "keep-open", "yes");
            LibMpv.SetOptionString(_mpv, "idle", "yes");
            LibMpv.SetOptionString(_mpv, "hr-seek", "yes");
            LibMpv.SetOptionString(_mpv, "demuxer-max-bytes", "60MiB");
            LibMpv.SetOptionString(_mpv, "demuxer-max-back-bytes", "60MiB");
            LibMpv.SetOptionString(_mpv, "volume-max", "1600"); // Full +24 dB boost (15.85x)
            LibMpv.SetOptionString(_mpv, "pause", "yes");

            int err = LibMpv.mpv_initialize(_mpv);
            if (err < 0)
            {
                LibMpv.mpv_terminate_destroy(_mpv);
                _mpv = IntPtr.Zero;
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void LoadFile(string path, string aid, double startSeconds, bool startPaused)
    {
        if (!IsReady || string.IsNullOrWhiteSpace(path)) return;
        _currentPath = path;
        _lastPaused = startPaused;
        _lastAid = string.Empty;
        _lastBackward = null;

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
        SetAudioTrack(aid);
    }

    public void SetAudioTrack(string aid)
    {
        if (!IsReady || _lastAid == aid) return;
        _lastAid = aid;
        LibMpv.SetPropertyString(_mpv, "aid", string.IsNullOrWhiteSpace(aid) ? "auto" : aid);
    }

    public void Seek(double seconds, bool exact)
    {
        if (!IsReady) return;
        if (seconds < 0) seconds = 0;
        LibMpv.Command(_mpv, "seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), exact ? "absolute+exact" : "absolute+keyframes");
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

    public void SetMute(bool muted)
    {
        if (!IsReady || _lastMuted == muted) return;
        _lastMuted = muted;
        LibMpv.SetPropertyFlag(_mpv, "mute", muted);
    }

    public void SetVolumeGain(double clipDb, double fadeFactor01, double masterVol0To100)
    {
        if (!IsReady) return;
        double effective;
        if (clipDb <= -59.5 || fadeFactor01 <= 0.001 || masterVol0To100 <= 0.05)
            effective = 0.0;
        else
            effective = Math.Clamp(masterVol0To100 * fadeFactor01 * Math.Pow(10.0, clipDb / 20.0), 0.0, 1600.0);

        if (!double.IsNaN(_lastVolume) && Math.Abs(_lastVolume - effective) < 0.15) return;
        _lastVolume = effective;
        LibMpv.SetPropertyDouble(_mpv, "volume", effective);
    }

    public double GetTimePos()
    {
        if (!IsReady) return 0;
        return LibMpv.TryGetPropertyDouble(_mpv, "time-pos", out var pos) ? pos : 0;
    }

    public void Stop()
    {
        if (!IsReady) return;
        _currentPath = string.Empty;
        LibMpv.Command(_mpv, "stop");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mpv != IntPtr.Zero)
        {
            LibMpv.mpv_terminate_destroy(_mpv);
            _mpv = IntPtr.Zero;
        }
    }
}
