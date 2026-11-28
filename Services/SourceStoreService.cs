using System.IO;
using System.Text.Json;
using System.Web;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed class SourceStoreService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly SemaphoreSlim _lock = new(1, 1);
    public string DataDirectory { get; }
    public string CacheDirectory { get; }
    public string DownloadsDirectory { get; }
    private readonly string _configPath;

    public SourceStoreService()
    {
        var baseDir = ResolveWritableDataRoot();
        DataDirectory = baseDir;
        CacheDirectory = Path.Combine(baseDir, "cache");
        DownloadsDirectory = Path.Combine(baseDir, "downloads");
        _configPath = Path.Combine(baseDir, "config.json");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(DownloadsDirectory);
    }

    private static string ResolveWritableDataRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 5 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AnimeW.csproj")))
            {
                return Path.Combine(dir.FullName, "data");
            }
            dir = dir.Parent;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "AnimeW");
    }

    public async Task<AppConfig> GetConfigAsync()
    {
        await _lock.WaitAsync();
        try
        {
            return await LoadInternalAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> SaveLastSourceAsync(string url)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.LastSourceUrl = url.Trim();

            var existing = config.SavedSources.FirstOrDefault(s =>
                string.Equals(s.Url, config.LastSourceUrl, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.LastUsedAt = DateTimeOffset.UtcNow;
            }

            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    public async Task<AppConfig> UpdateEngineSettingsAsync(string torrentProfile, int maxCacheSizeGb)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.TorrentProfile = string.IsNullOrWhiteSpace(torrentProfile) ? "ultra-fast" : torrentProfile.Trim().ToLowerInvariant();
            config.MaxCacheSizeGb = Math.Clamp(maxCacheSizeGb, 1, 100);
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    public async Task<AppConfig> UpdateAutoUpdateSettingsAsync(bool enabled, string? folderUrl)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.AutoUpdateEnabled = enabled;
            if (!string.IsNullOrWhiteSpace(folderUrl))
            {
                config.UpdateFolderUrl = folderUrl.Trim();
            }
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    public async Task<AppConfig> AddOrUpdateSourceAsync(string name, string url)
    {
        await _lock.WaitAsync();
        try
        {
            var cleanUrl = url.Trim();
            var cleanName = string.IsNullOrWhiteSpace(name) ? InferSourceName(cleanUrl) : name.Trim();

            var config = await LoadInternalAsync();
            var existing = config.SavedSources.FirstOrDefault(s =>
                string.Equals(s.Url, cleanUrl, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                existing.Name = cleanName;
                existing.LastUsedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                config.SavedSources.Insert(0, new SavedSource
                {
                    Name = cleanName,
                    Url = cleanUrl,
                    AddedAt = DateTimeOffset.UtcNow,
                    LastUsedAt = DateTimeOffset.UtcNow
                });
            }

            config.LastSourceUrl = cleanUrl;
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    public async Task<AppConfig> RemoveSourceAsync(string id)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.SavedSources.RemoveAll(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    // =========================================================
    // CONTINUAR VIENDO (Inspirado en Stremio ContinueWatching)
    // =========================================================
    public async Task UpsertWatchProgressAsync(WatchHistoryItem entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Key) || entry.PositionMs < 3000)
        {
            return;
        }

        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.ContinueWatching.RemoveAll(x => string.Equals(x.Key, entry.Key, StringComparison.OrdinalIgnoreCase));

            // Si el usuario ya vio mÃ¡s del 94% del capÃ­tulo, se da por completado (como hace Stremio)
            if (entry.DurationMs <= 0 || entry.ProgressPercent < 94.0)
            {
                entry.UpdatedAt = DateTimeOffset.UtcNow;
                config.ContinueWatching.Insert(0, entry);
                if (config.ContinueWatching.Count > 20)
                {
                    config.ContinueWatching.RemoveRange(20, config.ContinueWatching.Count - 20);
                }
            }

            await SaveInternalAsync(config);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> RemoveWatchHistoryAsync(string key)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.ContinueWatching.RemoveAll(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }


    // =========================================================
    // MI BIBLIOTECA (Inspirado en Stremio Library)
    // =========================================================
    public async Task<AppConfig> ToggleLibraryAnimeAsync(LibraryAnimeItem anime)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var idx = config.Library.FindIndex(x =>
                string.Equals(x.AnimeTitle, anime.AnimeTitle, StringComparison.OrdinalIgnoreCase));

            if (idx >= 0)
            {
                config.Library.RemoveAt(idx);
            }
            else
            {
                anime.AddedAt = DateTimeOffset.UtcNow;
                config.Library.Insert(0, anime);
            }

            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> MarkWelcomeSeenAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.HasSeenWelcome = true;
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    // =========================================================
    // GESTIÃ“N AUTOMÃTICA DE CACHÃ‰ EN DISCO (Estilo stremio-cache)
    // =========================================================
    public void EnforceCacheQuotaInBackground(string? excludeSessionId = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = await GetConfigAsync();
                long maxBytes = Math.Max(1L, cfg.MaxCacheSizeGb) * 1024L * 1024L * 1024L;

                var streamsDir = Path.Combine(CacheDirectory, "streams");
                Directory.CreateDirectory(streamsDir);
                var root = new DirectoryInfo(streamsDir);
                if (!root.Exists) return;

                var sessionDirs = root.GetDirectories()
                    .Where(d => !string.Equals(d.Name, excludeSessionId, StringComparison.OrdinalIgnoreCase))
                    .Select(d => new
                    {
                        Dir = d,
                        LastWrite = d.LastWriteTimeUtc,
                        Bytes = SafeDirSize(d)
                    })
                    .OrderByDescending(x => x.LastWrite)
                    .ToList();

                long accumulated = 0;
                foreach (var folder in sessionDirs)
                {
                    accumulated += folder.Bytes;
                    if (accumulated > maxBytes)
                    {
                        try
                        {
                            folder.Dir.Delete(recursive: true);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        });
    }

    private static long SafeDirSize(DirectoryInfo dir)
    {
        try
        {
            return dir.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    private async Task<AppConfig> LoadInternalAsync()
    {
        if (!File.Exists(_configPath))
        {
            var initial = new AppConfig();
            await SaveInternalAsync(initial);
            return initial;
        }

        try
        {
            await using var fs = File.OpenRead(_configPath);
            var cfg = await JsonSerializer.DeserializeAsync<AppConfig>(fs, JsonOptions);
            return cfg ?? new AppConfig();
        }
        catch
        {
            return new AppConfig();
        }
    }

    private async Task SaveInternalAsync(AppConfig config)
    {
        await using var fs = File.Create(_configPath);
        await JsonSerializer.SerializeAsync(fs, config, JsonOptions);
    }

    private static string InferSourceName(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var q = HttpUtility.ParseQueryString(uri.Query);
            var search = q["q"] ?? q["search"] ?? q["query"];
            return string.IsNullOrWhiteSpace(search)
                ? uri.Host
                : $"{uri.Host} ({search})";
        }
        return "Fuente personalizada";
    }
}
