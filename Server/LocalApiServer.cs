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
    public RemoteControlHub RemoteControl { get; } = new();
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
    private readonly HttpClient _streamProxyHttp;
    private readonly SemaphoreSlim _imageProxyGate = new(6, 6);
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> _imageMemCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, List<CatalogItem> Items, int SourcesCount)> _azCatalogCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, CatalogResponse Data)> _catalogCache = new(StringComparer.Ordinal);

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

        var streamProxyHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 32,
            // Validar en el momento de conectar: cubre redirecciones y DNS rebinding.
            ConnectCallback = async (connectCtx, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(connectCtx.DnsEndPoint.Host, ct);
                var allowed = addresses.Where(a => !IsPrivateOrReservedAddress(a)).ToArray();
                if (allowed.Length == 0)
                {
                    throw new HttpRequestException("El host del stream apunta a una red privada o reservada.");
                }

                var socket = new System.Net.Sockets.Socket(
                    System.Net.Sockets.SocketType.Stream,
                    System.Net.Sockets.ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(allowed, connectCtx.DnsEndPoint.Port, ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        _streamProxyHttp = new HttpClient(streamProxyHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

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

        app.Use(async (ctx, next) =>
        {
            var isLocal = IsLoopbackRequest(ctx);
            var path = ctx.Request.Path.Value ?? string.Empty;
            var origin = ctx.Request.Headers.Origin.FirstOrDefault();
            var hasOrigin = !string.IsNullOrWhiteSpace(origin);
            var originIsLocal = !hasOrigin || IsLoopbackOrigin(origin!);

            // Bloquear peticiones mutantes disparadas desde webs abiertas en el navegador.
            if (!originIsLocal &&
                !ctx.WebSockets.IsWebSocketRequest &&
                !HttpMethods.IsGet(ctx.Request.Method) &&
                !HttpMethods.IsHead(ctx.Request.Method) &&
                !HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsJsonAsync(new { error = "Origen no autorizado." });
                return;
            }

            // El servidor escucha en toda la LAN para el mando Android.
            // Todo lo que no sea el propio mando queda restringido al equipo local.
            if (!isLocal && path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                var remoteAllowed =
                    path.Equals("/api/remote/ping", StringComparison.OrdinalIgnoreCase) ||
                    path.Equals("/api/remote/info", StringComparison.OrdinalIgnoreCase) ||
                    path.Equals("/api/remote/search", StringComparison.OrdinalIgnoreCase) ||
                    path.Equals("/api/remote/play", StringComparison.OrdinalIgnoreCase) ||
                    // El mando Android carga portadas y póster a través de este proxy (solo lectura, con bloqueo SSRF).
                    path.Equals("/api/proxy-image", StringComparison.OrdinalIgnoreCase);
                if (!remoteAllowed)
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Endpoint disponible solo desde el equipo local." });
                    return;
                }
            }

            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                if (hasOrigin && originIsLocal)
                {
                    ctx.Response.Headers.AccessControlAllowOrigin = origin;
                    ctx.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, DELETE, HEAD, OPTIONS";
                    ctx.Response.Headers.AccessControlAllowHeaders = "Range, Content-Type, Authorization";
                    ctx.Response.Headers.AccessControlExposeHeaders = "Content-Length, Content-Range, Accept-Ranges";
                    ctx.Response.Headers["Vary"] = "Origin";
                }
                if (HttpMethods.IsOptions(ctx.Request.Method))
                {
                    ctx.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
            }
            await next();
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
        RemoteControl.StartDiscoveryListener(() => Port);

        // Precalentar motor DHT y sockets P2P en segundo plano desde el arranque
        Streamer.WarmUpEngineInBackground();
    }

    private static bool IsLoopbackRequest(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is null)
        {
            return true;
        }
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        return IPAddress.IsLoopback(ip);
    }

    private static bool IsLoopbackOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip);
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
        app.MapGet("/api/catalog/alphabetical", async (string? letter, string? q, string? sourceUrl, int? page, int? pageSize, CancellationToken ct) =>
        {
            try
            {
                var payload = await BuildAlphabeticalCatalogResponseAsync(letter, q, sourceUrl, page, pageSize, ct);
                return Results.Json(payload);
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

        // Mando a distancia desde móvil (AnimeW.Android)
        app.MapGet("/api/remote/info", (HttpContext ctx) =>
        {
            // A clientes de la LAN solo se les confirma que el mando existe.
            // El PIN, nombre de equipo e IPs se reservan a la UI local.
            if (!IsLoopbackRequest(ctx))
            {
                return Results.Json(new { supported = true, requiresPin = true });
            }

            return Results.Json(new
            {
                supported = true,
                machineName = Environment.MachineName,
                port = Port,
                pin = RemoteControl.Pin,
                ips = RemoteControlHub.GetLocalIPv4Addresses(),
                connectedCount = RemoteControl.ConnectedCount
            });
        });

        app.MapPost("/api/remote/regenerate-pin", () => Results.Json(new
        {
            pin = RemoteControl.RegeneratePin()
        }));

        app.MapGet("/api/remote/ping", () => Results.Json(new
        {
            ok = true,
            app = "AnimeW",
            name = Environment.MachineName,
            port = Port,
            version = AutoUpdateService.CurrentVersion,
            requiresPin = true
        }));

        app.Map("/ws/remote", async (HttpContext ctx, CancellationToken ct) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var pin = ctx.Request.Query["pin"].FirstOrDefault();
            var device = ctx.Request.Query["device"].FirstOrDefault();
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await RemoteControl.HandleSocketAsync(ws, pin, device, ct);
        });

        app.MapGet("/api/remote/search", async (string? pin, string? q, CancellationToken ct) =>
        {
            if (!string.Equals(pin?.Trim(), RemoteControl.Pin, StringComparison.Ordinal))
                return Results.Unauthorized();

            try
            {
                var cfg = await Store.GetConfigAsync();
                var sourceUrl = !string.IsNullOrWhiteSpace(cfg.LastSourceUrl)
                    ? cfg.LastSourceUrl
                    : cfg.SavedSources.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.Url))?.Url;

                if (string.IsNullOrWhiteSpace(sourceUrl))
                    return Results.BadRequest(new { error = "No hay ninguna fuente configurada en el PC." });

                List<CatalogItem> items;
                if (string.Equals(sourceUrl, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var sources = cfg.SavedSources.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
                    if (sources.Count == 0)
                        return Results.BadRequest(new { error = "No hay fuentes guardadas en el PC." });

                    var tasks = sources.Select(async s =>
                    {
                        try { return await Discovery.FetchCatalogAsync(s.Url, q, false, null, null, 1, ct); }
                        catch { return null; }
                    }).ToArray();
                    var responses = (await Task.WhenAll(tasks)).Where(r => r is not null).ToList()!;
                    items = responses.SelectMany(r => r!.Items).Take(60).ToList();
                }
                else
                {
                    var resp = await Discovery.FetchCatalogAsync(sourceUrl, q, false, null, null, 1, ct);
                    items = resp.Items.Take(60).ToList();
                }

                await EnrichAndProxyCoversAsync(items, ct);
                return Results.Json(new { items });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/remote/play", async (string? pin, StartStreamRequest req, CancellationToken ct) =>
        {
            if (!string.Equals(pin?.Trim(), RemoteControl.Pin, StringComparison.Ordinal))
                return Results.Unauthorized();

            try
            {
                var status = await Streamer.StartSessionAsync(req, ct);
                return Results.Json(new { ok = true, status });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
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
            Store.EnforceCacheQuotaInBackground(Streamer.ActiveSessionId);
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

        app.MapGet("/api/update/progress", () => Results.Json(Updater.GetDownloadProgress()));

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
                        modifiedAt = fi.LastWriteTimeUtc,
                        isDownloading = Streamer.IsSavingAsDownload && string.Equals(Streamer.ActiveFileFullPath, fi.FullName, StringComparison.OrdinalIgnoreCase)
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

        app.MapGet("/api/downloads/queue", () =>
        {
            return Results.Json(Streamer.GetDownloadQueueSnapshot());
        });

        app.MapPost("/api/downloads/start", (StartStreamRequest req) =>
        {
            try
            {
                var snapshot = Streamer.EnqueueDownload(req);
                return Results.Json(snapshot);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/downloads/enqueue-batch", (EnqueueBatchDownloadRequest req) =>
        {
            try
            {
                var snapshot = Streamer.EnqueueDownloadBatch(req.Items ?? []);
                return Results.Json(snapshot);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/downloads/cancel", async (CancelDownloadRequest? req) =>
        {
            var snapshot = await Streamer.CancelDownloadAsync(req?.Id, req?.Title);
            return Results.Json(new { ok = true, queue = snapshot });
        });

        app.MapPost("/api/downloads/open-folder", (PlayOfflineRequest? req) =>
        {
            Directory.CreateDirectory(Store.DownloadsDirectory);
            var safeName = string.IsNullOrWhiteSpace(req?.FileName) ? null : Path.GetFileName(Uri.UnescapeDataString(req.FileName));
            var fullPath = !string.IsNullOrWhiteSpace(safeName) ? Path.Combine(Store.DownloadsDirectory, safeName) : null;

            var args = !string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath)
                ? $"/select,\"{fullPath}\""
                : $"\"{Store.DownloadsDirectory}\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args)
            {
                UseShellExecute = true
            });
            return Results.Json(new { ok = true, directory = Store.DownloadsDirectory });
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

        app.MapPost("/api/anime/hero-banners", async (ResolveHeroBannersRequest req, CancellationToken ct) =>
        {
            try
            {
                var banners = await Artwork.ResolveHeroBannersHdAsync(req.Titles ?? [], ct);
                return Results.Json(new { banners });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/anime/episodes", async (FetchAnimeEpisodesRequest req, CancellationToken ct) =>
        {
            try
            {
                var cacheKey = $"ep|{req.WebStreamPageUrl?.Trim()}|{req.SourceUrl?.Trim()}|{req.AnimeTitle?.Trim()}";
                if (_catalogCache.TryGetValue(cacheKey, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.CachedAt).TotalMinutes < 5)
                {
                    Artwork.ApplyCachedArtwork(cached.Data.Items);
                    return Results.Json(new { items = cached.Data.Items });
                }

                var items = await Discovery.FetchAnimeEpisodesFastAsync(
                    req.WebStreamPageUrl,
                    req.SourceUrl,
                    req.AnimeTitle,
                    req.CoverImageUrl,
                    ct);

                Artwork.ApplyCachedArtwork(items);
                if (items.Count > 0)
                {
                    _catalogCache[cacheKey] = (DateTimeOffset.UtcNow, new CatalogResponse
                    {
                        SourceUrl = req.WebStreamPageUrl ?? req.SourceUrl ?? string.Empty,
                        SourceType = "episodes",
                        FeedTitle = req.AnimeTitle ?? string.Empty,
                        Items = items
                    });
                }

                return Results.Json(new { items });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/catalog/fetch", async (FetchCatalogRequest req, CancellationToken ct) =>
        {
            try
            {
                var cacheKey = $"{req.Url?.Trim()}|{req.Query?.Trim()}|{req.Genre?.Trim()}|{req.Page}|{req.ForceLightweight}|{req.SortMode}";
                if (_catalogCache.TryGetValue(cacheKey, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.CachedAt).TotalSeconds < 45)
                {
                    Artwork.ApplyCachedArtwork(cached.Data.Items);
                    await Store.SaveLastSourceAsync(req.Url);
                    return Results.Json(cached.Data);
                }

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
                    var rawMerged = new List<CatalogItem>();
                    var maxLen = responses.Count > 0 ? responses.Max(r => r!.Items.Count) : 0;
                    for (var i = 0; i < maxLen; i++)
                    {
                        foreach (var r in responses)
                        {
                            if (i < r!.Items.Count)
                                rawMerged.Add(r.Items[i]);
                        }
                    }

                    // Sin duplicados entre webs: priorizar AnimeAV1 y conservar el orden del resto
                    var merged = rawMerged
                        .GroupBy(item =>
                        {
                            var baseKey = NormalizeAnimeDedupeKey(string.IsNullOrWhiteSpace(item.AnimeTitle) ? item.Title : item.AnimeTitle);
                            var epKey = (item.EpisodeTag ?? string.Empty).Trim().ToLowerInvariant();
                            return $"{baseKey}|{epKey}";
                        }, StringComparer.Ordinal)
                        .Select(g => g.OrderByDescending(IsAnimeAv1Item)
                                      .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.CoverImageUrl))
                                      .First())
                        .ToList();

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
                if (result.Items.Count > 0)
                {
                    _catalogCache[cacheKey] = (DateTimeOffset.UtcNow, result);
                }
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

            if (File.Exists(targetUrl))
            {
                var ext = Path.GetExtension(targetUrl).ToLowerInvariant();
                var mime = ext switch
                {
                    ".mp4" => "video/mp4",
                    ".webm" => "video/webm",
                    ".mkv" => "video/x-matroska",
                    _ => "application/octet-stream"
                };
                await Results.File(targetUrl, contentType: mime, enableRangeProcessing: true).ExecuteAsync(ctx);
                return;
            }

            await ProxyStreamWithHlsRewriteAsync(targetUrl, referer, ctx);
        });

        app.MapMethods("/api/proxy-hls", ["GET", "HEAD"], async (string url, string? refUrl, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            await ProxyStreamWithHlsRewriteAsync(url, refUrl, ctx);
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

        // 1. Paso instantáneo (0 ms) desde caché en memoria
        Artwork.ApplyCachedArtwork(items);

        // 2. Solo buscar carátulas faltantes en paralelo con tope estricto de 1.8s
        var needsCover = items.Any(i => string.IsNullOrWhiteSpace(i.CoverImageUrl));
        var needsFlvFill = items.Any(i => !string.IsNullOrWhiteSpace(i.WebStreamPageUrl) &&
            i.WebStreamPageUrl.Contains("animeflv", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(i.CoverImageUrl) || i.CoverImageUrl.Contains("logo", StringComparison.OrdinalIgnoreCase)));

        if (needsCover || needsFlvFill)
        {
            using var fastCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fastCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
            try
            {
                var tasks = new List<Task>(2);
                if (needsCover)
                    tasks.Add(Artwork.EnrichCatalogItemsAsync(items, fastCts.Token, onlyMissingCovers: true));
                if (needsFlvFill)
                    tasks.Add(Discovery.FillMissingCoversAsync(items, fastCts.Token));
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch
            {
            }
        }

        // 3. Enriquecimiento completo (banners, sinopsis, géneros) en segundo plano sin bloquear el catálogo
        var bgSnapshot = items.ToList();
        _ = Task.Run(async () =>
        {
            try
            {
                await Artwork.EnrichCatalogItemsAsync(bgSnapshot, CancellationToken.None, onlyMissingCovers: false);
            }
            catch
            {
            }
        });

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
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        if (rawUrl.StartsWith("/api/proxy-image?url=", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = Uri.UnescapeDataString(rawUrl["/api/proxy-image?url=".Length..]);
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var imgUri))
            return null;

        // Evitar SSRF: la URL viene de feeds scrapeados, no puede apuntar a la red interna.
        if (!await IsSafePublicHttpUriAsync(imgUri, ct))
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

    private static async Task<bool> IsSafePublicHttpUriAsync(Uri uri, CancellationToken ct)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (uri.IsLoopback)
        {
            return false;
        }
        if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
        {
            return !IsPrivateOrReservedAddress(literal);
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct);
            return addresses.Length > 0 && addresses.All(a => !IsPrivateOrReservedAddress(a));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPrivateOrReservedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] >= 224) return true;
            return false;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7
            if (address.Equals(IPAddress.IPv6Any)) return true;
        }

        return false;
    }

#if !ANDROID
    private async Task ProxyStreamWithHlsRewriteAsync(string targetUrl, string? referer, HttpContext ctx)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri) ||
            !await IsSafePublicHttpUriAsync(targetUri, ctx.RequestAborted))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsync("URL de stream no permitida.", ctx.RequestAborted);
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

        using var resp = await _streamProxyHttp.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        var contentType = resp.Content.Headers.ContentType?.ToString() ?? string.Empty;
        var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(targetUrl);
        var isM3u8 = finalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                     contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

        if (isM3u8 && resp.IsSuccessStatusCode)
        {
            ctx.Response.ContentType = "application/vnd.apple.mpegurl";
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return;
            }
            var rawPlaylist = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);
            var rewritten = RewriteM3u8Playlist(rawPlaylist, finalUri, referer);
            var bytes = Encoding.UTF8.GetBytes(rewritten);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentLength = bytes.Length;
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
            return;
        }

        ctx.Response.StatusCode = (int)resp.StatusCode;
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
            try
            {
                await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
            catch (Exception) when (ctx.RequestAborted.IsCancellationRequested)
            {
            }
        }
    }
#endif

    private static string RewriteM3u8Playlist(string playlist, Uri baseUri, string? referer)
    {
        var sb = new StringBuilder(playlist.Length + 512);
        var lines = playlist.Replace("\r\n", "\n").Split('\n');
        var refParam = string.IsNullOrWhiteSpace(referer) ? string.Empty : $"&refUrl={Uri.EscapeDataString(referer)}";

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                sb.AppendLine();
                continue;
            }

            if (line.StartsWith('#'))
            {
                if (line.Contains("URI=\"", StringComparison.OrdinalIgnoreCase))
                {
                    line = System.Text.RegularExpressions.Regex.Replace(
                        line,
                        @"URI=""([^""]+)""",
                        m =>
                        {
                            var abs = Uri.TryCreate(baseUri, m.Groups[1].Value, out var u) ? u.ToString() : m.Groups[1].Value;
                            return $"URI=\"/api/proxy-hls?url={Uri.EscapeDataString(abs)}{refParam}\"";
                        },
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                }
                sb.AppendLine(line);
                continue;
            }

            var resolved = Uri.TryCreate(baseUri, line, out var absUri) ? absUri.ToString() : line;
            sb.AppendLine($"/api/proxy-hls?url={Uri.EscapeDataString(resolved)}{refParam}");
        }

        return sb.ToString();
    }

    private async Task<object> BuildAlphabeticalCatalogResponseAsync(
        string? letter,
        string? q,
        string? sourceUrl,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var safePageSize = Math.Clamp(pageSize ?? 20, 10, 60);
        var requestedPage = Math.Max(1, page ?? 1);
        var cacheKey = $"{(string.IsNullOrWhiteSpace(letter) ? "ALL" : letter.Trim().ToUpperInvariant())}|{q?.Trim().ToLowerInvariant() ?? string.Empty}|{sourceUrl?.Trim() ?? string.Empty}";

        List<CatalogItem> deduped;
        int sourcesCount;

        var isUnfilteredAll = string.IsNullOrWhiteSpace(letter) || string.Equals(letter, "ALL", StringComparison.OrdinalIgnoreCase);
        if (_azCatalogCache.TryGetValue(cacheKey, out var cached) &&
            cached.Items.Count > 0 &&
            (DateTimeOffset.UtcNow - cached.CachedAt) < TimeSpan.FromMinutes(5) &&
            (!isUnfilteredAll || !string.IsNullOrWhiteSpace(q) || Discovery.AnimeAv1.FullCatalogCachedCount <= cached.Items.Count))
        {
            deduped = cached.Items;
            sourcesCount = cached.SourcesCount;
        }
        else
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
                        !string.Equals(s.Url.Trim(), "all", StringComparison.OrdinalIgnoreCase) &&
                        !sourceUrls.Contains(s.Url.Trim(), StringComparer.OrdinalIgnoreCase))
                    {
                        sourceUrls.Add(s.Url.Trim());
                    }
                }
                if (!string.IsNullOrWhiteSpace(cfg.LastSourceUrl) &&
                    !cfg.LastSourceUrl.Contains("tiohentai", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(cfg.LastSourceUrl.Trim(), "all", StringComparison.OrdinalIgnoreCase) &&
                    !sourceUrls.Contains(cfg.LastSourceUrl.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    sourceUrls.Add(cfg.LastSourceUrl.Trim());
                }
            }

            if (string.IsNullOrWhiteSpace(sourceUrl) &&
                !sourceUrls.Any(s => Uri.TryCreate(s, UriKind.Absolute, out var u) && AnimeAv1Service.IsAnimeAv1Uri(u)))
            {
                sourceUrls.Add("https://animeav1.com");
            }

            var hasAnimeAv1 = sourceUrls.Any(s => Uri.TryCreate(s, UriKind.Absolute, out var u) && AnimeAv1Service.IsAnimeAv1Uri(u));
            var directItemTasks = new List<Task<List<CatalogItem>>>();

            foreach (var src in sourceUrls)
            {
                if (Uri.TryCreate(src, UriKind.Absolute, out var srcUri) && AnimeAv1Service.IsAnimeAv1Uri(srcUri))
                {
                    directItemTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            using var av1Cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            av1Cts.CancelAfter(TimeSpan.FromSeconds(25));
                            return await Discovery.AnimeAv1.FetchAlphabeticalAsync(srcUri, letter, q, av1Cts.Token);
                        }
                        catch
                        {
                            return new List<CatalogItem>();
                        }
                    }, ct));
                    continue;
                }

                directItemTasks.Add(Task.Run(async () =>
                {
                    var collected = new List<CatalogItem>();
                    var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                    // Si ya hay AnimeAV1 (que tiene directorio alfabético nativo), limitamos otras fuentes a páginas rápidas
                    var maxPages = !string.IsNullOrWhiteSpace(q) ? 6 : (hasAnimeAv1 ? 5 : 15);
                    const int batchSize = 5;

                    using var srcCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    srcCts.CancelAfter(TimeSpan.FromSeconds(10));

                    for (var startPage = 1; startPage <= maxPages && !srcCts.IsCancellationRequested; startPage += batchSize)
                    {
                        var batchPages = Enumerable.Range(startPage, Math.Min(batchSize, maxPages - startPage + 1)).ToArray();
                        var batchResults = await Task.WhenAll(batchPages.Select(async p =>
                        {
                            try
                            {
                                return await Discovery.FetchCatalogAsync(src, q, false, "title", null, p, srcCts.Token);
                            }
                            catch
                            {
                                return null;
                            }
                        }));

                        var addedInBatch = 0;
                        foreach (var resp in batchResults)
                        {
                            if (resp?.Items is not { Count: > 0 }) continue;
                            foreach (var item in resp.Items)
                            {
                                var key = NormalizeAnimeDedupeKey(string.IsNullOrWhiteSpace(item.AnimeTitle) ? item.Title : item.AnimeTitle);
                                if (string.IsNullOrWhiteSpace(key) || seenKeys.Add(key))
                                {
                                    collected.Add(item);
                                    addedInBatch++;
                                }
                            }
                        }

                        if (addedInBatch == 0)
                            break;
                    }

                    return collected;
                }, ct));
            }

            var directLists = await Task.WhenAll(directItemTasks);
            var items = new List<CatalogItem>();
            foreach (var list in directLists)
            {
                if (list.Count > 0) items.AddRange(list);
            }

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

            deduped = items
                .Where(i => !string.IsNullOrWhiteSpace(NormalizeAnimeDedupeKey(string.IsNullOrWhiteSpace(i.AnimeTitle) ? i.Title : i.AnimeTitle)))
                .GroupBy(i => NormalizeAnimeDedupeKey(string.IsNullOrWhiteSpace(i.AnimeTitle) ? i.Title : i.AnimeTitle), StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(IsAnimeAv1Item)
                              .ThenByDescending(x => !string.Equals(x.ReleaseGroup, "Biblioteca", StringComparison.OrdinalIgnoreCase))
                              .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.Synopsis))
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

            sourcesCount = sourceUrls.Count;
            if (deduped.Count > 0)
            {
                _azCatalogCache[cacheKey] = (DateTimeOffset.UtcNow, deduped, sourcesCount);
            }
        }

        var total = deduped.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)safePageSize));
        var safePage = Math.Min(requestedPage, totalPages);
        var pageItems = deduped.Skip((safePage - 1) * safePageSize).Take(safePageSize).ToList();

        try
        {
            Artwork.ApplyCachedArtwork(pageItems);
            if (pageItems.Any(i => string.IsNullOrWhiteSpace(i.CoverImageUrl)))
            {
                using var artCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                artCts.CancelAfter(TimeSpan.FromSeconds(2.5));
                await Artwork.EnrichCatalogItemsAsync(pageItems, artCts.Token, onlyMissingCovers: true);
            }
            var bgCopy = pageItems.ToList();
            _ = Task.Run(async () =>
            {
                try { await Artwork.EnrichCatalogItemsAsync(bgCopy, CancellationToken.None, onlyMissingCovers: false); } catch { }
            });
        }
        catch
        {
        }

        return new
        {
            items = pageItems,
            total,
            page = safePage,
            pageSize = safePageSize,
            totalPages,
            sourcesCount
        };
    }

    private static bool IsAnimeAv1Item(CatalogItem item)
    {
        if (string.Equals(item.Category, "AnimeAV1", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(item.ReleaseGroup) &&
            item.ReleaseGroup.Contains("AnimeAV1", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(item.WebStreamPageUrl) &&
            item.WebStreamPageUrl.Contains("animeav1", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(item.DirectStreamUrl) &&
            item.DirectStreamUrl.Contains("animeav1", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string NormalizeAnimeDedupeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var text = raw.Trim().ToLowerInvariant();
        text = System.Text.RegularExpressions.Regex.Replace(
            text,
            @"\s*\((?:latino|castellano|sub\s*espa[ñn]ol|sub|dub|tv|ona|ova)\)\s*",
            " ");
        var sb = new System.Text.StringBuilder(text.Length);
        var lastWasSpace = true;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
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

    public async ValueTask DisposeAsync()
    {
        await Telegram.DisposeAsync();
        await Streamer.DisposeAsync();
#if !ANDROID
        await RemoteControl.DisposeAsync();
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
