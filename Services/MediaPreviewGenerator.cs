using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Media.Imaging;
using QueJian.Models;

namespace QueJian.Services;

public static class MediaPreviewGenerator
{
    private static readonly SemaphoreSlim BackgroundLimiter = new(2, 2);

    public static async Task<float[]> ExtractWaveformPeaksAsync(
        string filePath,
        int audioStreamIndex,
        double bucketSeconds = 0.05,
        CancellationToken ct = default)
    {
        const int sampleRate = 2000;
        int samplesPerBucket = Math.Max(10, (int)Math.Round(sampleRate * bucketSeconds));

        var ffmpeg = ToolPathResolver.GetFfmpegPath();
        var args = $"-v error -vn -sn -dn -i \"{filePath}\" -map 0:{audioStreamIndex} -ac 1 -ar {sampleRate} -f s16le -";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var peaks = new List<float>(4096);
        await BackgroundLimiter.WaitAsync(ct);
        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
            });

            var stdout = proc.StandardOutput.BaseStream;
            var buffer = new byte[16384];
            int countInBucket = 0;
            short maxAbs = 0;
            int carryByte = -1;

            while (!ct.IsCancellationRequested)
            {
                int read = await stdout.ReadAsync(buffer, ct);
                if (read <= 0) break;

                int i = 0;
                if (carryByte >= 0)
                {
                    short sample = (short)(carryByte | (buffer[0] << 8));
                    short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                    if (abs > maxAbs) maxAbs = abs;
                    countInBucket++;
                    if (countInBucket >= samplesPerBucket)
                    {
                        peaks.Add(maxAbs / 32768f);
                        maxAbs = 0;
                        countInBucket = 0;
                    }
                    carryByte = -1;
                    i = 1;
                }

                for (; i + 1 < read; i += 2)
                {
                    short sample = (short)(buffer[i] | (buffer[i + 1] << 8));
                    short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
                    if (abs > maxAbs) maxAbs = abs;
                    countInBucket++;
                    if (countInBucket >= samplesPerBucket)
                    {
                        peaks.Add(maxAbs / 32768f);
                        maxAbs = 0;
                        countInBucket = 0;
                    }
                }

                if (i < read) carryByte = buffer[i];
            }

            if (countInBucket > 0)
                peaks.Add(maxAbs / 32768f);

            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            // Non-fatal: timeline still renders cleanly without waveforms.
        }
        finally
        {
            BackgroundLimiter.Release();
        }

        return peaks.ToArray();
    }

    public static async Task<List<BitmapSource>> ExtractThumbnailsAsync(
        MediaAsset asset,
        int maxCount = 20,
        int thumbHeight = 54,
        CancellationToken ct = default)
    {
        var result = new List<BitmapSource>();
        var video = asset.PrimaryVideo;
        if (video == null || asset.Duration <= 0.1) return result;

        var tempDir = Path.Combine(Path.GetTempPath(), "QueJian_Thumbs", asset.Id);
        Directory.CreateDirectory(tempDir);

        await BackgroundLimiter.WaitAsync(ct);
        try
        {
            var ffmpeg = ToolPathResolver.GetFfmpegPath();
            var files = new List<string>();

            if (asset.Duration > 12.0 && maxCount >= 2)
            {
                // Ultra-fast keyframe seek sampling: skips full-video decode on 2GB+ / 20min+ files!
                var slots = new string[maxCount];
                using var thumbGate = new SemaphoreSlim(4, 4);
                var tasks = new Task[maxCount];
                double step = asset.Duration / maxCount;

                for (int i = 0; i < maxCount; i++)
                {
                    int idx = i;
                    double t = Math.Max(0, (idx + 0.5) * step);
                    string outJpg = Path.Combine(tempDir, $"thumb_{idx:D3}.jpg");
                    slots[idx] = outJpg;

                    tasks[idx] = Task.Run(async () =>
                    {
                        await thumbGate.WaitAsync(ct);
                        try
                        {
                            var args = $"-y -v error -ss {t.ToString("0.###", CultureInfo.InvariantCulture)} -i \"{asset.FilePath}\" " +
                                       $"-map 0:{video.Index} -an -sn -dn -frames:v 1 -vf \"scale=-2:{thumbHeight}\" -q:v 5 \"{outJpg}\"";
                            var psi = new ProcessStartInfo
                            {
                                FileName = ffmpeg,
                                Arguments = args,
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardError = true
                            };
                            using var proc = new Process { StartInfo = psi };
                            proc.Start();
                            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                            using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } });
                            await proc.WaitForExitAsync(ct);
                        }
                        catch { }
                        finally { thumbGate.Release(); }
                    }, ct);
                }

                await Task.WhenAll(tasks);
                files = slots.Where(File.Exists).ToList();
            }
            else
            {
                double fps = Math.Clamp(maxCount / Math.Max(0.5, asset.Duration), 0.05, 4.0);
                var pattern = Path.Combine(tempDir, "thumb_%03d.jpg");
                var args = $"-v error -i \"{asset.FilePath}\" -map 0:{video.Index} -an -sn -dn -vf \"fps={fps.ToString("0.####", CultureInfo.InvariantCulture)},scale=-2:{thumbHeight}\" -frames:v {maxCount} -q:v 5 \"{pattern}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };

                using var proc = new Process { StartInfo = psi };
                proc.Start();
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                using var reg = ct.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                });
                await proc.WaitForExitAsync(ct);
                files = Directory.GetFiles(tempDir, "thumb_*.jpg").OrderBy(f => f).ToList();
            }
            foreach (var f in files)
            {
                if (ct.IsCancellationRequested) break;
                var bytes = await File.ReadAllBytesAsync(f, ct);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                result.Add(bmp);
            }
        }
        catch
        {
            // Non-fatal: timeline renders clip block even without thumbnails.
        }
        finally
        {
            BackgroundLimiter.Release();
            try { Directory.Delete(tempDir, true); } catch { }
        }

        return result;
    }
}
