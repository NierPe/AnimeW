using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed class FfmpegService
{
    private readonly SourceStoreService _store;
    private readonly string _thumbsCacheDir;

    public FfmpegService(SourceStoreService store)
    {
        _store = store;
        _thumbsCacheDir = Path.Combine(store.CacheDirectory, "thumbnails");
        Directory.CreateDirectory(_thumbsCacheDir);
    }

    public bool IsAvailable => ToolLocatorService.HasFfmpeg && ToolLocatorService.HasFfprobe;

    public async Task<VideoProbeResult?> ProbeVideoAsync(string videoPath, CancellationToken ct = default)
    {
        var ffprobe = ToolLocatorService.FfprobePath;
        if (string.IsNullOrWhiteSpace(ffprobe) || !File.Exists(ffprobe) || !File.Exists(videoPath))
        {
            return null;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                Arguments = $"-v error -show_entries format=duration,size,bit_rate:stream=index,codec_name,codec_type,width,height -of json \"{videoPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;

            double duration = 0;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durEl) &&
                double.TryParse(durEl.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsedDur))
            {
                duration = parsedDur;
            }

            var result = new VideoProbeResult
            {
                FilePath = videoPath,
                DurationSeconds = duration
            };

            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var type = s.TryGetProperty("codec_type", out var tEl) ? tEl.GetString() : null;
                    var codec = s.TryGetProperty("codec_name", out var cEl) ? cEl.GetString() : "";

                    if (string.Equals(type, "video", StringComparison.OrdinalIgnoreCase))
                    {
                        result.VideoCodec = codec ?? "";
                        if (s.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out var w)) result.Width = w;
                        if (s.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out var h)) result.Height = h;
                    }
                    else if (string.Equals(type, "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        result.AudioStreams.Add(codec ?? "audio");
                    }
                    else if (string.Equals(type, "subtitle", StringComparison.OrdinalIgnoreCase))
                    {
                        result.SubtitleStreams.Add(codec ?? "sub");
                    }
                }
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> GetOrGenerateThumbnailAsync(string videoSource, double second, string? cacheKey = null, CancellationToken ct = default)
    {
        var ffmpeg = ToolLocatorService.FfmpegPath;
        var isHttp = videoSource.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     videoSource.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg) || (!isHttp && !File.Exists(videoSource)))
        {
            return null;
        }

        try
        {
            var keySource = string.IsNullOrWhiteSpace(cacheKey) ? videoSource : cacheKey;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource.ToLowerInvariant())))[..12];
            var folder = Path.Combine(_thumbsCacheDir, hash);
            Directory.CreateDirectory(folder);

            // Redondear a intervalos de 2s (local) o 4s (HTTP) para aprovechar la caché al pasar el cursor
            var step = isHttp ? 4.0 : 2.0;
            var bucketSec = Math.Max(0, (int)(Math.Round(second / step) * step));
            var thumbFile = Path.Combine(folder, $"thumb_{bucketSec}.jpg");

            if (File.Exists(thumbFile) && new FileInfo(thumbFile).Length > 0)
            {
                return thumbFile;
            }

            var secStr = bucketSec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-ss {secStr} -i \"{videoSource}\" -vframes 1 -q:v 4 -vf \"scale=220:-1\" -y \"{thumbFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(isHttp ? 5 : 8));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            return File.Exists(thumbFile) && new FileInfo(thumbFile).Length > 0 ? thumbFile : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> OptimizeForFastStartAsync(string inputPath, string outputPath, CancellationToken ct = default)
    {
        var ffmpeg = ToolLocatorService.FfmpegPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg) || !File.Exists(inputPath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-y -v error -i \"{inputPath}\" -c copy -movflags +faststart \"{outputPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return false;

            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0 && File.Exists(outputPath);
        }
        catch
        {
            return false;
        }
    }

    public string? GetStoryboardImagePath(string id)
    {
        var safeId = new string((id ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(safeId)) return null;
        var p = Path.Combine(_thumbsCacheDir, $"sb_{safeId}.jpg");
        return File.Exists(p) ? p : null;
    }

    public async Task<StoryboardResult?> GenerateStoryboardAsync(string videoPath, CancellationToken ct = default)
    {
        var ffmpeg = ToolLocatorService.FfmpegPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg) || !File.Exists(videoPath))
        {
            return null;
        }

        try
        {
            var probe = await ProbeVideoAsync(videoPath, ct);
            var duration = probe?.DurationSeconds ?? 0;
            if (duration <= 5) duration = 1440; // fallback 24 min si no hay duración

            const int cols = 10;
            const int thumbW = 160;
            const int thumbH = 90;
            var interval = Math.Max(5, (int)Math.Ceiling(duration / 50.0));
            var totalFrames = Math.Max(1, (int)Math.Floor(duration / interval));
            var rows = Math.Max(1, (int)Math.Ceiling(totalFrames / (double)cols));

            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(videoPath.ToLowerInvariant()));
            var id = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
            var sbPath = Path.Combine(_thumbsCacheDir, $"sb_{id}.jpg");
            var metaPath = Path.Combine(_thumbsCacheDir, $"sb_{id}.json");

            if (File.Exists(sbPath) && File.Exists(metaPath))
            {
                var cachedJson = await File.ReadAllTextAsync(metaPath, ct);
                var cached = JsonSerializer.Deserialize<StoryboardResult>(cachedJson);
                if (cached is not null) return cached;
            }

            var vf = $"fps=1/{interval},scale={thumbW}:{thumbH}:force_original_aspect_ratio=decrease,pad={thumbW}:{thumbH}:(ow-iw)/2:(oh-ih)/2,tile={cols}x{rows}";
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-y -v error -i \"{videoPath}\" -vf \"{vf}\" -frames:v 1 -q:v 6 \"{sbPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            if (!File.Exists(sbPath) || new FileInfo(sbPath).Length == 0)
            {
                return null;
            }

            var result = new StoryboardResult
            {
                Id = id,
                ImageUrl = $"/api/video/storyboard-image?id={id}",
                IntervalSeconds = interval,
                Columns = cols,
                Rows = rows,
                ThumbWidth = thumbW,
                ThumbHeight = thumbH,
                TotalFrames = totalFrames,
                DurationSeconds = duration
            };
            await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(result), ct);
            return result;
        }
        catch
        {
            return null;
        }
    }
}
