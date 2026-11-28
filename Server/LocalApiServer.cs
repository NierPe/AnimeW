using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using AnimeW.Models;
using AnimeW.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace AnimeW.Server;

public sealed class LocalApiServer : IAsyncDisposable
{
    private WebApplication? _app;
    public SourceStoreService Store { get; }
    public FeedDiscoveryService Discovery { get; }
    public AnimeArtworkService Artwork { get; }
    public TorrentStreamService Streamer { get; }
    public FfmpegService Ffmpeg { get; }
    public Aria2Service Aria { get; }
    public AutoUpdateService Updater { get; }
    private readonly HttpClient _http;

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
        Discovery = new FeedDiscoveryService(_http);
        Artwork = new AnimeArtworkService(Store, _http);
        Streamer = new TorrentStreamService(Store, _http);
        Ffmpeg = new FfmpegService(Store);
        Aria = new Aria2Service(Store);
        Updater = new AutoUpdateService(Store, _http);
    }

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
            options.Listen(IPAddress.Loopback, 0);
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

        MapApiRoutes(app);

        await app.StartAsync(ct);
        _app = app;

        var server = app.Services.GetRequiredService<IServer>();
        var addressFeature = server.Features.Get<IServerAddressesFeature>();
        var boundAddress = addressFeature?.Addresses.FirstOrDefault()
                           ?? throw new InvalidOperationException("No se pudo obtener el puerto local de Kestrel.");

        Port = new Uri(boundAddress).Port;
        Streamer.SetServerPort(Port);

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

        app.MapPost("/api/update/check", async (CancellationToken ct) =>
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? AutoUpdateService.DefaultGitHubRepoUrl
                    : cfg.UpdateFolderUrl;
                var result = await Updater.CheckAndApplyAsync(url, ct);
                return Results.Json(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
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

                await Artwork.EnrichCatalogItemsAsync(result.Items, ct);
                foreach (var item in result.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.CoverImageUrl) &&
                        (item.CoverImageUrl.Contains("animeflv", StringComparison.OrdinalIgnoreCase) ||
                         item.CoverImageUrl.Contains("tioanime", StringComparison.OrdinalIgnoreCase) ||
                         item.CoverImageUrl.Contains("tiohentai", StringComparison.OrdinalIgnoreCase)))
                    {
                        item.CoverImageUrl = $"/api/proxy-image?url={Uri.EscapeDataString(item.CoverImageUrl)}";
                    }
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
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                await ctx.Response.WriteAsync(vtt, ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsync(ex.Message);
            }
        });

        app.MapGet("/api/proxy-image", async (string? url, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var imgUri))
                return Results.BadRequest();

            using var reqMsg = new HttpRequestMessage(HttpMethod.Get, imgUri);
            reqMsg.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            reqMsg.Headers.TryAddWithoutValidation("Referer", $"{imgUri.Scheme}://{imgUri.Authority}/");

            using var resp = await _http.SendAsync(reqMsg, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            if (!resp.IsSuccessStatusCode)
            {
                return Results.StatusCode((int)resp.StatusCode);
            }

            ctx.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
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

        var deployed = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(deployed);
        return deployed;
    }

    public async ValueTask DisposeAsync()
    {
        await Streamer.DisposeAsync();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        _http.Dispose();
    }
}
