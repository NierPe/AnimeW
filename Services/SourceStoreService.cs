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
    private string _defaultDownloadsDir;
    public string DataDirectory { get; }
    public string CacheDirectory { get; }
    public string DownloadsDirectory { get; private set; }
    private readonly string _configPath;

    /// <summary>
    /// Hook de plataforma para elegir la carpeta pública de descargas.
    /// Android lo conecta a Download/AnimeW (o al almacenamiento propio si no
    /// tiene permiso de "Todos los archivos").
    /// </summary>
    public static Func<string?>? PlatformDownloadsDirectoryProvider { get; set; }

    public SourceStoreService()
    {
        var baseDir = ResolveWritableDataRoot();
        DataDirectory = baseDir;
        CacheDirectory = Path.Combine(baseDir, "cache");
        _defaultDownloadsDir = ResolveDefaultDownloadsDirectory(baseDir);
        DownloadsDirectory = _defaultDownloadsDir;
        _configPath = Path.Combine(baseDir, "config.json");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
        try
        {
            Directory.CreateDirectory(DownloadsDirectory);
        }
        catch
        {
            _defaultDownloadsDir = Path.Combine(baseDir, "downloads", "AnimeW");
            DownloadsDirectory = _defaultDownloadsDir;
            Directory.CreateDirectory(DownloadsDirectory);
        }
    }

    private static string ResolveDefaultDownloadsDirectory(string dataRoot)
    {
        // Override para tests / portables.
        var overrideDir = Environment.GetEnvironmentVariable("ANIMEW_DOWNLOADS_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return overrideDir;
        }

        var platform = PlatformDownloadsDirectoryProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(platform))
        {
            return platform;
        }

        return Path.Combine(ResolveUserDownloadsRoot() ?? Path.Combine(dataRoot, "downloads"), "AnimeW");
    }

    /// <summary>
    /// Ruta de descargas que usa la app cuando no hay acceso a la carpeta pública.
    /// Android la consulta para mover los capítulos ya bajados al conceder el permiso.
    /// </summary>
    public string ResolvePrivateDownloadsDirectory()
        => Path.Combine(ResolveUserDownloadsRoot() ?? Path.Combine(DataDirectory, "downloads"), "AnimeW");

    private static string? ResolveUserDownloadsRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // Respeta la carpeta Descargas real (puede estar redirigida o en otro idioma).
                var raw = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                    "{374DE290-123F-4565-9164-39C4925E467B}",
                    null) as string;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var expanded = Environment.ExpandEnvironmentVariables(raw);
                    if (!string.IsNullOrWhiteSpace(expanded))
                    {
                        return expanded;
                    }
                }
            }
            catch
            {
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Downloads");
    }

    /// <summary>
    /// Recalcula la carpeta por defecto (por ejemplo cuando Android concede el
    /// permiso de almacenamiento público). No toca una carpeta personalizada.
    /// </summary>
    public async Task RefreshDefaultDownloadsDirectoryAsync()
    {
        var resolved = ResolveDefaultDownloadsDirectory(DataDirectory);
        if (string.Equals(resolved, _defaultDownloadsDir, StringComparison.Ordinal))
        {
            return;
        }

        _defaultDownloadsDir = resolved;
        var config = await GetConfigAsync();
        if (string.IsNullOrWhiteSpace(config.CustomDownloadsDir))
        {
            try
            {
                Directory.CreateDirectory(_defaultDownloadsDir);
                DownloadsDirectory = _defaultDownloadsDir;
            }
            catch
            {
            }
        }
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


    public async Task<AppConfig> UpdateDownloadsDirectoryAsync(string? directory)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var trimmed = directory?.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                config.CustomDownloadsDir = null;
                DownloadsDirectory = _defaultDownloadsDir;
            }
            else
            {
                Directory.CreateDirectory(trimmed);
                config.CustomDownloadsDir = trimmed;
                DownloadsDirectory = trimmed;
            }
            Directory.CreateDirectory(DownloadsDirectory);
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
            var cleanUrl = TelegramService.IsTelegramSource(url)
                ? TelegramService.NormalizeSourceUrl(url)
                : url.Trim();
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


    public async Task<AppConfig> UpdateTelegramConfigAsync(int apiId, string apiHash, string phone)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.TelegramApiId = apiId;
            config.TelegramApiHash = apiHash;
            config.TelegramPhone = phone;
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SetAutoSkipIntroOutroAsync(bool enabled)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.AutoSkipIntroOutro = enabled;
            await SaveInternalAsync(config);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SetAnime4KEnabledAsync(bool enabled)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.Anime4KEnabled = enabled;
            await SaveInternalAsync(config);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveSeriesTrackPreferenceAsync(string animeTitle, string? audioTrackName, string? subtitleTrackName)
    {
        if (string.IsNullOrWhiteSpace(animeTitle)) return;
        var key = AnimeArtworkService.ExtractCleanAnimeTitle(animeTitle).Trim();
        if (string.IsNullOrWhiteSpace(key)) key = animeTitle.Trim();

        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.SeriesTrackPreferences ??= new Dictionary<string, SeriesTrackPreference>(StringComparer.OrdinalIgnoreCase);
            if (!config.SeriesTrackPreferences.TryGetValue(key, out var pref))
            {
                pref = new SeriesTrackPreference();
                config.SeriesTrackPreferences[key] = pref;
            }
            if (audioTrackName is not null) pref.AudioTrackName = audioTrackName;
            if (subtitleTrackName is not null) pref.SubtitleTrackName = subtitleTrackName;
            await SaveInternalAsync(config);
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

            if (entry.DurationMs > 0 && entry.ProgressPercent >= 88.0 && !string.IsNullOrWhiteSpace(entry.AnimeTitle))
            {
                config.CompletedEpisodes ??= [];
                var watchedKey = BuildWatchedEpisodeKey(entry.AnimeTitle, entry.EpisodeTag ?? entry.Title);
                if (!config.CompletedEpisodes.Any(k => string.Equals(k, watchedKey, StringComparison.OrdinalIgnoreCase)))
                {
                    config.CompletedEpisodes.Add(watchedKey);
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
    public static string BuildWatchedEpisodeKey(string animeTitle, string episodeTag)
    {
        var a = (animeTitle ?? string.Empty).Trim().ToLowerInvariant();
        var e = (episodeTag ?? string.Empty).Trim().ToLowerInvariant();
        return $"{a}::{e}";
    }

    public async Task<AppConfig> ToggleWatchedEpisodeAsync(string animeTitle, string episodeTag)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.CompletedEpisodes ??= [];
            var key = BuildWatchedEpisodeKey(animeTitle, episodeTag);
            var existingIdx = config.CompletedEpisodes.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
                config.CompletedEpisodes.RemoveAt(existingIdx);
            else
                config.CompletedEpisodes.Add(key);

            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> UpdateLibraryStatusAsync(string animeTitle, string status)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var item = config.Library.FirstOrDefault(x => string.Equals(x.AnimeTitle, animeTitle, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                item.Status = status switch
                {
                    "plan" or "completed" or "favorite" or "watching" => status,
                    _ => "watching"
                };
                await SaveInternalAsync(config);
            }
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SavePlayerVolumeAndSpeedAsync(int? volume, double? speed)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            if (volume.HasValue)
                config.PreferredVolume = Math.Clamp(volume.Value, 0, 100);
            if (speed.HasValue)
                config.PreferredPlaybackSpeed = Math.Clamp(speed.Value, 0.5, 3.0);
            await SaveInternalAsync(config);
        }
        finally
        {
            _lock.Release();
        }
    }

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

    public async Task<AppConfig> ImportConfigAsync(AppConfig imported)
    {
        await _lock.WaitAsync();
        try
        {
            imported.SavedSources ??= [];
            imported.ContinueWatching ??= [];
            imported.CompletedEpisodes ??= [];
            imported.Library ??= [];
            imported.SeriesTrackPreferences ??= [];
            imported.TorrentProfile = string.IsNullOrWhiteSpace(imported.TorrentProfile) ? "balanced" : imported.TorrentProfile;
            imported.MaxCacheSizeGb = Math.Clamp(imported.MaxCacheSizeGb <= 0 ? 6 : imported.MaxCacheSizeGb, 1, 100);
            await SaveInternalAsync(imported);
            return imported;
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

                var cacheRoots = new[]
                {
                    Path.Combine(CacheDirectory, "streams"),
                    Path.Combine(CacheDirectory, "hls")
                };

                var sessionDirs = cacheRoots
                    .Where(Directory.Exists)
                    .SelectMany(root => new DirectoryInfo(root).GetDirectories())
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

    private static AppConfig CreateDefaultConfig()
    {
        const string defaultUrl = "https://animeav1.com/";
        return new AppConfig
        {
            LastSourceUrl = defaultUrl,
            HasSeenWelcome = true,
            SavedSources =
            [
                new SavedSource
                {
                    Name = "AnimeAV1",
                    Url = defaultUrl,
                    AddedAt = DateTimeOffset.UtcNow,
                    LastUsedAt = DateTimeOffset.UtcNow
                }
            ]
        };
    }

    private async Task<AppConfig> LoadInternalAsync()
    {
        if (!File.Exists(_configPath))
        {
            var initial = CreateDefaultConfig();
            await SaveInternalAsync(initial);
            return initial;
        }

        try
        {
            await using var fs = File.OpenRead(_configPath);
            var cfg = await JsonSerializer.DeserializeAsync<AppConfig>(fs, JsonOptions) ?? CreateDefaultConfig();
            if (cfg.SavedSources.Count == 0 &&
                string.IsNullOrWhiteSpace(cfg.LastSourceUrl))
            {
                const string defaultUrl = "https://animeav1.com/";
                cfg.LastSourceUrl = defaultUrl;
                cfg.HasSeenWelcome = true;
                cfg.SavedSources.Add(new SavedSource
                {
                    Name = "AnimeAV1",
                    Url = defaultUrl,
                    AddedAt = DateTimeOffset.UtcNow,
                    LastUsedAt = DateTimeOffset.UtcNow
                });
                await SaveInternalAsync(cfg);
            }
            ApplyEffectiveDownloadsDir(cfg);
            return cfg;
        }
        catch
        {
            // El config principal está corrupto o truncado: intentar el backup antes de resetear todo.
            var backupPath = _configPath + ".bak";
            if (File.Exists(backupPath))
            {
                try
                {
                    await using var backupFs = File.OpenRead(backupPath);
                    var backupCfg = await JsonSerializer.DeserializeAsync<AppConfig>(backupFs, JsonOptions);
                    if (backupCfg is not null)
                    {
                        backupCfg.SavedSources ??= [];
                        backupCfg.ContinueWatching ??= [];
                        backupCfg.CompletedEpisodes ??= [];
                        backupCfg.Library ??= [];
                        backupCfg.SeriesTrackPreferences ??= [];
                        ApplyEffectiveDownloadsDir(backupCfg);
                        return backupCfg;
                    }
                }
                catch
                {
                }
            }

            return CreateDefaultConfig();
        }
    }

    private void ApplyEffectiveDownloadsDir(AppConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.CustomDownloadsDir))
        {
            try
            {
                Directory.CreateDirectory(cfg.CustomDownloadsDir);
                DownloadsDirectory = cfg.CustomDownloadsDir;
                return;
            }
            catch
            {
            }
        }
        DownloadsDirectory = _defaultDownloadsDir;
    }

    public async Task<AppConfig> CreatePlaylistAsync(string name, string? description = null)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var trimmed = (name ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                config.Playlists.Add(new CustomPlaylist
                {
                    Name = trimmed,
                    Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
                });
                await SaveInternalAsync(config);
            }
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> DeletePlaylistAsync(string playlistId)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.Playlists.RemoveAll(p => string.Equals(p.Id, playlistId, StringComparison.OrdinalIgnoreCase));
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> AddToPlaylistAsync(string playlistId, LibraryAnimeItem item)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var pl = config.Playlists.FirstOrDefault(p => string.Equals(p.Id, playlistId, StringComparison.OrdinalIgnoreCase));
            if (pl is not null && !string.IsNullOrWhiteSpace(item.AnimeTitle))
            {
                if (!pl.Items.Any(i => string.Equals(i.AnimeTitle, item.AnimeTitle, StringComparison.OrdinalIgnoreCase)))
                {
                    item.AddedAt = DateTimeOffset.UtcNow;
                    pl.Items.Insert(0, item);
                    await SaveInternalAsync(config);
                }
            }
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> RemoveFromPlaylistAsync(string playlistId, string animeTitle)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var pl = config.Playlists.FirstOrDefault(p => string.Equals(p.Id, playlistId, StringComparison.OrdinalIgnoreCase));
            if (pl is not null)
            {
                pl.Items.RemoveAll(i => string.Equals(i.AnimeTitle, animeTitle, StringComparison.OrdinalIgnoreCase));
                await SaveInternalAsync(config);
            }
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> UpdateCacheCleanupSettingsAsync(int autoCleanWatchedDays)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.AutoCleanWatchedDays = Math.Clamp(autoCleanWatchedDays, 0, 365);
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> ToggleProtectOfflineFileAsync(string fileName)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            var safe = Path.GetFileName(fileName ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(safe))
            {
                var idx = config.ProtectedOfflineFiles.FindIndex(f => string.Equals(f, safe, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    config.ProtectedOfflineFiles.RemoveAt(idx);
                }
                else
                {
                    config.ProtectedOfflineFiles.Add(safe);
                }
                await SaveInternalAsync(config);
            }
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> RunAutoCleanWatchedOfflineAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            if (config.AutoCleanWatchedDays <= 0 || !Directory.Exists(DownloadsDirectory))
            {
                return 0;
            }

            var cutoff = DateTimeOffset.UtcNow.AddDays(-config.AutoCleanWatchedDays);
            var protectedSet = new HashSet<string>(config.ProtectedOfflineFiles, StringComparer.OrdinalIgnoreCase);
            var completedKeys = new HashSet<string>(config.CompletedEpisodes, StringComparer.OrdinalIgnoreCase);
            var deletedCount = 0;

            foreach (var filePath in Directory.GetFiles(DownloadsDirectory))
            {
                var fileName = Path.GetFileName(filePath);
                if (protectedSet.Contains(fileName))
                {
                    continue;
                }

                var lastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);
                if (lastWrite > cutoff)
                {
                    continue;
                }

                var baseName = Path.GetFileNameWithoutExtension(fileName);
                var isWatched = completedKeys.Any(k => FileMatchesWatchedKey(baseName, k));

                if (isWatched)
                {
                    try
                    {
                        File.Delete(filePath);
                        deletedCount++;
                    }
                    catch
                    {
                    }
                }
            }

            return deletedCount;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static bool FileMatchesWatchedKey(string baseName, string key)
    {
        var sep = key.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0 || sep + 2 >= key.Length)
        {
            return false;
        }

        var animePart = key[..sep];
        var episodePart = key[(sep + 2)..];
        var normalizedName = NormalizeMatchText(baseName);
        if (normalizedName.Length == 0)
        {
            return false;
        }

        var animeTokens = NormalizeMatchText(animePart)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3)
            .Distinct()
            .ToList();
        if (animeTokens.Count > 0)
        {
            var hits = animeTokens.Count(t => normalizedName.Contains(t, StringComparison.Ordinal));
            if (hits * 2 < animeTokens.Count)
            {
                return false;
            }
        }

        var episodeNumber = ExtractFirstNumber(episodePart);
        if (episodeNumber.HasValue)
        {
            return ContainsStandaloneNumber(baseName, episodeNumber.Value.ToString())
                || ContainsStandaloneNumber(baseName, episodeNumber.Value.ToString("00"))
                || ContainsStandaloneNumber(baseName, episodeNumber.Value.ToString("000"));
        }

        var episodeTokens = NormalizeMatchText(episodePart)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3)
            .Distinct()
            .ToList();
        return episodeTokens.Count > 0 && episodeTokens.All(t => normalizedName.Contains(t, StringComparison.Ordinal));
    }

    private static string NormalizeMatchText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(value.Length);
        var lastWasSpace = true;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static int? ExtractFirstNumber(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var digits = new System.Text.StringBuilder();
        foreach (var ch in value)
        {
            if (char.IsDigit(ch))
            {
                digits.Append(ch);
            }
            else if (digits.Length > 0)
            {
                break;
            }
        }

        return digits.Length > 0 && int.TryParse(digits.ToString(), out var number) ? number : null;
    }

    private static bool ContainsStandaloneNumber(string text, string number)
    {
        var index = 0;
        while (index < text.Length)
        {
            index = text.IndexOf(number, index, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            var beforeOk = index == 0 || !char.IsDigit(text[index - 1]);
            var afterIndex = index + number.Length;
            var afterOk = afterIndex >= text.Length || !char.IsDigit(text[afterIndex]);
            if (beforeOk && afterOk)
            {
                return true;
            }
            index += number.Length;
        }
        return false;
    }

    public async Task<AppConfig> UpdatePlayerEnhancementsAsync(UpdatePlayerEnhancementsRequest req)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.Anime4KEnabled = req.Anime4KEnabled;
            config.AudioNormalizerEnabled = req.AudioNormalizerEnabled;
            config.NightModeAudioEnabled = req.NightModeAudioEnabled;
            config.AmbilightEnabled = req.AmbilightEnabled;
            config.PreloadNextEpisodeEnabled = req.PreloadNextEpisodeEnabled;
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppConfig> UpdateTelegramBackupSettingsAsync(bool autoEnabled, DateTimeOffset? lastBackupAt = null)
    {
        await _lock.WaitAsync();
        try
        {
            var config = await LoadInternalAsync();
            config.AutoTelegramBackupEnabled = autoEnabled;
            if (lastBackupAt.HasValue)
            {
                config.LastTelegramBackupAt = lastBackupAt.Value;
            }
            await SaveInternalAsync(config);
            return config;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SaveInternalAsync(AppConfig config)
    {
        var dir = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _configPath + ".tmp";
        var backupPath = _configPath + ".bak";

        // Escribir primero a un temporal: si el proceso muere a mitad de serialización,
        // el config.json anterior queda intacto.
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
        {
            await JsonSerializer.SerializeAsync(fs, config, JsonOptions);
            await fs.FlushAsync();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(_configPath))
        {
            try
            {
                File.Replace(tempPath, _configPath, backupPath, ignoreMetadataErrors: true);
                return;
            }
            catch
            {
                // File.Replace no está disponible en todos los filesystems (p. ej. algunos montajes Android).
            }

            try
            {
                File.Copy(_configPath, backupPath, overwrite: true);
            }
            catch
            {
            }
        }

        File.Move(tempPath, _configPath, overwrite: true);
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
