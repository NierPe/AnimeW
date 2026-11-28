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
    public const string DefaultGitHubRepoUrl = "https://github.com/NierPe/AnimeW";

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
            if (TryExtractGitHubRepo(folderUrl, out var owner, out var repo))
            {
                var ghCandidate = await FindLatestGitHubUpdateAsync(owner, repo, ct);
                if (ghCandidate is null)
                {
                    return new UpdateCheckResult(false, CurrentVersion, null, $"Ya tienes la última versión ({CurrentVersion}).");
                }

                await DownloadAndApplyUpdateAsync(ghCandidate, ct);
                return new UpdateCheckResult(true, CurrentVersion, ghCandidate.VersionString, $"Actualizando desde GitHub a {ghCandidate.VersionString}...");
            }

            var folderKey = ExtractFolderKey(folderUrl);
            if (string.IsNullOrWhiteSpace(folderKey))
            {
                return new UpdateCheckResult(false, CurrentVersion, null, "URL de actualización inválida (usa un repo de GitHub o carpeta de MediaFire).");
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
                best = new UpdateCandidate(filename, verStr, candidateVer, normalLink, IsDirectDownload: false);
            }
        }

        return best;
    }

    private async Task<UpdateCandidate?> FindLatestGitHubUpdateAsync(string owner, string repo, CancellationToken ct)
    {
        var apiUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.UserAgent.ParseAdd("AnimeW-Updater/1.0");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        var verStr = tagName.Trim().TrimStart('v', 'V');
        var candidateVer = ParseSemVer(verStr);
        if (candidateVer <= ParseSemVer(CurrentVersion))
        {
            return null;
        }

        if (!root.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestName = null;
        string? bestUrl = null;
        var bestPriority = -1;

        foreach (var asset in assetsEl.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
            var dlUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dlUrl)) continue;

            var ext = Path.GetExtension(name);
            int priority = -1;
            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) priority = 3;
            else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("setup", StringComparison.OrdinalIgnoreCase)) priority = 2;
            else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) priority = 1;

            if (priority > bestPriority)
            {
                bestPriority = priority;
                bestName = name;
                bestUrl = dlUrl;
            }
        }

        if (string.IsNullOrWhiteSpace(bestName) || string.IsNullOrWhiteSpace(bestUrl))
        {
            return null;
        }

        return new UpdateCandidate(bestName, verStr, candidateVer, bestUrl, IsDirectDownload: true);
    }

    private async Task DownloadAndApplyUpdateAsync(UpdateCandidate candidate, CancellationToken ct)
    {
        var directUrl = candidate.IsDirectDownload
            ? candidate.NormalDownloadUrl
            : await ResolveMediaFireDirectUrlAsync(candidate.NormalDownloadUrl, ct);
        if (string.IsNullOrWhiteSpace(directUrl))
        {
            throw new InvalidOperationException("No se pudo obtener el enlace directo de descarga de la actualización.");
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

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exePath = Environment.ProcessPath ?? Path.Combine(appDir, "AnimeW.exe");
        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(updatesDir, "apply_update.ps1");

        string script;
        var isSetupInstaller = candidate.Filename.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                               candidate.Filename.Contains("setup", StringComparison.OrdinalIgnoreCase);

        if (isSetupInstaller)
        {
            script = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                Wait-Process -Id {{pid}} -Timeout 15
                Start-Sleep -Milliseconds 400
                Start-Process -FilePath "{{downloadPath}}" -ArgumentList "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS" -Wait
                Remove-Item -Path "{{stagingDir}}" -Recurse -Force
                Remove-Item -Path "{{downloadPath}}" -Force
                Remove-Item -Path $MyInvocation.MyCommand.Path -Force
                """;
        }
        else
        {
            if (candidate.Filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(downloadPath, stagingDir, overwriteFiles: true);
            }
            else
            {
                File.Copy(downloadPath, Path.Combine(stagingDir, "AnimeW.exe"), overwrite: true);
            }

            script = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                Wait-Process -Id {{pid}} -Timeout 15
                Start-Sleep -Milliseconds 400
                Copy-Item -Path "{{stagingDir}}\*" -Destination "{{appDir}}" -Recurse -Force
                Start-Process -FilePath "{{exePath}}" -WorkingDirectory "{{appDir}}"
                Remove-Item -Path "{{stagingDir}}" -Recurse -Force
                Remove-Item -Path "{{downloadPath}}" -Force
                Remove-Item -Path $MyInvocation.MyCommand.Path -Force
                """;
        }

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

    private static bool TryExtractGitHubRepo(string url, out string owner, out string repo)
    {
        var m = GitHubRepoRegex().Match(url ?? string.Empty);
        if (m.Success)
        {
            owner = m.Groups[1].Value;
            repo = m.Groups[2].Value;
            return true;
        }
        owner = string.Empty;
        repo = string.Empty;
        return false;
    }

    private sealed record UpdateCandidate(string Filename, string VersionString, Version ParsedVersion, string NormalDownloadUrl, bool IsDirectDownload = false);

    [GeneratedRegex(@"github\.com/([a-zA-Z0-9_.\-]+)/([a-zA-Z0-9_.\-]+?)(?:\.git|/|#|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRepoRegex();

    [GeneratedRegex(@"folder/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FolderKeyRegex();

    [GeneratedRegex(@"[_\-\sv](\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionInFilenameRegex();

    [GeneratedRegex(@"id=""downloadButton""[^>]*href=""(https?://[^""]+)""|href=""(https?://[^""]+)""[^>]*id=""downloadButton""", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireDownloadBtnRegex();

    [GeneratedRegex(@"(https?://download\d+\.mediafire\.com/[^\s""'<>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireDirectHostRegex();
}
