using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed class Aria2Service
{
    private static readonly Regex AriaProgressRegex = new(
        @"\[#\w+\s+(?<dl>[^\/]+)\/(?<total>[^\(]+)\((?<pct>\d+)%\)\s+CN:(?<cn>\d+)\s+DL:(?<speed>[^\s]+)(\s+ETA:(?<eta>[^\]]+))?\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly SourceStoreService _store;

    public Aria2Service(SourceStoreService store)
    {
        _store = store;
    }

    public bool IsAvailable => ToolLocatorService.HasAria2c;

    public async Task<bool> DownloadFileAsync(
        string urlOrMagnet,
        string destinationDir,
        string? outputFileName = null,
        Action<AriaDownloadProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        var aria2 = ToolLocatorService.Aria2cPath;
        if (string.IsNullOrWhiteSpace(aria2) || !File.Exists(aria2))
        {
            throw new FileNotFoundException("No se encontró el ejecutable aria2c en el sistema.");
        }

        Directory.CreateDirectory(destinationDir);

        var argsBuilder = new List<string>
        {
            "--enable-color=false",
            "--summary-interval=1",
            "--file-allocation=none",
            "--max-connection-per-server=16",
            "--split=16",
            "--min-split-size=1M",
            "--max-concurrent-downloads=4",
            $"--dir=\"{destinationDir}\""
        };

        if (!string.IsNullOrWhiteSpace(outputFileName))
        {
            argsBuilder.Add($"--out=\"{outputFileName}\"");
        }

        // Si es un magnet o torrent, activar aceleración BitTorrent
        if (urlOrMagnet.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) ||
            urlOrMagnet.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
        {
            argsBuilder.Add("--bt-max-peers=120");
            argsBuilder.Add("--seed-time=0");
            argsBuilder.Add("--follow-torrent=mem");
        }

        argsBuilder.Add($"\"{urlOrMagnet}\"");

        var psi = new ProcessStartInfo
        {
            FileName = aria2,
            Arguments = string.Join(" ", argsBuilder),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = new Process { StartInfo = psi };
        var progress = new AriaDownloadProgress
        {
            TaskId = Guid.NewGuid().ToString("N")[..8]
        };

        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;

            var match = AriaProgressRegex.Match(e.Data);
            if (match.Success)
            {
                if (double.TryParse(match.Groups["pct"].Value, out var pct))
                {
                    progress.Percent = pct;
                }
                progress.SpeedDisplay = match.Groups["speed"].Value;
                progress.DownloadedDisplay = match.Groups["dl"].Value.Trim();
                progress.TotalDisplay = match.Groups["total"].Value.Trim();
                progress.EtaDisplay = match.Groups["eta"].Success ? match.Groups["eta"].Value.Trim() : "--";
                onProgress?.Invoke(progress);
            }
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            await proc.WaitForExitAsync(ct);
            progress.IsComplete = proc.ExitCode == 0;
            if (!progress.IsComplete)
            {
                progress.ErrorMessage = $"aria2c terminó con código de error {proc.ExitCode}";
            }
            onProgress?.Invoke(progress);
            return proc.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
