using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using AnimeW.Models;
using AnimeW.Services;
#if !ANDROID
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
#endif

namespace AnimeW.Server;

public sealed partial class LocalApiServer : IAsyncDisposable
{
#if !ANDROID
    private WebApplication? _app;
    public WatchPartyHub WatchParty { get; } = new();
#endif
    public SourceStoreService Store { get; }
    public FeedDiscoveryService Discovery { get; }
    public AnimeArtworkService Artwork { get; }
    public TorrentStreamService Streamer { get; }
    public FfmpegService Ffmpeg { get; }
    public Aria2Service Aria { get; }
    public AutoUpdateService Updater { get; }
    public TelegramService Telegram { get; }
    public ModularScraperService ModularScrapers { get; }
    public Func<string?, Task<string?>>? PickDownloadsDirectoryAsync { get; set; }
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _imageProxyGate = new(6, 6);
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> _imageMemCache = new(StringComparer.Ordinal);

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public LocalApiServer()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(22)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AnimeW-StreamPlayer/1.2");

        Store = new SourceStoreService();
        Telegram = new TelegramService(Store);
        ModularScrapers = new ModularScraperService(Store, _http, new AnimeFlvService(_http));
        Discovery = new FeedDiscoveryService(_http, Telegram, ModularScrapers);
        Artwork = new AnimeArtworkService(Store, _http);
        Streamer = new TorrentStreamService(Store, _http, ModularScrapers);
        Ffmpeg = new FfmpegService(Store);
        Aria = new Aria2Service(Store);
        Updater = new AutoUpdateService(Store, _http);
    }

#if !ANDROID
    public async Task StartAsync(CancellationToken ct = default)
    {
        var wwwrootPath = ResolveWwwRootPath();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = []
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Any, 0);
        });

        var app = builder.Build();

        var fileProvider = new PhysicalFileProvider(wwwrootPath);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers.CacheControl = "no-store";
            }
        });

        app.UseWebSockets();
        MapApiRoutes(app);

        await app.StartAsync(ct);
        _app = app;
        _ = Task.Run(() => Store.RunAutoCleanWatchedOfflineAsync());

        var server = app.Services.GetRequiredService<IServer>();
        var addressFeature = server.Features.Get<IServerAddressesFeature>();
        var boundAddress = addressFeature?.Addresses.FirstOrDefault()
                           ?? throw new InvalidOperationException("No se pudo obtener el puerto local de Kestrel.");

        var normalizedBound = boundAddress.Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1");
        Port = new Uri(normalizedBound).Port;
        Streamer.SetServerPort(Port);
        Telegram.SetServerPort(Port);

        // Precalentar motor DHT y sockets P2P en segundo plano desde el arranque
        Streamer.WarmUpEngineInBackground();
    }

    private void MapApiRoutes(WebApplication app)
    {
        app.MapGet("/api/config", async () =>
        {
            var cfg = await Store.GetConfigAsync();
            return Results.Json(cfg);
        });

        app.MapGet("/api/config/export", async () =>
        {
            var cfg = await Store.GetConfigAsync();
            return Results.Json(cfg);
        });

        app.MapPost("/api/config/import", async (AppConfig imported) =>
        {
            var cfg = await Store.ImportConfigAsync(imported);
            return Results.Json(cfg);
        });

        app.MapPost("/api/config/enhancements", async (UpdatePlayerEnhancementsRequest req) =>
        {
            var cfg = await Store.UpdatePlayerEnhancementsAsync(req);
            return Results.Json(cfg);
        });

        app.MapPost("/api/cache/cleanup", async (UpdateCacheCleanupRequest req) =>
        {
            var cfg = await Store.UpdateCacheCleanupSettingsAsync(req.AutoCleanWatchedDays);
            return Results.Json(cfg);
        });

        app.MapPost("/api/cache/cleanup/run", async () =>
        {
            var deleted = await Store.RunAutoCleanWatchedOfflineAsync();
            return Results.Json(new { deleted });
        });

        app.MapPost("/api/downloads/protect", async (ToggleProtectOfflineRequest req) =>
        {
            var cfg = await Store.ToggleProtectOfflineFileAsync(req.FileName);
            return Results.Json(cfg);
        });

        // Modular Scrapers
        app.MapGet("/api/scrapers", () =>
        {
            return Results.Json(new
            {
                directory = ModularScrapers.ScrapersDirectory,
                scrapers = ModularScrapers.ListScrapers()
            });
        });

        app.MapPost("/api/scrapers", async (ModularScraperDefinition def) =>
        {
            if (string.IsNullOrWhiteSpace(def.Name) || string.IsNullOrWhiteSpace(def.ItemRegex))
                return Results.BadRequest(new { error = "Nombre e ItemRegex son obligatorios." });
            var saved = await ModularScrapers.SaveScraperAsync(def);
            return Results.Json(saved);
        });

        app.MapPost("/api/scrapers/reload", () =>
        {
            var list = ModularScrapers.Reload();
            return Results.Json(new { count = list.Count, scrapers = list });
        });

        app.MapDelete("/api/scrapers/{id}", (string id) =>
        {
            var ok = ModularScrapers.DeleteScraper(id);
            return ok ? Results.Json(new { ok = true }) : Results.NotFound();
        });

        // Custom Playlists
        app.MapPost("/api/playlists", async (CreatePlaylistRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "El nombre de la lista es obligatorio." });
            var cfg = await Store.CreatePlaylistAsync(req.Name, req.Description);
            return Results.Json(cfg);
        });

        app.MapDelete("/api/playlists/{id}", async (string id) =>
        {
            var cfg = await Store.DeletePlaylistAsync(id);
            return Results.Json(cfg);
        });

        app.MapPost("/api/playlists/items", async (PlaylistItemRequest req) =>
        {
            var cfg = await Store.AddToPlaylistAsync(req.PlaylistId, req.Item);
            return Results.Json(cfg);
        });

        app.MapDelete("/api/playlists/{id}/items", async (string id, string? animeTitle) =>
        {
            var cfg = await Store.RemoveFromPlaylistAsync(id, animeTitle ?? string.Empty);
            return Results.Json(cfg);
        });

        // Alphabetical Catalog (from ALL configured sources + library)
        app.MapGet("/api/catalog/alphabetical", async (string? letter, string? q, string? sourceUrl, CancellationToken ct) =>
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var sourceUrls = new List<string>();
                if (!string.IsNullOrWhiteSpace(sourceUrl))
                {
                    sourceUrls.Add(sourceUrl.Trim());
                }
                else
                {
                    foreach (var s in cfg.SavedSources)
                    {
                        if (!string.IsNullOrWhiteSpace(s.Url) &&
                            !s.Url.Contains("tiohentai", StringComparison.OrdinalIgnoreCase) &&
                            !sourceUrls.Contains(s.Url.Trim(), StringComparer.OrdinalIgnoreCase))
                        {
                            sourceUrls.Add(s.Url.Trim());
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(cfg.LastSourceUrl) &&
                        !cfg.LastSourceUrl.Contains("tiohentai", StringComparison.OrdinalIgnoreCase) &&
                        !sourceUrls.Contains(cfg.LastSourceUrl.Trim(), StringComparer.OrdinalIgnoreCase))
                    {
                        sourceUrls.Add(cfg.LastSourceUrl.Trim());
                    }
                }

                var fetchTasks = new List<Task<CatalogResponse?>>();
                foreach (var src in sourceUrls)
                {
                    var pages = string.IsNullOrWhiteSpace(q) ? new[] { 1, 2 } : new[] { 1 };
                    foreach (var p in pages)
                    {
                        fetchTasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                return await Discovery.FetchCatalogAsync(src, q, false, "title", null, p, ct);
                            }
                            catch
                            {
                                return null;
                            }
                        }, ct));
                    }
                }

                var responses = await Task.WhenAll(fetchTasks);
                var items = new List<CatalogItem>();
                foreach (var resp in responses)
                {
                    if (resp?.Items is { Count: > 0 })
                    {
                        items.AddRange(resp.Items);
                    }
                }

                // Merge with library items so saved anime are always browsable alphabetically too
                foreach (var lib in cfg.Library)
                {
                    if (!items.Any(i => string.Equals(i.AnimeTitle, lib.AnimeTitle, StringComparison.OrdinalIgnoreCase)))
                    {
                        items.Add(new CatalogItem
                        {
                            Title = lib.AnimeTitle,
                            AnimeTitle = lib.AnimeTitle,
                            CoverImageUrl = lib.CoverImageUrl,
                            BannerImageUrl = lib.BannerImageUrl,
                            AccentColor = lib.AccentColor,
                            AverageScore = lib.AverageScore,
                            Year = lib.Year,
                            Genres = lib.Genres,
                            Synopsis = lib.Synopsis,
                            ReleaseGroup = "Biblioteca"
                        });
                    }
                }

                var deduped = items
                    .GroupBy(i => (string.IsNullOrWhiteSpace(i.AnimeTitle) ? i.Title : i.AnimeTitle).Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(x => !string.IsNullOrWhiteSpace(x.Synopsis))
                                  .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.CoverImageUrl))
                                  .First())
                    .Where(i =>
                    {
                        var name = (string.IsNullOrWhiteSpace(i.AnimeTitle) ? i.Title : i.AnimeTitle).Trim();
                        if (!string.IsNullOrWhiteSpace(q) && !name.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))
                            return false;
                        if (string.IsNullOrWhiteSpace(letter) || string.Equals(letter, "ALL", StringComparison.OrdinalIgnoreCase))
                            return true;
                        var first = char.ToUpperInvariant(name.FirstOrDefault());
                        if (string.Equals(letter, "#", StringComparison.OrdinalIgnoreCase))
                            return !char.IsLetter(first);
                        return first == char.ToUpperInvariant(letter.Trim()[0]);
                    })
                    .OrderBy(i => (string.IsNullOrWhiteSpace(i.AnimeTitle) ? i.Title : i.AnimeTitle).Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                try
                {
                    using var artCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    artCts.CancelAfter(TimeSpan.FromSeconds(6));
                    await Artwork.EnrichCatalogItemsAsync(deduped.Take(60).ToList(), artCts.Token);
                }
                catch
                {
                }

                return Results.Json(new { items = deduped, total = deduped.Count, sourcesCount = sourceUrls.Count });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // Video Storyboard (Seek Preview)
        app.MapGet("/api/video/storyboard", async (string? file, CancellationToken ct) =>
        {
            string? targetPath = null;
            if (!string.IsNullOrWhiteSpace(file))
            {
                var safeName = Path.GetFileName(file);
                var candidate = Path.Combine(Store.DownloadsDirectory, safeName);
                if (File.Exists(candidate)) targetPath = candidate;
            }
            else if (!string.IsNullOrWhiteSpace(Streamer.ActiveFileFullPath) && File.Exists(Streamer.ActiveFileFullPath))
            {
                targetPath = Streamer.ActiveFileFullPath;
            }

            if (string.IsNullOrWhiteSpace(targetPath))
                return Results.NotFound(new { error = "No hay archivo local disponible para generar miniaturas." });

            var sb = await Ffmpeg.GenerateStoryboardAsync(targetPath, ct);
            return sb is null ? Results.NotFound(new { error = "No se pudo generar el storyboard." }) : Results.Json(sb);
        });

        app.MapGet("/api/video/storyboard-image", (string id) =>
        {
            var path = Ffmpeg.GetStoryboardImagePath(id);
            return path is null ? Results.NotFound() : Results.File(path, "image/jpeg");
        });

        // Telegram Saved Messages Backup
        app.MapPost("/api/telegram/backup", async (CancellationToken ct) =>
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var json = System.Text.Json.JsonSerializer.Serialize(cfg, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
                });
                var ok = await Telegram.UploadBackupToSavedMessagesAsync(json, ct);
                if (!ok) return Results.BadRequest(new { error = "Telegram no está conectado." });
                var updated = await Store.UpdateTelegramBackupSettingsAsync(cfg.AutoTelegramBackupEnabled, DateTimeOffset.UtcNow);
                return Results.Json(new { ok = true, lastBackupAt = updated.LastTelegramBackupAt });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/telegram/restore", async (CancellationToken ct) =>
        {
            try
            {
                var json = await Telegram.DownloadLatestBackupFromSavedMessagesAsync(ct);
                if (string.IsNullOrWhiteSpace(json))
                    return Results.NotFound(new { error = "No se encontró ningún respaldo 'animew-backup.json' en Mensajes Guardados." });

                var imported = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json, new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (imported is null)
                    return Results.BadRequest(new { error = "El respaldo descargado no es válido." });

                var cfg = await Store.ImportConfigAsync(imported);
                return Results.Json(new { ok = true, config = cfg });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/telegram/backup-settings", async (UpdateTelegramBackupSettingsRequest req) =>
        {
            var cfg = await Store.UpdateTelegramBackupSettingsAsync(req.AutoTelegramBackupEnabled);
            return Results.Json(cfg);
        });

        // Watch Party WebSocket
        app.Map("/ws/watchparty", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var room = ctx.Request.Query["room"].FirstOrDefault();
            var name = ctx.Request.Query["name"].FirstOrDefault();
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await WatchParty.HandleSocketAsync(ws, room, name, ct);
        });

        app.MapPost("/api/config/sources", async (AddSourceRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Url))
                return Results.BadRequest(new { error = "La URL es obligatoria." });

            var cfg = await Store.AddOrUpdateSourceAsync(req.Name, req.Url);
            return Results.Json(cfg);
        });

        app.MapDelete("/api/config/sources/{id}", async (string id) =>
        {
            var cfg = await Store.RemoveSourceAsync(id);
            return Results.Json(cfg);
        });

        app.MapPost("/api/config/engine", async (UpdateEngineSettingsRequest req) =>
        {
            var cfg = await Store.UpdateEngineSettingsAsync(req.TorrentProfile, req.MaxCacheSizeGb);
            Store.EnforceCacheQuotaInBackground();
            return Results.Json(cfg);
        });

        app.MapGet("/api/app/info", () => Results.Json(new { version = AutoUpdateService.CurrentVersion }));

        app.MapPost("/api/config/updater", async (UpdateAutoUpdaterSettingsRequest req) =>
        {
            var cfg = await Store.UpdateAutoUpdateSettingsAsync(req.AutoUpdateEnabled, req.UpdateFolderUrl);
            return Results.Json(cfg);
        });

        app.MapPost("/api/config/welcome-seen", async () =>
        {
            var cfg = await Store.MarkWelcomeSeenAsync();
            return Results.Json(cfg);
        });

        app.MapGet("/api/update/pending", () =>
        {
            return Results.Json(Updater.PendingUpdateResult
                ?? new UpdateCheckResult(false, AutoUpdateService.CurrentVersion, null, string.Empty));
        });

        app.MapPost("/api/update/check", async (CancellationToken ct) =>
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? AutoUpdateService.DefaultGitHubRepoUrl
                    : cfg.UpdateFolderUrl;
                var result = await Updater.CheckForUpdateAsync(url, ct);
                return Results.Json(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/update/install", async (CancellationToken ct) =>
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? AutoUpdateService.DefaultGitHubRepoUrl
                    : cfg.UpdateFolderUrl;
                var result = await Updater.ApplyPendingUpdateAsync(url, ct);
                return Results.Json(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/config/downloads-dir", async (UpdateDownloadsDirRequest req) =>
        {
            try
            {
                var cfg = await Store.UpdateDownloadsDirectoryAsync(req.Directory);
                return Results.Json(new { config = cfg, effectiveDir = Store.DownloadsDirectory });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/config/downloads-dir/pick", async () =>
        {
            string? selected = null;
            if (PickDownloadsDirectoryAsync is not null)
            {
                var initial = Directory.Exists(Store.DownloadsDirectory) ? Store.DownloadsDirectory : Store.DataDirectory;
                selected = await PickDownloadsDirectoryAsync(initial);
            }
            return Results.Json(new { cancelled = string.IsNullOrWhiteSpace(selected), directory = selected });
        });

        app.MapGet("/api/schedule", async (CancellationToken ct) =>
        {
            try
            {
                var items = await Artwork.GetWeeklyScheduleAsync(ct);
                return Results.Json(new { items });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/library/toggle", async (LibraryAnimeItem item) =>
        {
            if (string.IsNullOrWhiteSpace(item.AnimeTitle))
                return Results.BadRequest(new { error = "Nombre de anime requerido." });

            var cfg = await Store.ToggleLibraryAnimeAsync(item);
            return Results.Json(cfg);
        });

        app.MapPost("/api/library/status", async (UpdateLibraryStatusRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.AnimeTitle))
                return Results.BadRequest(new { error = "Nombre de anime requerido." });

            var cfg = await Store.UpdateLibraryStatusAsync(req.AnimeTitle, req.Status);
            return Results.Json(cfg);
        });

        app.MapPost("/api/history/watched", async (ToggleWatchedEpisodeRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.AnimeTitle))
                return Results.BadRequest(new { error = "Nombre de anime requerido." });

            var cfg = await Store.ToggleWatchedEpisodeAsync(req.AnimeTitle, req.EpisodeTag);
            return Results.Json(cfg);
        });

        app.MapGet("/api/lan/info", () =>
        {
            var urls = LanQrHelper.GetLocalLanUrls(Port);
            return Results.Json(new { port = Port, urls });
        });

        app.MapGet("/api/lan/qr.svg", (string? text) =>
        {
            var target = string.IsNullOrWhiteSpace(text)
                ? LanQrHelper.GetLocalLanUrls(Port).First()
                : text;
            var svg = LanQrHelper.GenerateSvg(target);
            return Results.Content(svg, "image/svg+xml; charset=utf-8");
        });

        app.MapDelete("/api/history/{key}", async (string key) =>
        {
            var cfg = await Store.RemoveWatchHistoryAsync(key);
            return Results.Json(cfg);
        });

        app.MapGet("/api/downloads", () =>
        {
            Directory.CreateDirectory(Store.DownloadsDirectory);
            var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".avi", ".m4v" };
            var files = Directory.EnumerateFiles(Store.DownloadsDirectory)
                .Where(f => videoExts.Contains(Path.GetExtension(f)))
                .Select(f =>
                {
                    var fi = new FileInfo(f);
                    return new
                    {
                        fileName = fi.Name,
                        title = Path.GetFileNameWithoutExtension(fi.Name),
                        sizeDisplay = FeedDiscoveryService.FormatBytes(fi.Length),
                        modifiedAt = fi.LastWriteTimeUtc
                    };
                })
                .OrderByDescending(x => x.modifiedAt)
                .ToList();
            return Results.Json(files);
        });

        app.MapPost("/api/downloads/play", async (PlayOfflineRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.FileName))
                return Results.BadRequest(new { error = "Nombre de archivo requerido." });

            var safeName = Path.GetFileName(req.FileName);
            var fullPath = Path.Combine(Store.DownloadsDirectory, safeName);
            if (!File.Exists(fullPath))
                return Results.NotFound(new { error = "Archivo no encontrado." });

            await Streamer.StartOfflineFileSessionAsync(fullPath, Path.GetFileNameWithoutExtension(safeName));
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/downloads/start", async (StartStreamRequest req, CancellationToken ct) =>
        {
            try
            {
                var status = await Streamer.StartSessionAsync(req with { DownloadOnly = true }, ct);
                return Results.Json(status);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/downloads/delete", async (PlayOfflineRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.FileName))
                return Results.BadRequest(new { error = "Nombre de archivo requerido." });

            var safeName = Path.GetFileName(Uri.UnescapeDataString(req.FileName));
            var fullPath = Path.Combine(Store.DownloadsDirectory, safeName);

            if (string.Equals(Streamer.ActiveFileFullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                await Streamer.StopSessionAsync();
            }

            if (File.Exists(fullPath))
            {
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.Delete(fullPath);
                        break;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        await Task.Delay(200);
                    }
                }
            }

            return Results.Json(new { ok = true, exists = File.Exists(fullPath) });
        });

        app.MapDelete("/api/downloads", async (string? fileName) =>
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return Results.BadRequest(new { error = "Nombre de archivo requerido." });

            var safeName = Path.GetFileName(Uri.UnescapeDataString(fileName));
            var fullPath = Path.Combine(Store.DownloadsDirectory, safeName);

            if (string.Equals(Streamer.ActiveFileFullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                await Streamer.StopSessionAsync();
            }

            if (File.Exists(fullPath))
            {
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        File.Delete(fullPath);
                        break;
                    }
                    catch (IOException) when (attempt < 3)
                    {
                        await Task.Delay(180);
                    }
                }
            }

            return Results.Json(new { ok = true, exists = File.Exists(fullPath) });
        });

        app.MapGet("/api/tools/status", () =>
        {
            return Results.Json(new
            {
                hasAria2 = Aria.IsAvailable,
                hasFfmpeg = Ffmpeg.IsAvailable,
                ariaPath = ToolLocatorService.Aria2cPath,
                ffmpegPath = ToolLocatorService.FfmpegPath,
                ffprobePath = ToolLocatorService.FfprobePath
            });
        });

        app.MapGet("/api/video/probe", async (string? file, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
                return Results.BadRequest(new { error = "Archivo no encontrado" });

            var probe = await Ffmpeg.ProbeVideoAsync(file, ct);
            return Results.Json(probe);
        });

        app.MapGet("/api/artwork/suggest", async (string? q, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q)) return Results.Json(Array.Empty<AnimeArtworkInfo>());
            var list = await Artwork.SuggestAnimeAsync(q, ct);
            return Results.Json(list);
        });

        app.MapPost("/api/config/use-all", async () =>
        {
            await Store.SaveLastSourceAsync("all");
            var cfg = await Store.GetConfigAsync();
            return Results.Json(cfg);
        });

        app.MapPost("/api/config/sources/select", async (SelectSourceRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Url))
                return Results.BadRequest(new { error = "Se requiere la URL de la fuente." });
            await Store.SaveLastSourceAsync(req.Url.Trim());
            var cfg = await Store.GetConfigAsync();
            return Results.Json(cfg);
        });

        app.MapPost("/api/catalog/fetch", async (FetchCatalogRequest req, CancellationToken ct) =>
        {
            try
            {
                CatalogResponse result;
                if (string.Equals(req.Url, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var cfg = await Store.GetConfigAsync();
                    var sources = cfg.SavedSources
                        .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                        .ToList();

                    if (sources.Count == 0)
                        return Results.BadRequest(new { error = "No hay fuentes guardadas." });

                    var tasks = sources.Select(async s =>
                    {
                        try
                        {
                            return await Discovery.FetchCatalogAsync(s.Url, req.Query, req.ForceLightweight, req.SortMode, req.Genre, req.Page, ct);
                        }
                        catch
                        {
                            return null;
                        }
                    }).ToArray();

                    var responses = (await Task.WhenAll(tasks)).Where(r => r is not null).ToList()!;
                    var merged = new List<CatalogItem>();
                    var maxLen = responses.Count > 0 ? responses.Max(r => r!.Items.Count) : 0;
                    for (var i = 0; i < maxLen; i++)
                    {
                        foreach (var r in responses)
                        {
                            if (i < r!.Items.Count)
                                merged.Add(r.Items[i]);
                        }
                    }

                    var names = string.Join(" + ", sources.Select(s => string.IsNullOrWhiteSpace(s.Name) ? s.Url : s.Name));
                    var label = !string.IsNullOrWhiteSpace(req.Genre)
                        ? $"Género: {req.Genre} · {names}"
                        : string.IsNullOrWhiteSpace(req.Query) ? $"Todas las fuentes ({names})" : $"\"{req.Query}\" · {names}";
                    result = new CatalogResponse
                    {
                        SourceUrl = "all",
                        SourceType = "multi",
                        FeedTitle = label,
                        AppliedQuery = req.Query?.Trim() ?? string.Empty,
                        LightweightMode = req.ForceLightweight,
                        Items = merged
                    };
                }
                else
                {
                    result = await Discovery.FetchCatalogAsync(
                        req.Url,
                        req.Query,
                        req.ForceLightweight,
                        req.SortMode,
                        req.Genre,
                        req.Page,
                        ct);
                }

                await EnrichAndProxyCoversAsync(result.Items, ct);
                await Store.SaveLastSourceAsync(req.Url);
                return Results.Json(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/session/prefetch", async (StartStreamRequest req, CancellationToken ct) =>
        {
            await Streamer.PrefetchTorrentAsync(req.TorrentUrl, ct);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/session/start", async (StartStreamRequest req, CancellationToken ct) =>
        {
            try
            {
                var status = await Streamer.StartSessionAsync(req, ct);
                return Results.Json(status);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/session/select-file", async (SelectFileRequest req, CancellationToken ct) =>
        {
            try
            {
                var status = await Streamer.SelectFileAsync(req.FileIndex, ct);
                return Results.Json(status);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/session/status", () =>
        {
            return Results.Json(Streamer.GetStatus());
        });

        app.MapPost("/api/session/stop", async () =>
        {
            await Streamer.StopSessionAsync();
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/session/open-external", async () =>
        {
            var cfg = await Store.GetConfigAsync();
            var opened = Streamer.OpenInExternalPlayer(cfg.CustomPlayerPath);
            return opened
                ? Results.Json(new { ok = true })
                : Results.BadRequest(new { error = "El stream aún no está listo." });
        });

        app.MapGet("/api/subtitles/{sessionId}/{fileIndex:int}.vtt", async (string sessionId, int fileIndex, HttpContext ctx) =>
        {
            try
            {
                var vtt = await Streamer.ReadSubtitleAsWebVttAsync(fileIndex, ctx.RequestAborted);
                ctx.Response.ContentType = "text/vtt; charset=utf-8";
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                await ctx.Response.WriteAsync(vtt, ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsync(ex.Message);
            }
        });

        app.MapGet("/api/telegram/status", async () =>
        {
            var status = await Telegram.GetStatusAsync();
            return Results.Json(status);
        });

        app.MapPost("/api/telegram/login", async (TelegramLoginRequest req) =>
        {
            try
            {
                var status = await Telegram.ConfigureAndStartLoginAsync(req.ApiId, req.ApiHash, req.PhoneNumber);
                return Results.Json(status);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/telegram/verify", async (TelegramVerifyRequest req) =>
        {
            try
            {
                var status = await Telegram.SubmitVerificationAsync(req.Value);
                return Results.Json(status);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/telegram/logout", async () =>
        {
            var status = await Telegram.LogoutAsync();
            return Results.Json(status);
        });

        app.MapMethods("/api/telegram/stream/{chatId:long}/{messageId:int}", ["GET", "HEAD"],
            async (long chatId, int messageId, HttpContext ctx) =>
            {
                await Telegram.HandleStreamRequestAsync(chatId, messageId, ctx);
            });

        app.MapGet("/api/proxy-image", async (string? url, HttpContext ctx) =>
        {
            var cached = await GetOrFetchProxyImageAsync(url, ctx.RequestAborted);
            if (cached is null)
                return Results.NotFound();

            ctx.Response.ContentType = cached.Value.ContentType;
            ctx.Response.ContentLength = cached.Value.Bytes.Length;
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            await ctx.Response.Body.WriteAsync(cached.Value.Bytes, ctx.RequestAborted);
            return Results.Empty;
        });

        app.MapMethods("/api/proxy-stream/{sessionId}", ["GET", "HEAD"], async (string sessionId, HttpContext ctx) =>
        {
            var (targetUrl, referer) = Streamer.GetDirectStreamTarget();
            if (string.IsNullOrWhiteSpace(targetUrl))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var method = HttpMethods.IsHead(ctx.Request.Method) ? HttpMethod.Head : HttpMethod.Get;
            using var reqMsg = new HttpRequestMessage(method, targetUrl);
            reqMsg.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            if (!string.IsNullOrWhiteSpace(referer))
            {
                reqMsg.Headers.TryAddWithoutValidation("Referer", referer);
            }
            if (ctx.Request.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal))
            {
                reqMsg.Headers.TryAddWithoutValidation("Range", rangeVal.ToString());
            }

            using var resp = await _http.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            ctx.Response.StatusCode = (int)resp.StatusCode;

            var contentType = resp.Content.Headers.ContentType?.ToString();
            if (!string.IsNullOrWhiteSpace(contentType))
                ctx.Response.ContentType = contentType;
            if (resp.Content.Headers.ContentLength.HasValue)
                ctx.Response.ContentLength = resp.Content.Headers.ContentLength.Value;
            if (resp.Content.Headers.ContentRange is not null)
                ctx.Response.Headers.ContentRange = resp.Content.Headers.ContentRange.ToString();
            if (resp.Headers.AcceptRanges.Count > 0)
                ctx.Response.Headers.AcceptRanges = string.Join(", ", resp.Headers.AcceptRanges);

            if (!HttpMethods.IsHead(ctx.Request.Method))
            {
                await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
        });

        app.MapMethods("/api/stream/{sessionId}/{fileIndex:int}/{fileName}", ["GET", "HEAD"],
            async (string sessionId, int fileIndex, string fileName, HttpContext ctx) =>
            {
                var ct = ctx.RequestAborted;
                (long Length, string MimeType) meta;
                try
                {
                    meta = Streamer.GetFileMetadata(fileIndex);
                }
                catch (Exception ex)
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    await ctx.Response.WriteAsync(ex.Message, ct);
                    return;
                }

                var totalLength = meta.Length;
                ctx.Response.ContentType = meta.MimeType;
                ctx.Response.Headers.AcceptRanges = "bytes";
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                ctx.Response.Headers.CacheControl = "no-cache";

                long start = 0;
                long end = totalLength - 1;
                var isRangeRequest = false;

                var rangeHeader = ctx.Request.Headers.Range.ToString();
                if (!string.IsNullOrWhiteSpace(rangeHeader) &&
                    RangeHeaderValue.TryParse(rangeHeader, out var parsedRange) &&
                    parsedRange.Ranges.Count > 0)
                {
                    var firstRange = parsedRange.Ranges.First();
                    if (firstRange.From.HasValue)
                    {
                        start = firstRange.From.Value;
                        end = firstRange.To.HasValue ? Math.Min(firstRange.To.Value, totalLength - 1) : totalLength - 1;
                    }
                    else if (firstRange.To.HasValue)
                    {
                        var suffixLen = firstRange.To.Value;
                        start = Math.Max(0, totalLength - suffixLen);
                        end = totalLength - 1;
                    }

                    if (start >= totalLength || start > end)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                        ctx.Response.Headers.ContentRange = $"bytes */{totalLength}";
                        return;
                    }

                    isRangeRequest = true;
                }

                var contentLength = (end - start) + 1;
                ctx.Response.ContentLength = contentLength;

                if (isRangeRequest)
                {
                    ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                    ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{totalLength}";
                }
                else
                {
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                }

                if (HttpMethods.IsHead(ctx.Request.Method))
                {
                    return;
                }

                const int chunkSize = 256 * 1024;
                var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    var currentOffset = start;
                    var remaining = contentLength;

                    while (remaining > 0 && !ct.IsCancellationRequested)
                    {
                        var toRead = (int)Math.Min(chunkSize, remaining);
                        var bytesRead = await Streamer.ReadStreamChunkAsync(fileIndex, currentOffset, buffer, toRead, ct);
                        if (bytesRead <= 0)
                        {
                            break;
                        }

                        await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                        await ctx.Response.Body.FlushAsync(ct);

                        currentOffset += bytesRead;
                        remaining -= bytesRead;
                    }
                }
                catch (OperationCanceledException)
                {
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            });
    }
#endif

    private async Task EnrichAndProxyCoversAsync(List<CatalogItem> items, CancellationToken ct)
    {
        if (items.Count == 0) return;

        using (var artCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            artCts.CancelAfter(TimeSpan.FromSeconds(4.0));
            try
            {
                await Artwork.EnrichCatalogItemsAsync(items, artCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch
            {
            }
        }

        using (var fillCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            fillCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            try
            {
                await Discovery.FillMissingCoversAsync(items, fillCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch
            {
            }
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.CoverImageUrl) &&
                !item.CoverImageUrl.StartsWith("/api/proxy-image", StringComparison.OrdinalIgnoreCase) &&
                (item.CoverImageUrl.Contains("animeflv", StringComparison.OrdinalIgnoreCase) ||
                 item.CoverImageUrl.Contains("tioanime", StringComparison.OrdinalIgnoreCase) ||
                 item.CoverImageUrl.Contains("tiohentai", StringComparison.OrdinalIgnoreCase) ||
                 item.CoverImageUrl.Contains("jkanime", StringComparison.OrdinalIgnoreCase) ||
                 item.CoverImageUrl.Contains("monoschinos", StringComparison.OrdinalIgnoreCase)))
            {
                item.CoverImageUrl = $"/api/proxy-image?url={Uri.EscapeDataString(item.CoverImageUrl)}";
            }
        }
    }

    private async Task<(byte[] Bytes, string ContentType)?> GetOrFetchProxyImageAsync(string? rawUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var imgUri))
            return null;

        var key = imgUri.ToString();
        if (_imageMemCache.TryGetValue(key, out var memHit))
            return memHit;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        var dir = Path.Combine(Store.CacheDirectory, "img-proxy");
        var binPath = Path.Combine(dir, $"{hash}.bin");
        var ctPath = Path.Combine(dir, $"{hash}.ct");

        if (File.Exists(binPath))
        {
            try
            {
                var diskBytes = await File.ReadAllBytesAsync(binPath, ct);
                if (diskBytes.Length > 64)
                {
                    var diskCt = File.Exists(ctPath) ? (await File.ReadAllTextAsync(ctPath, ct)).Trim() : "image/jpeg";
                    var entry = (diskBytes, string.IsNullOrWhiteSpace(diskCt) ? "image/jpeg" : diskCt);
                    _imageMemCache[key] = entry;
                    return entry;
                }
            }
            catch { }
        }

        await _imageProxyGate.WaitAsync(ct);
        try
        {
            if (_imageMemCache.TryGetValue(key, out memHit))
                return memHit;

            using var reqMsg = new HttpRequestMessage(HttpMethod.Get, imgUri);
            reqMsg.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            reqMsg.Headers.TryAddWithoutValidation("Referer", $"{imgUri.Scheme}://{imgUri.Authority}/");

            using var resp = await _http.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0)
                return null;

            var contentType = resp.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
            var entry = (bytes, contentType);
            if (_imageMemCache.Count > 500)
                _imageMemCache.Clear();
            _imageMemCache[key] = entry;

            try
            {
                Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(binPath, bytes, CancellationToken.None);
                await File.WriteAllTextAsync(ctPath, contentType, CancellationToken.None);
            }
            catch { }

            return entry;
        }
        catch
        {
            return null;
        }
        finally
        {
            _imageProxyGate.Release();
        }
    }

    private static string ResolveWwwRootPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 5 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "wwwroot");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "AnimeW.csproj")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        var appDataWww = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AnimeW",
            "wwwroot");
        if (Directory.Exists(appDataWww) && File.Exists(Path.Combine(appDataWww, "index.html")))
        {
            return appDataWww;
        }

        var deployed = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(deployed);
        return deployed;
    }

    public async ValueTask DisposeAsync()
    {
        await Telegram.DisposeAsync();
        await Streamer.DisposeAsync();
#if !ANDROID
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
#else
        await StopAndroidListenerAsync();
#endif
        _http.Dispose();
    }
}
