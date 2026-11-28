using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class AutoUpdateService
{
    public const string CurrentVersion = "0.1";
    public const string DefaultMediaFireFolderUrl = "https://app.mediafire.com/folder/5t179wadqxyzb";

    private readonly SourceStoreService _store;
    private readonly HttpClient _http;
    private int _isChecking;

    public event Action? UpdateReadyToRestart;

    public AutoUpdateService(SourceStoreService store, HttpClient http)
    {
        _store = store;
        _http = http;
    }

    public void CheckAndApplyInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = await _store.GetConfigAsync();
                if (!cfg.AutoUpdateEnabled) return;
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? DefaultMediaFireFolderUrl
                    : cfg.UpdateFolderUrl;

                await CheckAndApplyAsync(url, CancellationToken.None);
            }
            catch
            {
            }
        });
    }

    public async Task<UpdateCheckResult> CheckAndApplyAsync(string folderUrl, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _isChecking, 1) == 1)
        {
            return new UpdateCheckResult(false, CurrentVersion, null, "Ya hay una comprobación de actualización en curso.");
        }

        try
        {
            var folderKey = ExtractFolderKey(folderUrl);
            if (string.IsNullOrWhiteSpace(folderKey))
            {
                return new UpdateCheckResult(false, CurrentVersion, null, "URL de carpeta MediaFire inválida.");
            }

            var candidate = await FindLatestUpdateAsync(folderKey, ct);
            if (candidate is null)
            {
                return new UpdateCheckResult(false, CurrentVersion, null, $"Ya tienes la última versión ({CurrentVersion}).");
            }

            await DownloadAndApplyUpdateAsync(candidate, ct);
            return new UpdateCheckResult(true, CurrentVersion, candidate.VersionString, $"Actualizando a {candidate.VersionString}...");
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    private async Task<UpdateCandidate?> FindLatestUpdateAsync(string folderKey, CancellationToken ct)
    {
        var apiUrl = $"https://www.mediafire.com/api/1.4/folder/get_content.php?content_type=files&folder_key={Uri.EscapeDataString(folderKey)}&response_format=json";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var responseEl) ||
            !responseEl.TryGetProperty("folder_content", out var contentEl) ||
            !contentEl.TryGetProperty("files", out var filesEl) ||
            filesEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var currentParsed = ParseSemVer(CurrentVersion);
        UpdateCandidate? best = null;

        foreach (var file in filesEl.EnumerateArray())
        {
            var filename = file.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(filename)) continue;

            var ext = Path.GetExtension(filename);
            if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var verMatch = VersionInFilenameRegex().Match(filename);
            if (!verMatch.Success) continue;

            var verStr = verMatch.Groups[1].Value;
            var candidateVer = ParseSemVer(verStr);
            if (candidateVer <= currentParsed) continue;

            var normalLink = file.TryGetProperty("links", out var links) &&
                             links.TryGetProperty("normal_download", out var nl)
                ? nl.GetString() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(normalLink)) continue;

            if (best is null || candidateVer > best.ParsedVersion)
            {
                best = new UpdateCandidate(filename, verStr, candidateVer, normalLink);
            }
        }

        return best;
    }

    private async Task DownloadAndApplyUpdateAsync(UpdateCandidate candidate, CancellationToken ct)
    {
        var directUrl = await ResolveMediaFireDirectUrlAsync(candidate.NormalDownloadUrl, ct);
        if (string.IsNullOrWhiteSpace(directUrl))
        {
            throw new InvalidOperationException("No se pudo obtener el enlace directo de descarga desde MediaFire.");
        }

        var updatesDir = Path.Combine(_store.DataDirectory, "updates");
        var stagingDir = Path.Combine(updatesDir, "staging");
        if (Directory.Exists(stagingDir))
        {
            Directory.Delete(stagingDir, recursive: true);
        }
        Directory.CreateDirectory(updatesDir);
        Directory.CreateDirectory(stagingDir);

        var downloadPath = Path.Combine(updatesDir, candidate.Filename);
        using (var req = new HttpRequestMessage(HttpMethod.Get, directUrl))
        {
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(downloadPath);
            await resp.Content.CopyToAsync(fs, ct);
        }

        if (candidate.Filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(downloadPath, stagingDir, overwriteFiles: true);
        }
        else
        {
            File.Copy(downloadPath, Path.Combine(stagingDir, "AnimeW.exe"), overwrite: true);
        }

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "AnimeW.exe");
        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(updatesDir, "apply_update.ps1");

        var script = $$"""
            $ErrorActionPreference = 'SilentlyContinue'
            Wait-Process -Id {{pid}} -Timeout 15
            Start-Sleep -Milliseconds 400
            Copy-Item -Path "{{stagingDir}}\*" -Destination "{{appDir}}" -Recurse -Force
            Start-Process -FilePath "{{exePath}}" -WorkingDirectory "{{appDir}}"
            Remove-Item -Path "{{stagingDir}}" -Recurse -Force
            Remove-Item -Path "{{downloadPath}}" -Force
            Remove-Item -Path $MyInvocation.MyCommand.Path -Force
            """;

        await File.WriteAllTextAsync(scriptPath, script, ct);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });

        UpdateReadyToRestart?.Invoke();
    }

    private async Task<string?> ResolveMediaFireDirectUrlAsync(string pageUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var html = await resp.Content.ReadAsStringAsync(ct);

        var match = MediaFireDownloadBtnRegex().Match(html);
        if (match.Success) return match.Groups[1].Value;

        var fallback = MediaFireDirectHostRegex().Match(html);
        return fallback.Success ? fallback.Groups[1].Value : null;
    }

    private static string? ExtractFolderKey(string url)
    {
        var m = FolderKeyRegex().Match(url ?? string.Empty);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static Version ParseSemVer(string v)
    {
        var clean = v.Trim().TrimStart('v', 'V');
        return Version.TryParse(clean, out var parsed) ? parsed : new Version(0, 0);
    }

    private sealed record UpdateCandidate(string Filename, string VersionString, Version ParsedVersion, string NormalDownloadUrl);

    [GeneratedRegex(@"folder/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FolderKeyRegex();

    [GeneratedRegex(@"[_\-\sv](\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionInFilenameRegex();

    [GeneratedRegex(@"id=""downloadButton""[^>]*href=""(https?://[^""]+)""|href=""(https?://[^""]+)""[^>]*id=""downloadButton""", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireDownloadBtnRegex();

    [GeneratedRegex(@"(https?://download\d+\.mediafire\.com/[^\s""'<>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireDirectHostRegex();
}
