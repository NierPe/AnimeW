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

    public async Task<string?> GetOrGenerateThumbnailAsync(string videoPath, double second, CancellationToken ct = default)
    {
        var ffmpeg = ToolLocatorService.FfmpegPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg) || !File.Exists(videoPath))
        {
            return null;
        }

        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(videoPath.ToLowerInvariant())))[..12];
            var folder = Path.Combine(_thumbsCacheDir, hash);
            Directory.CreateDirectory(folder);

            // Redondear a intervalos de 2 segundos para aprovechar la caché al pasar el cursor
            var bucketSec = Math.Max(0, (int)(Math.Round(second / 2.0) * 2));
            var thumbFile = Path.Combine(folder, $"thumb_{bucketSec}.jpg");

            if (File.Exists(thumbFile) && new FileInfo(thumbFile).Length > 0)
            {
                return thumbFile;
            }

            var secStr = bucketSec.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-ss {secStr} -i \"{videoPath}\" -vframes 1 -q:v 3 -vf \"scale=220:-1\" -y \"{thumbFile}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            await proc.WaitForExitAsync(ct);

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
}
