using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class AutoUpdateService
{
    /// <summary>
    /// Versión de la build actual. Se toma del assembly para que el release por
    /// tag (Version/ApplicationDisplayVersion) coincida con lo que ve el updater.
    /// </summary>
    public static readonly string CurrentVersion = ResolveCurrentVersion();

    public const string DefaultGitHubRepoUrl = "https://github.com/NierPe/AnimeW";

    private readonly SourceStoreService _store;
    private readonly HttpClient _http;
    private int _isChecking;
    private UpdateCandidate? _pendingCandidate;
    private volatile UpdateProgressSnapshot _downloadProgress = new(false, "idle", 0, 0, 0, 0);
    public UpdateCheckResult? PendingUpdateResult { get; private set; }
    public UpdateProgressSnapshot GetDownloadProgress() => _downloadProgress;

#if ANDROID
    public event Action<string>? AndroidApkReadyToInstall;
#else
    public event Action? UpdateReadyToRestart;
#endif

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
                await CheckForUpdateAsync(url, CancellationToken.None);
            }
            catch
            {
            }
        });
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(string? repoUrl, CancellationToken ct = default)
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
                _pendingCandidate = null;
                PendingUpdateResult = new UpdateCheckResult(false, CurrentVersion, null, $"Ya tienes la última versión ({CurrentVersion}).");
                return PendingUpdateResult;
            }

            _pendingCandidate = candidate;
            PendingUpdateResult = new UpdateCheckResult(true, CurrentVersion, candidate.VersionString, $"Encontramos una actualización (v{candidate.VersionString}). ¿Deseas actualizar ahora?");
            return PendingUpdateResult;
        }
        finally
        {
            Interlocked.Exchange(ref _isChecking, 0);
        }
    }

    public async Task<UpdateCheckResult> ApplyPendingUpdateAsync(string? repoUrl, CancellationToken ct = default)
    {
        var candidate = _pendingCandidate;
        if (candidate is null)
        {
            var check = await CheckForUpdateAsync(repoUrl, ct);
            if (!check.UpdateFound || _pendingCandidate is null)
            {
                return check;
            }
            candidate = _pendingCandidate;
        }

        await DownloadAndApplyUpdateAsync(candidate, ct);
        return new UpdateCheckResult(true, CurrentVersion, candidate.VersionString, $"Actualizando desde GitHub a v{candidate.VersionString}...");
    }

    public async Task<UpdateCheckResult> CheckAndApplyAsync(string? repoUrl, CancellationToken ct = default)
    {
        var check = await CheckForUpdateAsync(repoUrl, ct);
        if (!check.UpdateFound) return check;
        return await ApplyPendingUpdateAsync(repoUrl, ct);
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
#if ANDROID
        var apiUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases?per_page=15";
        using var apiReq = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        apiReq.Headers.UserAgent.ParseAdd("AnimeW-Android-Updater/1.0");
        apiReq.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var apiResp = await _http.SendAsync(apiReq, HttpCompletionOption.ResponseContentRead, ct);
        if (apiResp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        apiResp.EnsureSuccessStatusCode();

        var json = await apiResp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var currentParsed = ParseSemVer(CurrentVersion);
        string? bestName = null;
        string? bestUrl = null;
        var bestVer = new Version(0, 0);

        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draftEl) && draftEl.GetBoolean()) continue;
            var tagName = rel.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var tagVer = ParseSemVer(tagName);

            if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array) continue;
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var fileName = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                var dlUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(dlUrl)) continue;
                if (!fileName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) continue;

                var fileVer = ParseSemVer(fileName);
                var effectiveVer = fileVer > new Version(0, 0) ? fileVer : tagVer;
                if (effectiveVer > bestVer)
                {
                    bestVer = effectiveVer;
                    bestName = fileName;
                    bestUrl = dlUrl;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(bestName) || string.IsNullOrWhiteSpace(bestUrl) || bestVer <= currentParsed)
        {
            return null;
        }

        return new UpdateCandidate(bestName, bestVer.ToString(), bestVer, bestUrl);
#else
        var latestPageUrl = $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest";
        using var req = new HttpRequestMessage(HttpMethod.Get, latestPageUrl);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        resp.EnsureSuccessStatusCode();

        var finalUri = resp.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
        var tagMarker = "/releases/tag/";
        var tagIdx = finalUri.IndexOf(tagMarker, StringComparison.OrdinalIgnoreCase);
        if (tagIdx < 0)
        {
            return null;
        }

        var rawTag = Uri.UnescapeDataString(finalUri[(tagIdx + tagMarker.Length)..].Trim('/'));
        if (string.IsNullOrWhiteSpace(rawTag))
        {
            return null;
        }

        var assetsUrl = $"https://github.com/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/expanded_assets/{Uri.EscapeDataString(rawTag)}";
        using var assetsReq = new HttpRequestMessage(HttpMethod.Get, assetsUrl);
        assetsReq.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");

        using var assetsResp = await _http.SendAsync(assetsReq, HttpCompletionOption.ResponseContentRead, ct);
        assetsResp.EnsureSuccessStatusCode();
        var assetsHtml = await assetsResp.Content.ReadAsStringAsync(ct);

        var currentParsed = ParseSemVer(CurrentVersion);
        var tagVer = ParseSemVer(rawTag);

        string? bestName = null;
        string? bestUrl = null;
        var bestPriority = -1;
        var bestVer = new Version(0, 0, 0, 0);
        var preferSetup = ShouldPreferSetupInstaller();

        foreach (Match m in GitHubAssetHrefRegex().Matches(assetsHtml))
        {
            var href = m.Groups[1].Value;
            var fileName = Uri.UnescapeDataString(Path.GetFileName(href));
            if (string.IsNullOrWhiteSpace(fileName)) continue;

            var ext = Path.GetExtension(fileName);
            int priority = -1;
            if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) priority = preferSetup ? 2 : 3;
            else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && fileName.Contains("setup", StringComparison.OrdinalIgnoreCase)) priority = preferSetup ? 3 : 2;
            else if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) priority = 1;
            if (priority < 0) continue;

            var fileVer = ParseSemVer(fileName);
            var effectiveVer = fileVer > tagVer ? fileVer : tagVer;

            if (priority > bestPriority || (priority == bestPriority && effectiveVer > bestVer))
            {
                bestPriority = priority;
                bestName = fileName;
                bestUrl = $"https://github.com{href}";
                bestVer = effectiveVer;
            }
        }

        if (string.IsNullOrWhiteSpace(bestName) || string.IsNullOrWhiteSpace(bestUrl))
        {
            return null;
        }

        if (bestVer <= currentParsed)
        {
            return null;
        }

        return new UpdateCandidate(bestName, bestVer.ToString(), bestVer, bestUrl);
#endif
    }

    /// <summary>
    /// Literal de PowerShell entre comillas simples: inmune a $, comillas dobles
    /// y demás metacaracteres en rutas de usuario.
    /// </summary>
    private static string PsLiteral(string value) => "'" + value.Replace("'", "''") + "'";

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
        _downloadProgress = new UpdateProgressSnapshot(true, "downloading", 0, 0, 0, 0, candidate.Filename);
        try
        {
            using (var dlClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(10) })
            using (var req = new HttpRequestMessage(HttpMethod.Get, candidate.DownloadUrl))
            {
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-Updater/1.0");
                using var resp = await dlClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                var totalBytes = resp.Content.Headers.ContentLength ?? 0;
                long downloadedBytes = 0;
                long windowBytes = 0;
                double speedBps = 0;
                var sw = Stopwatch.StartNew();
                var lastSampleMs = 0L;

                _downloadProgress = new UpdateProgressSnapshot(true, "downloading", 0, 0, totalBytes, 0, candidate.Filename);

                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var fs = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloadedBytes += read;
                    windowBytes += read;

                    var nowMs = sw.ElapsedMilliseconds;
                    var deltaMs = nowMs - lastSampleMs;
                    if (deltaMs >= 200)
                    {
                        var instantSpeed = windowBytes * 1000.0 / deltaMs;
                        speedBps = speedBps <= 0 ? instantSpeed : (speedBps * 0.65 + instantSpeed * 0.35);
                        windowBytes = 0;
                        lastSampleMs = nowMs;

                        var pct = totalBytes > 0 ? Math.Clamp(downloadedBytes * 100.0 / totalBytes, 0, 100) : 0;
                        _downloadProgress = new UpdateProgressSnapshot(true, "downloading", pct, downloadedBytes, totalBytes, speedBps, candidate.Filename);
                    }
                }

                var finalTotal = totalBytes > 0 ? totalBytes : downloadedBytes;
                _downloadProgress = new UpdateProgressSnapshot(true, "installing", 100, downloadedBytes, finalTotal, 0, candidate.Filename);
            }

#if ANDROID
            _downloadProgress = _downloadProgress with { Downloading = false, Stage = "ready" };
            AndroidApkReadyToInstall?.Invoke(downloadPath);
            return;
#else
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
                Start-Process -FilePath {{PsLiteral(downloadPath)}} -ArgumentList '/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS' -Wait
                if (Test-Path {{PsLiteral(exePath)}}) { Start-Process -FilePath {{PsLiteral(exePath)}} -WorkingDirectory {{PsLiteral(appDir)}} }
                Remove-Item -Path {{PsLiteral(stagingDir)}} -Recurse -Force
                Remove-Item -Path {{PsLiteral(downloadPath)}} -Force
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
                Copy-Item -Path (Join-Path {{PsLiteral(stagingDir)}} '*') -Destination {{PsLiteral(appDir)}} -Recurse -Force
                Start-Process -FilePath {{PsLiteral(exePath)}} -WorkingDirectory {{PsLiteral(appDir)}}
                Remove-Item -Path {{PsLiteral(stagingDir)}} -Recurse -Force
                Remove-Item -Path {{PsLiteral(downloadPath)}} -Force
                Remove-Item -Path $MyInvocation.MyCommand.Path -Force
                """;
        }

        await File.WriteAllTextAsync(scriptPath, script, ct);

        var needsElevation = !isSetupInstaller && !IsDirectoryWritable(appDir);
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = needsElevation,
            CreateNoWindow = !needsElevation
        };
        if (needsElevation)
        {
            psi.Verb = "RunAs";
            psi.WindowStyle = ProcessWindowStyle.Hidden;
        }
        Process.Start(psi);

        _downloadProgress = _downloadProgress with { Downloading = false, Stage = "ready" };
        UpdateReadyToRestart?.Invoke();
#endif
        }
        catch (Exception ex)
        {
            _downloadProgress = _downloadProgress with { Downloading = false, Stage = "error", SpeedBytesPerSecond = 0, Error = ex.Message };
            throw;
        }
    }

    private static string ResolveCurrentVersion()
    {
        try
        {
            var assembly = typeof(AutoUpdateService).Assembly;
            var informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var clean = informational.Split('+')[0].Trim();
                if (!string.IsNullOrWhiteSpace(clean))
                {
                    return clean;
                }
            }

            var version = assembly.GetName().Version;
            if (version is not null)
            {
                return version.Revision > 0
                    ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                    : $"{version.Major}.{version.Minor}.{version.Build}";
            }
        }
        catch
        {
        }

        return "2.6";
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

    private static bool ShouldPreferSetupInstaller()
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (File.Exists(Path.Combine(appDir, "unins000.exe")))
        {
            return true;
        }
        return !IsDirectoryWritable(appDir);
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".animew_write_test_{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Version ParseSemVer(string v)
    {
        var m = SemVerDigitsRegex().Match(v ?? string.Empty);
        if (m.Success && Version.TryParse(m.Groups[1].Value, out var parsed))
        {
            return new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        }
        return new Version(0, 0, 0, 0);
    }

    private sealed record UpdateCandidate(string Filename, string VersionString, Version ParsedVersion, string DownloadUrl);

    [GeneratedRegex(@"github\.com/([a-zA-Z0-9_.\-]+)/([a-zA-Z0-9_.\-]+?)(?:\.git|/|#|\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubRepoRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)+)")]
    private static partial Regex SemVerDigitsRegex();

    [GeneratedRegex(@"href=""(/[^""]+/releases/download/[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubAssetHrefRegex();
}
