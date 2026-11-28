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
                var url = ResolveEffectiveRepoUrl(cfg.UpdateFolderUrl);
                await CheckAndApplyAsync(url, CancellationToken.None);
            }
            catch
            {
            }
        });
    }

    public async Task<UpdateCheckResult> CheckAndApplyAsync(string? repoUrl, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _isChecking, 1) == 1)
        {
            return new UpdateCheckResult(false, CurrentVersion, null, "Ya hay una comprobación de actualización en curso.");
        }

        try
        {
            var effectiveUrl = ResolveEffectiveRepoUrl(repoUrl);
            if (!TryExtractGitHubRepo(effectiveUrl, out var owner, out var repo))
            {
                return new UpdateCheckResult(false, CurrentVersion, null, "URL de repositorio de GitHub inválida.");
            }

            var candidate = await FindLatestGitHubUpdateAsync(owner, repo, ct);
            if (candidate is null)
            {
                return new UpdateCheckResult(false, CurrentVersion, null, $"Ya tienes la última versión ({CurrentVersion}).");
            }

            await DownloadAndApplyUpdateAsync(candidate, ct);
            return new UpdateCheckResult(true, CurrentVersion, candidate.VersionString, $"Actualizando desde GitHub a {candidate.VersionString}...");
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    private static string ResolveEffectiveRepoUrl(string? configuredUrl)
    {
        if (string.IsNullOrWhiteSpace(configuredUrl) ||
            configuredUrl.Contains("mediafire.com", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultGitHubRepoUrl;
        }
        return configuredUrl.Trim();
    }

    private async Task<UpdateCandidate?> FindLatestGitHubUpdateAsync(string owner, string repo, CancellationToken ct)
    {
        var apiUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases?per_page=15";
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
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var currentParsed = ParseSemVer(CurrentVersion);
        UpdateCandidate? bestRelease = null;

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            var tagName = rel.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var candidateVer = ParseSemVer(tagName);
            if (candidateVer <= currentParsed)
            {
                continue;
            }

            if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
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
                continue;
            }

            if (bestRelease is null || candidateVer > bestRelease.ParsedVersion)
            {
                var cleanVer = candidateVer.ToString();
                bestRelease = new UpdateCandidate(bestName, cleanVer, candidateVer, bestUrl);
            }
        }

        return bestRelease;
    }

    private async Task DownloadAndApplyUpdateAsync(UpdateCandidate candidate, CancellationToken ct)
    {
        var updatesDir = Path.Combine(_store.DataDirectory, "updates");
        var stagingDir = Path.Combine(updatesDir, "staging");
        if (Directory.Exists(stagingDir))
        {
            Directory.Delete(stagingDir, recursive: true);
        }
        Directory.CreateDirectory(updatesDir);
        Directory.CreateDirectory(stagingDir);

        var downloadPath = Path.Combine(updatesDir, candidate.Filename);
        using (var dlClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(10) })
        using (var req = new HttpRequestMessage(HttpMethod.Get, candidate.DownloadUrl))
        {
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");
            using var resp = await dlClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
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
                if (Test-Path "{{exePath}}") { Start-Process -FilePath "{{exePath}}" -WorkingDirectory "{{appDir}}" }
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

    private static Version ParseSemVer(string v)
    {
        var m = SemVerDigitsRegex().Match(v ?? string.Empty);
        if (m.Success && Version.TryParse(m.Groups[1].Value, out var parsed))
        {
            return parsed;
        }
        return new Version(0, 0);
    }

    private sealed record UpdateCandidate(string Filename, string VersionString, Version ParsedVersion, string DownloadUrl);

    [GeneratedRegex(@"github\.com/([a-zA-Z0-9_.\-]+)/([a-zA-Z0-9_.\-]+?)(?:\.git|/|#|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRepoRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)+)")]
    private static partial Regex SemVerDigitsRegex();
}
