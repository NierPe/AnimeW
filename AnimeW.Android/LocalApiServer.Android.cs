using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using AnimeW.Models;
using AnimeW.Services;

namespace AnimeW.Server;

public enum DownloadAccessDecision
{
    Proceed,
    Deferred,
    Cancelled
}

/// <summary>
/// Descarga pendiente de permiso: se guarda en disco para sobrevivir si Android
/// mata el proceso al cambiar MANAGE_EXTERNAL_STORAGE.
/// </summary>
public sealed class PendingDownloadPayload
{
    public bool IsBatch { get; set; }
    public StartStreamRequest? Item { get; set; }
    public List<StartStreamRequest>? Items { get; set; }
}

public sealed partial class LocalApiServer
{
    private static readonly JsonSerializerOptions AndroidJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private TcpListener? _tcpListener;
    private CancellationTokenSource? _listenerCts;
    private Task? _listenerLoopTask;
    private string _wwwrootPath = string.Empty;
    public Action<string>? OpenDownloadsFolder { get; set; }

    /// <summary>
    /// Hook de plataforma: pide el acceso a Descargas antes de iniciar una descarga.
    /// Recibe el pedido serializado para poder guardarlo si el usuario va a Ajustes.
    /// </summary>
    public Func<string, Task<DownloadAccessDecision>>? EnsureDownloadsAccessAsync { get; set; }

    /// <summary>
    /// Encola una descarga que quedó pendiente de permiso. Devuelve false si el
    /// payload no es válido.
    /// </summary>
    public bool ResumePendingDownload(string json)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<PendingDownloadPayload>(json, AndroidJsonOptions);
            if (payload is null)
            {
                return false;
            }

            if (payload.IsBatch)
            {
                if (payload.Items is not { Count: > 0 })
                {
                    return false;
                }

                Streamer.EnqueueDownloadBatch(payload.Items);
                return true;
            }

            if (payload.Item is null)
            {
                return false;
            }

            Streamer.EnqueueDownload(payload.Item);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        _wwwrootPath = ResolveWwwRootPath();

        _tcpListener = new TcpListener(IPAddress.Loopback, 0);
        _tcpListener.Start();
        Port = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        _listenerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listenerLoopTask = Task.Run(() => AcceptLoopAsync(_listenerCts.Token), _listenerCts.Token);

        Streamer.SetServerPort(Port);
        Telegram.SetServerPort(Port);
        Streamer.WarmUpEngineInBackground();
        return Task.CompletedTask;
    }

    private async Task StopAndroidListenerAsync()
    {
        try { _listenerCts?.Cancel(); } catch { }
        try { _tcpListener?.Stop(); } catch { }
        if (_listenerLoopTask is not null)
        {
            try { await _listenerLoopTask.ConfigureAwait(false); } catch { }
        }
        _listenerCts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _tcpListener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _tcpListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        client.NoDelay = true;
                        await using var netStream = client.GetStream();
                        await HandleTcpClientAsync(netStream, ct).ConfigureAwait(false);
                        await netStream.FlushAsync(ct).ConfigureAwait(false);
                        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }
                    catch
                    {
                        // Conexión abortada por el cliente (ej. seek de video o pestaña cerrada)
                    }
                }
            }, ct);
        }
    }

    private sealed class SimpleHttpRequest
    {
        public string Method { get; init; } = "GET";
        public string Path { get; init; } = "/";
        public Dictionary<string, string> Query { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = [];
    }

    private static async Task<SimpleHttpRequest?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
    {
        var headerBuf = new List<byte>(2048);
        var single = new byte[1];
        var matched = 0;

        while (headerBuf.Count < 65536)
        {
            var read = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) return null;
            var b = single[0];
            headerBuf.Add(b);

            if ((matched == 0 && b == '\r') ||
                (matched == 1 && b == '\n') ||
                (matched == 2 && b == '\r') ||
                (matched == 3 && b == '\n'))
            {
                matched++;
                if (matched == 4) break;
            }
            else
            {
                matched = b == '\r' ? 1 : 0;
            }
        }

        if (matched < 4) return null;

        var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var firstParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (firstParts.Length < 2) return null;

        var method = firstParts[0].ToUpperInvariant();
        var rawTarget = firstParts[1];
        var qIdx = rawTarget.IndexOf('?');
        var rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var rawQuery = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

        var queryDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(rawQuery))
        {
            var parsedQs = HttpUtility.ParseQueryString(rawQuery);
            foreach (var key in parsedQs.AllKeys)
            {
                if (!string.IsNullOrEmpty(key))
                    queryDict[key] = parsedQs[key] ?? string.Empty;
            }
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                var k = lines[i][..colon].Trim();
                var v = lines[i][(colon + 1)..].Trim();
                headers[k] = v;
            }
        }

        var bodyBytes = Array.Empty<byte>();
        if (headers.TryGetValue("Transfer-Encoding", out var teStr) &&
            teStr.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            const int maxChunkedBody = 10 * 1024 * 1024;
            using var ms = new MemoryStream();
            while (true)
            {
                var sizeLine = await ReadAsciiLineAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(sizeLine)) break;
                var semi = sizeLine.IndexOf(';');
                var hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
                if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkLen) || chunkLen <= 0)
                {
                    await ReadAsciiLineAsync(stream, ct).ConfigureAwait(false);
                    break;
                }
                // Un chunked sin tope permitía agotar la memoria del proceso.
                if (chunkLen > maxChunkedBody - ms.Length)
                {
                    break;
                }
                var chunk = new byte[chunkLen];
                var off = 0;
                while (off < chunkLen)
                {
                    var r = await stream.ReadAsync(chunk.AsMemory(off, chunkLen - off), ct).ConfigureAwait(false);
                    if (r <= 0) break;
                    off += r;
                }
                ms.Write(chunk, 0, off);
                await ReadAsciiLineAsync(stream, ct).ConfigureAwait(false); // trailing CRLF
            }
            bodyBytes = ms.ToArray();
        }
        else if (headers.TryGetValue("Content-Length", out var clStr) &&
            int.TryParse(clStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLen) &&
            contentLen > 0 && contentLen <= 10 * 1024 * 1024)
        {
            bodyBytes = new byte[contentLen];
            var offset = 0;
            while (offset < contentLen)
            {
                var r = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLen - offset), ct).ConfigureAwait(false);
                if (r <= 0) break;
                offset += r;
            }
        }

        return new SimpleHttpRequest
        {
            Method = method,
            Path = Uri.UnescapeDataString(rawPath),
            Query = queryDict,
            Headers = headers,
            Body = bodyBytes
        };
    }

    private static async Task<string?> ReadAsciiLineAsync(Stream stream, CancellationToken ct)
    {
        var buf = new List<byte>(64);
        var single = new byte[1];
        while (buf.Count < 4096)
        {
            var r = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (r == 0) return buf.Count > 0 ? Encoding.ASCII.GetString(buf.ToArray()).TrimEnd('\r') : null;
            if (single[0] == '\n') break;
            buf.Add(single[0]);
        }
        return Encoding.ASCII.GetString(buf.ToArray()).TrimEnd('\r');
    }

    private static async Task WriteHttpHeadersAsync(
        Stream stream,
        int statusCode,
        string contentType,
        long? contentLength = null,
        string? contentRange = null,
        string? cacheControl = "no-store",
        bool acceptRanges = false,
        CancellationToken ct = default)
    {
        var reason = statusCode switch
        {
            200 => "OK",
            202 => "Accepted",
            204 => "No Content",
            206 => "Partial Content",
            400 => "Bad Request",
            404 => "Not Found",
            409 => "Conflict",
            416 => "Range Not Satisfiable",
            503 => "Service Unavailable",
            _ => "Server Error"
        };

        var sb = new StringBuilder(320);
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        if (!string.IsNullOrWhiteSpace(contentType))
            sb.Append($"Content-Type: {contentType}\r\n");
        if (contentLength.HasValue)
            sb.Append($"Content-Length: {contentLength.Value}\r\n");
        if (acceptRanges)
            sb.Append("Accept-Ranges: bytes\r\n");
        if (!string.IsNullOrWhiteSpace(contentRange))
            sb.Append($"Content-Range: {contentRange}\r\n");
        if (!string.IsNullOrWhiteSpace(cacheControl))
            sb.Append($"Cache-Control: {cacheControl}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, HEAD, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Range, Content-Type, Authorization\r\n");
        sb.Append("Access-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges\r\n");
        sb.Append("Connection: close\r\n\r\n");

        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync<T>(Stream stream, T data, int statusCode = 200, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(data, AndroidJsonOptions);
        await WriteHttpHeadersAsync(stream, statusCode, "application/json; charset=utf-8", payload.Length, ct: ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
    }

    private static T? ParseJson<T>(SimpleHttpRequest req)
    {
        if (req.Body.Length == 0) return default;
        return JsonSerializer.Deserialize<T>(req.Body, AndroidJsonOptions);
    }

    private async Task HandleTcpClientAsync(Stream outStream, CancellationToken ct)
    {
        var req = await ReadHttpRequestAsync(outStream, ct).ConfigureAwait(false);
        if (req is null) return;

        var path = req.Path;
        var method = req.Method;

        if (method == "OPTIONS")
        {
            await WriteHttpHeadersAsync(outStream, 204, string.Empty, 0, ct: ct).ConfigureAwait(false);
            return;
        }

        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            await ServeStaticAsync(path, method == "HEAD", outStream, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && (path == "/api/config" || path == "/api/config/export"))
        {
            await WriteJsonAsync(outStream, await Store.GetConfigAsync(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/import")
        {
            var imported = ParseJson<AppConfig>(req);
            if (imported is null)
            {
                await WriteJsonAsync(outStream, new { error = "Respaldo JSON inválido." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.ImportConfigAsync(imported), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/enhancements")
        {
            var body = ParseJson<UpdatePlayerEnhancementsRequest>(req);
            if (body is null)
            {
                await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.UpdatePlayerEnhancementsAsync(body), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/cache/cleanup")
        {
            var body = ParseJson<UpdateCacheCleanupRequest>(req);
            await WriteJsonAsync(outStream, await Store.UpdateCacheCleanupSettingsAsync(body?.AutoCleanWatchedDays ?? 0), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/cache/cleanup/run")
        {
            var deleted = await Store.RunAutoCleanWatchedOfflineAsync();
            await WriteJsonAsync(outStream, new { deleted }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/downloads/protect")
        {
            var body = ParseJson<ToggleProtectOfflineRequest>(req);
            await WriteJsonAsync(outStream, await Store.ToggleProtectOfflineFileAsync(body?.FileName ?? string.Empty), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/scrapers")
        {
            await WriteJsonAsync(outStream, new
            {
                directory = ModularScrapers.ScrapersDirectory,
                scrapers = ModularScrapers.ListScrapers()
            }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/scrapers")
        {
            var def = ParseJson<ModularScraperDefinition>(req);
            if (def is null || string.IsNullOrWhiteSpace(def.Name) || string.IsNullOrWhiteSpace(def.ItemRegex))
            {
                await WriteJsonAsync(outStream, new { error = "Nombre e ItemRegex son obligatorios." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await ModularScrapers.SaveScraperAsync(def), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/scrapers/reload")
        {
            var list = ModularScrapers.Reload();
            await WriteJsonAsync(outStream, new { count = list.Count, scrapers = list }, ct: ct);
            return;
        }

        if (method == "DELETE" && path.StartsWith("/api/scrapers/", StringComparison.Ordinal))
        {
            var id = path["/api/scrapers/".Length..];
            var ok = ModularScrapers.DeleteScraper(id);
            if (ok) await WriteJsonAsync(outStream, new { ok = true }, ct: ct);
            else await WriteJsonAsync(outStream, new { error = "Scraper no encontrado." }, 404, ct);
            return;
        }

        if (method == "POST" && path == "/api/playlists")
        {
            var body = ParseJson<CreatePlaylistRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.Name))
            {
                await WriteJsonAsync(outStream, new { error = "El nombre de la lista es obligatorio." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.CreatePlaylistAsync(body.Name, body.Description), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/playlists/items")
        {
            var body = ParseJson<PlaylistItemRequest>(req);
            if (body is null || body.Item is null)
            {
                await WriteJsonAsync(outStream, new { error = "Elemento de lista inválido." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.AddToPlaylistAsync(body.PlaylistId, body.Item), ct: ct);
            return;
        }

        if (method == "DELETE" && path.StartsWith("/api/playlists/", StringComparison.Ordinal))
        {
            var rest = path["/api/playlists/".Length..];
            if (rest.EndsWith("/items", StringComparison.Ordinal))
            {
                var id = rest[..^"/items".Length];
                req.Query.TryGetValue("animeTitle", out var animeTitle);
                await WriteJsonAsync(outStream, await Store.RemoveFromPlaylistAsync(id, animeTitle ?? string.Empty), ct: ct);
            }
            else
            {
                await WriteJsonAsync(outStream, await Store.DeletePlaylistAsync(rest), ct: ct);
            }
            return;
        }

        if (method == "GET" && path == "/api/catalog/alphabetical")
        {
            try
            {
                req.Query.TryGetValue("letter", out var letter);
                req.Query.TryGetValue("q", out var q);
                req.Query.TryGetValue("sourceUrl", out var sourceUrl);
                int? page = req.Query.TryGetValue("page", out var pStr) && int.TryParse(pStr, out var pv) ? pv : null;
                int? pageSize = req.Query.TryGetValue("pageSize", out var psStr) && int.TryParse(psStr, out var psv) ? psv : null;

                var payload = await BuildAlphabeticalCatalogResponseAsync(letter, q, sourceUrl, page, pageSize, ct);
                await WriteJsonAsync(outStream, payload, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "GET" && path == "/api/remote/info")
        {
            await WriteJsonAsync(outStream, new { supported = false }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/telegram/backup")
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                var ok = await Telegram.UploadBackupToSavedMessagesAsync(json, ct);
                if (!ok)
                {
                    await WriteJsonAsync(outStream, new { error = "Telegram no está conectado." }, 400, ct);
                    return;
                }
                var updated = await Store.UpdateTelegramBackupSettingsAsync(cfg.AutoTelegramBackupEnabled, DateTimeOffset.UtcNow);
                await WriteJsonAsync(outStream, new { ok = true, lastBackupAt = updated.LastTelegramBackupAt }, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/telegram/restore")
        {
            try
            {
                var json = await Telegram.DownloadLatestBackupFromSavedMessagesAsync(ct);
                if (string.IsNullOrWhiteSpace(json))
                {
                    await WriteJsonAsync(outStream, new { error = "No se encontró ningún respaldo 'animew-backup.json' en Mensajes Guardados." }, 404, ct);
                    return;
                }
                var imported = JsonSerializer.Deserialize<AppConfig>(json, AndroidJsonOptions);
                if (imported is null)
                {
                    await WriteJsonAsync(outStream, new { error = "El respaldo descargado no es válido." }, 400, ct);
                    return;
                }
                var cfg = await Store.ImportConfigAsync(imported);
                await WriteJsonAsync(outStream, new { ok = true, config = cfg }, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/telegram/backup-settings")
        {
            var body = ParseJson<UpdateTelegramBackupSettingsRequest>(req);
            await WriteJsonAsync(outStream, await Store.UpdateTelegramBackupSettingsAsync(body?.AutoTelegramBackupEnabled ?? false), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/sources")
        {
            var body = ParseJson<AddSourceRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.Url))
            {
                await WriteJsonAsync(outStream, new { error = "La URL es obligatoria." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.AddOrUpdateSourceAsync(body.Name, body.Url), ct: ct);
            return;
        }

        if (method == "DELETE" && path.StartsWith("/api/config/sources/", StringComparison.Ordinal))
        {
            var id = path["/api/config/sources/".Length..];
            await WriteJsonAsync(outStream, await Store.RemoveSourceAsync(id), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/engine")
        {
            var body = ParseJson<UpdateEngineSettingsRequest>(req);
            var cfg = await Store.UpdateEngineSettingsAsync(body?.TorrentProfile ?? "ultra-fast", body?.MaxCacheSizeGb ?? 6);
            Store.EnforceCacheQuotaInBackground(Streamer.ActiveSessionId);
            await WriteJsonAsync(outStream, cfg, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/app/info")
        {
            await WriteJsonAsync(outStream, new { version = Services.AutoUpdateService.CurrentVersion }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/updater")
        {
            var body = ParseJson<UpdateAutoUpdaterSettingsRequest>(req);
            await WriteJsonAsync(outStream, await Store.UpdateAutoUpdateSettingsAsync(body?.AutoUpdateEnabled ?? false, body?.UpdateFolderUrl), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/welcome-seen")
        {
            await WriteJsonAsync(outStream, await Store.MarkWelcomeSeenAsync(), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/update/pending")
        {
            await WriteJsonAsync(outStream, Updater.PendingUpdateResult ?? new UpdateCheckResult(false, Services.AutoUpdateService.CurrentVersion, null, string.Empty), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/update/progress")
        {
            await WriteJsonAsync(outStream, Updater.GetDownloadProgress(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/update/check")
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? Services.AutoUpdateService.DefaultGitHubRepoUrl
                    : cfg.UpdateFolderUrl;
                var res = await Updater.CheckForUpdateAsync(url, ct);
                await WriteJsonAsync(outStream, res, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new UpdateCheckResult(false, Services.AutoUpdateService.CurrentVersion, null, $"Error al comprobar: {ex.Message}"), 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/update/install")
        {
            try
            {
                var cfg = await Store.GetConfigAsync();
                var url = string.IsNullOrWhiteSpace(cfg.UpdateFolderUrl)
                    ? Services.AutoUpdateService.DefaultGitHubRepoUrl
                    : cfg.UpdateFolderUrl;
                var res = await Updater.ApplyPendingUpdateAsync(url, ct);
                await WriteJsonAsync(outStream, res, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new UpdateCheckResult(false, Services.AutoUpdateService.CurrentVersion, null, $"Error al instalar: {ex.Message}"), 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/config/downloads-dir")
        {
            var body = ParseJson<UpdateDownloadsDirRequest>(req);
            var cfg = await Store.UpdateDownloadsDirectoryAsync(body?.Directory);
            await WriteJsonAsync(outStream, new { config = cfg, effectiveDir = Store.DownloadsDirectory }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/downloads-dir/pick")
        {
            await WriteJsonAsync(outStream, new { cancelled = true, directory = (string?)null }, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/schedule")
        {
            try
            {
                var items = await Artwork.GetWeeklyScheduleAsync(ct);
                await WriteJsonAsync(outStream, new { items }, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "GET" && path == "/api/catalog/chronological")
        {
            try
            {
                req.Query.TryGetValue("page", out var pageStr);
                req.Query.TryGetValue("perPage", out var perPageStr);
                var page = int.TryParse(pageStr, out var p) ? p : 1;
                var perPage = int.TryParse(perPageStr, out var pp) ? pp : 24;
                var result = await Artwork.GetChronologicalAnimeAv1Async(Discovery.AnimeAv1, page, perPage, ct);
                await WriteJsonAsync(outStream, result, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/library/toggle")
        {
            var item = ParseJson<LibraryAnimeItem>(req);
            if (item is null || string.IsNullOrWhiteSpace(item.AnimeTitle))
            {
                await WriteJsonAsync(outStream, new { error = "Nombre de anime requerido." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.ToggleLibraryAnimeAsync(item), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/library/status")
        {
            var body = ParseJson<UpdateLibraryStatusRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.AnimeTitle))
            {
                await WriteJsonAsync(outStream, new { error = "Nombre de anime requerido." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.UpdateLibraryStatusAsync(body.AnimeTitle, body.Status), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/history/watched")
        {
            var body = ParseJson<ToggleWatchedEpisodeRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.AnimeTitle))
            {
                await WriteJsonAsync(outStream, new { error = "Nombre de anime requerido." }, 400, ct);
                return;
            }
            await WriteJsonAsync(outStream, await Store.ToggleWatchedEpisodeAsync(body.AnimeTitle, body.EpisodeTag), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/lan/info")
        {
            var urls = LanQrHelper.GetLocalLanUrls(Port);
            await WriteJsonAsync(outStream, new { port = Port, urls }, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/lan/qr.svg")
        {
            req.Query.TryGetValue("text", out var text);
            var target = string.IsNullOrWhiteSpace(text)
                ? LanQrHelper.GetLocalLanUrls(Port).First()
                : text;
            var svgBytes = Encoding.UTF8.GetBytes(LanQrHelper.GenerateSvg(target));
            await WriteHttpHeadersAsync(outStream, 200, "image/svg+xml; charset=utf-8", svgBytes.Length, ct: ct);
            await outStream.WriteAsync(svgBytes, ct);
            return;
        }

        if (method == "DELETE" && path.StartsWith("/api/history/", StringComparison.Ordinal))
        {
            var key = path["/api/history/".Length..];
            await WriteJsonAsync(outStream, await Store.RemoveWatchHistoryAsync(key), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/downloads")
        {
            Directory.CreateDirectory(Store.DownloadsDirectory);
            var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".avi", ".m4v", ".ts" };
            var files = Directory.EnumerateFiles(Store.DownloadsDirectory)
                .Select(p => new FileInfo(p))
                .Where(f => videoExts.Contains(f.Extension) && f.Length > 0)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new
                {
                    fileName = f.Name,
                    title = Path.GetFileNameWithoutExtension(f.Name),
                    sizeBytes = f.Length,
                    sizeDisplay = FeedDiscoveryService.FormatBytes(f.Length),
                    modifiedAt = f.LastWriteTimeUtc,
                    updatedAt = f.LastWriteTimeUtc,
                    isDownloading = Streamer.IsSavingAsDownload && string.Equals(Streamer.ActiveFileFullPath, f.FullName, StringComparison.OrdinalIgnoreCase)
                })
                .ToList();
            await WriteJsonAsync(outStream, files, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/downloads/play")
        {
            var body = ParseJson<PlayOfflineRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.FileName))
            {
                await WriteJsonAsync(outStream, new { error = "Archivo no especificado." }, 400, ct);
                return;
            }
            var safeName = Path.GetFileName(body.FileName);
            var fullPath = Path.Combine(Store.DownloadsDirectory, safeName);
            if (!File.Exists(fullPath))
            {
                await WriteJsonAsync(outStream, new { error = "El archivo ya no existe." }, 404, ct);
                return;
            }
            await Streamer.StartOfflineFileSessionAsync(fullPath, Path.GetFileNameWithoutExtension(safeName));
            await WriteJsonAsync(outStream, Streamer.GetStatus(), ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/downloads/queue")
        {
            await WriteJsonAsync(outStream, Streamer.GetDownloadQueueSnapshot(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/downloads/start")
        {
            try
            {
                var body = ParseJson<StartStreamRequest>(req);
                if (body is null) { await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct); return; }

                if (EnsureDownloadsAccessAsync is not null)
                {
                    var gateJson = JsonSerializer.Serialize(
                        new PendingDownloadPayload { Item = body }, AndroidJsonOptions);
                    var decision = await EnsureDownloadsAccessAsync(gateJson);
                    if (decision == DownloadAccessDecision.Deferred)
                    {
                        await WriteJsonAsync(outStream, new
                        {
                            queuedForPermission = true,
                            message = "El capítulo se descargará cuando concedas el permiso."
                        }, 202, ct: ct);
                        return;
                    }
                    if (decision == DownloadAccessDecision.Cancelled)
                    {
                        await WriteJsonAsync(outStream, new
                        {
                            error = "Descarga cancelada: falta el permiso de almacenamiento.",
                            requiresStoragePermission = true
                        }, 409, ct: ct);
                        return;
                    }
                }

                await WriteJsonAsync(outStream, Streamer.EnqueueDownload(body), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/downloads/enqueue-batch")
        {
            try
            {
                var body = ParseJson<EnqueueBatchDownloadRequest>(req);
                if (body?.Items is null) { await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct); return; }

                if (EnsureDownloadsAccessAsync is not null)
                {
                    var gateJson = JsonSerializer.Serialize(
                        new PendingDownloadPayload { IsBatch = true, Items = body.Items }, AndroidJsonOptions);
                    var decision = await EnsureDownloadsAccessAsync(gateJson);
                    if (decision == DownloadAccessDecision.Deferred)
                    {
                        await WriteJsonAsync(outStream, new
                        {
                            queuedForPermission = true,
                            message = "La temporada se descargará cuando concedas el permiso."
                        }, 202, ct: ct);
                        return;
                    }
                    if (decision == DownloadAccessDecision.Cancelled)
                    {
                        await WriteJsonAsync(outStream, new
                        {
                            error = "Descarga cancelada: falta el permiso de almacenamiento.",
                            requiresStoragePermission = true
                        }, 409, ct: ct);
                        return;
                    }
                }

                await WriteJsonAsync(outStream, Streamer.EnqueueDownloadBatch(body.Items), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/downloads/cancel")
        {
            CancelDownloadRequest? body = null;
            try { body = ParseJson<CancelDownloadRequest>(req); } catch { }
            var snap = await Streamer.CancelDownloadAsync(body?.Id, body?.Title);
            await WriteJsonAsync(outStream, new { ok = true, queue = snap }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/downloads/open-folder")
        {
            Directory.CreateDirectory(Store.DownloadsDirectory);
            OpenDownloadsFolder?.Invoke(Store.DownloadsDirectory);
            await WriteJsonAsync(outStream, new { ok = true, directory = Store.DownloadsDirectory }, ct: ct);
            return;
        }

        if ((method == "POST" && path == "/api/downloads/delete") || (method == "DELETE" && path == "/api/downloads"))
        {
            string? rawName = null;
            if (method == "POST")
            {
                rawName = ParseJson<PlayOfflineRequest>(req)?.FileName;
            }
            else
            {
                req.Query.TryGetValue("fileName", out rawName);
            }
            if (string.IsNullOrWhiteSpace(rawName))
            {
                await WriteJsonAsync(outStream, new { error = "Nombre de archivo requerido." }, 400, ct);
                return;
            }
            var safeName = Path.GetFileName(Uri.UnescapeDataString(rawName));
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
                        await Task.Delay(180, ct);
                    }
                }
            }
            await WriteJsonAsync(outStream, new { ok = true, exists = File.Exists(fullPath) }, ct: ct);
            return;
        }

        if (method == "GET" && (path == "/api/video/storyboard" || path == "/api/video/storyboard-image" || path == "/api/video/probe"))
        {
            await WriteJsonAsync(outStream, new { error = "No disponible en Android." }, 404, ct);
            return;
        }

        if (method == "GET" && path == "/api/tools/status")
        {
            await WriteJsonAsync(outStream, new { hasFfmpeg = false }, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/artwork/suggest")
        {
            req.Query.TryGetValue("q", out var q);
            if (string.IsNullOrWhiteSpace(q))
            {
                await WriteJsonAsync(outStream, Array.Empty<AnimeArtworkInfo>(), ct: ct);
                return;
            }
            await WriteJsonAsync(outStream, await Artwork.SuggestAnimeAsync(q, ct), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/anime/hero-banners")
        {
            try
            {
                var body = ParseJson<ResolveHeroBannersRequest>(req);
                var banners = await Artwork.ResolveHeroBannersHdAsync(body?.Titles ?? [], ct);
                await WriteJsonAsync(outStream, new { banners }, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/anime/episodes")
        {
            try
            {
                var body = ParseJson<FetchAnimeEpisodesRequest>(req);
                if (body is null)
                {
                    await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct);
                    return;
                }

                var cacheKey = $"ep|{body.WebStreamPageUrl?.Trim()}|{body.SourceUrl?.Trim()}|{body.AnimeTitle?.Trim()}";
                if (_catalogCache.TryGetValue(cacheKey, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.CachedAt).TotalMinutes < 5)
                {
                    Artwork.ApplyCachedArtwork(cached.Data.Items);
                    await WriteJsonAsync(outStream, new { items = cached.Data.Items }, ct: ct);
                    return;
                }

                var items = await Discovery.FetchAnimeEpisodesFastAsync(
                    body.WebStreamPageUrl,
                    body.SourceUrl,
                    body.AnimeTitle,
                    body.CoverImageUrl,
                    ct);

                Artwork.ApplyCachedArtwork(items);
                if (items.Count > 0)
                {
                    _catalogCache[cacheKey] = (DateTimeOffset.UtcNow, new CatalogResponse
                    {
                        SourceUrl = body.WebStreamPageUrl ?? body.SourceUrl ?? string.Empty,
                        SourceType = "episodes",
                        FeedTitle = body.AnimeTitle ?? string.Empty,
                        Items = items
                    });
                }

                await WriteJsonAsync(outStream, new { items }, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/config/use-all")
        {
            await Store.SaveLastSourceAsync("all");
            await WriteJsonAsync(outStream, await Store.GetConfigAsync(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/config/sources/select")
        {
            var body = ParseJson<SelectSourceRequest>(req);
            if (body is null || string.IsNullOrWhiteSpace(body.Url))
            {
                await WriteJsonAsync(outStream, new { error = "Se requiere la URL de la fuente." }, 400, ct);
                return;
            }
            await Store.SaveLastSourceAsync(body.Url.Trim());
            await WriteJsonAsync(outStream, await Store.GetConfigAsync(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/catalog/fetch")
        {
            try
            {
                var body = ParseJson<FetchCatalogRequest>(req);
                if (body is null)
                {
                    await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct);
                    return;
                }
                var cacheKey = $"{body.Url?.Trim()}|{body.Query?.Trim()}|{body.Genre?.Trim()}|{body.Page}|{body.ForceLightweight}|{body.SortMode}";
                if (_catalogCache.TryGetValue(cacheKey, out var cached) &&
                    (DateTimeOffset.UtcNow - cached.CachedAt).TotalSeconds < 45)
                {
                    Artwork.ApplyCachedArtwork(cached.Data.Items);
                    if (!string.Equals(body.Url, "all", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(body.Url))
                    {
                        await Store.SaveLastSourceAsync(body.Url);
                    }
                    await WriteJsonAsync(outStream, cached.Data, ct: ct);
                    return;
                }
                CatalogResponse result;
                if (string.Equals(body.Url, "all", StringComparison.OrdinalIgnoreCase))
                {
                    var cfg = await Store.GetConfigAsync();
                    var sources = cfg.SavedSources.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
                    if (sources.Count == 0)
                    {
                        await WriteJsonAsync(outStream, new { error = "No hay fuentes guardadas." }, 400, ct);
                        return;
                    }
                    var tasks = sources.Select(async s =>
                    {
                        try { return await Discovery.FetchCatalogAsync(s.Url, body.Query, body.ForceLightweight, body.SortMode, body.Genre, body.Page, ct); }
                        catch { return null; }
                    }).ToArray();
                    var responses = (await Task.WhenAll(tasks)).Where(r => r is not null).ToList()!;
                    var rawMerged = new List<CatalogItem>();
                    var maxLen = responses.Count > 0 ? responses.Max(r => r!.Items.Count) : 0;
                    for (var i = 0; i < maxLen; i++)
                        foreach (var r in responses)
                            if (i < r!.Items.Count) rawMerged.Add(r.Items[i]);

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
                    var label = !string.IsNullOrWhiteSpace(body.Genre)
                        ? $"Género: {body.Genre} · {names}"
                        : string.IsNullOrWhiteSpace(body.Query) ? $"Todas las fuentes ({names})" : $"\"{body.Query}\" · {names}";
                    result = new CatalogResponse
                    {
                        SourceUrl = "all",
                        SourceType = "multi",
                        FeedTitle = label,
                        AppliedQuery = body.Query?.Trim() ?? string.Empty,
                        LightweightMode = body.ForceLightweight,
                        Items = merged
                    };
                }
                else
                {
                    var targetSourceUrl = body.Url ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(targetSourceUrl))
                        await Store.SaveLastSourceAsync(targetSourceUrl);
                    result = await Discovery.FetchCatalogAsync(targetSourceUrl, body.Query, body.ForceLightweight, body.SortMode, body.Genre, body.Page, ct);
                }

                await EnrichAndProxyCoversAsync(result.Items, ct);
                if (result.Items.Count > 0)
                {
                    _catalogCache[cacheKey] = (DateTimeOffset.UtcNow, result);
                }
                await WriteJsonAsync(outStream, result, ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/session/prefetch")
        {
            var body = ParseJson<StartStreamRequest>(req);
            if (body is not null)
                await Streamer.PrefetchTorrentAsync(body.TorrentUrl, ct);
            await WriteJsonAsync(outStream, new { ok = true }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/session/start")
        {
            try
            {
                var body = ParseJson<StartStreamRequest>(req);
                if (body is null) { await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct); return; }
                await WriteJsonAsync(outStream, await Streamer.StartSessionAsync(body, ct), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/session/select-file")
        {
            try
            {
                var body = ParseJson<SelectFileRequest>(req);
                await WriteJsonAsync(outStream, await Streamer.SelectFileAsync(body?.FileIndex ?? 0, ct), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "GET" && path == "/api/session/status")
        {
            await WriteJsonAsync(outStream, Streamer.GetStatus(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/session/stop")
        {
            await Streamer.StopSessionAsync();
            await WriteJsonAsync(outStream, new { ok = true }, ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/session/open-external")
        {
            var cfg = await Store.GetConfigAsync();
            var opened = Streamer.OpenInExternalPlayer(cfg.CustomPlayerPath);
            if (opened) await WriteJsonAsync(outStream, new { ok = true }, ct: ct);
            else await WriteJsonAsync(outStream, new { error = "El stream aún no está listo." }, 400, ct);
            return;
        }

        if (method == "GET" && path.StartsWith("/api/subtitles/", StringComparison.Ordinal) && path.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
        {
            var segs = path["/api/subtitles/".Length..^4].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && int.TryParse(segs[1], out var subIndex))
            {
                try
                {
                    var vtt = await Streamer.ReadSubtitleAsWebVttAsync(subIndex, ct);
                    var vttBytes = Encoding.UTF8.GetBytes(vtt);
                    await WriteHttpHeadersAsync(outStream, 200, "text/vtt; charset=utf-8", vttBytes.Length, ct: ct);
                    await outStream.WriteAsync(vttBytes, ct);
                    return;
                }
                catch
                {
                }
            }
            await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/telegram/status")
        {
            await WriteJsonAsync(outStream, await Telegram.GetStatusAsync(), ct: ct);
            return;
        }

        if (method == "POST" && path == "/api/telegram/login")
        {
            try
            {
                var body = ParseJson<TelegramLoginRequest>(req);
                if (body is null) { await WriteJsonAsync(outStream, new { error = "Petición inválida." }, 400, ct); return; }
                await WriteJsonAsync(outStream, await Telegram.ConfigureAndStartLoginAsync(body.ApiId, body.ApiHash, body.PhoneNumber), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/telegram/verify")
        {
            try
            {
                var body = ParseJson<TelegramVerifyRequest>(req);
                await WriteJsonAsync(outStream, await Telegram.SubmitVerificationAsync(body?.Value ?? string.Empty), ct: ct);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(outStream, new { error = ex.Message }, 400, ct);
            }
            return;
        }

        if (method == "POST" && path == "/api/telegram/logout")
        {
            await WriteJsonAsync(outStream, await Telegram.LogoutAsync(), ct: ct);
            return;
        }

        if ((method == "GET" || method == "HEAD") && path.StartsWith("/api/telegram/stream/", StringComparison.Ordinal))
        {
            var segs = path["/api/telegram/stream/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && long.TryParse(segs[0], out var chatId) && int.TryParse(segs[1], out var msgId))
            {
                req.Headers.TryGetValue("Range", out var rangeVal);
                await Telegram.HandleStreamCoreAsync(
                    chatId,
                    msgId,
                    rangeVal,
                    method == "HEAD",
                    (statusCode, contentType, contentLength, contentRange) =>
                        WriteHttpHeadersAsync(outStream, statusCode, contentType ?? "video/mp4", contentLength, contentRange, acceptRanges: true, ct: ct),
                    outStream,
                    ct);
                return;
            }
            await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
            return;
        }

        if (method == "GET" && path == "/api/proxy-image")
        {
            req.Query.TryGetValue("url", out var imgUrl);
            var cached = await GetOrFetchProxyImageAsync(imgUrl, ct);
            if (cached is null)
            {
                await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                return;
            }
            await WriteHttpHeadersAsync(outStream, 200, cached.Value.ContentType, cached.Value.Bytes.Length, cacheControl: "public, max-age=86400", ct: ct);
            await outStream.WriteAsync(cached.Value.Bytes, ct);
            return;
        }

        if ((method == "GET" || method == "HEAD") && path.StartsWith("/api/hls-local/", StringComparison.Ordinal))
        {
            var rest = path["/api/hls-local/".Length..];
            var slash = rest.IndexOf('/');
            var hlsSessionId = slash >= 0 ? rest[..slash] : rest;
            var sub = slash >= 0 ? rest[(slash + 1)..] : string.Empty;
            var hls = Streamer.GetHlsSession(hlsSessionId);
            if (hls is null)
            {
                await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                return;
            }

            if (sub.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var playlist = await hls.GetPlaylistAsync(sub, ct);
                if (playlist is null)
                {
                    await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                    return;
                }

                var playlistBytes = Encoding.UTF8.GetBytes(playlist);
                await WriteHttpHeadersAsync(outStream, 200, "application/vnd.apple.mpegurl", playlistBytes.Length, ct: ct);
                if (method != "HEAD")
                {
                    await outStream.WriteAsync(playlistBytes, ct);
                }
                return;
            }

            var hlsParts = sub.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (hlsParts.Length == 3 &&
                string.Equals(hlsParts[1], "seg", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(hlsParts[2], out var hlsSegmentIndex))
            {
                var segmentPath = await hls.EnsureSegmentAsync(hlsParts[0], hlsSegmentIndex, ct);
                if (segmentPath is null)
                {
                    await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                    return;
                }
                await ServeRangeFileAsync(segmentPath, method == "HEAD", req, outStream, ct);
                return;
            }

            if (hlsParts.Length == 2 && string.Equals(hlsParts[1], "init", StringComparison.OrdinalIgnoreCase))
            {
                var initPath = await hls.EnsureInitAsync(hlsParts[0], ct);
                if (initPath is null)
                {
                    await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                    return;
                }
                await ServeRangeFileAsync(initPath, method == "HEAD", req, outStream, ct);
                return;
            }

            await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
            return;
        }

        if ((method == "GET" || method == "HEAD") && path.StartsWith("/api/proxy-stream/", StringComparison.Ordinal))
        {
            var (targetUrl, referer) = Streamer.GetDirectStreamTarget();
            if (string.IsNullOrWhiteSpace(targetUrl))
            {
                await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
                return;
            }

            if (File.Exists(targetUrl))
            {
                await ServeRangeFileAsync(targetUrl, method == "HEAD", req, outStream, ct);
                return;
            }

            await ProxyAndroidStreamWithHlsAsync(targetUrl, referer, method == "HEAD", req, outStream, ct);
            return;
        }

        if ((method == "GET" || method == "HEAD") && path == "/api/proxy-hls")
        {
            req.Query.TryGetValue("url", out var hlsUrl);
            req.Query.TryGetValue("refUrl", out var refUrl);
            if (string.IsNullOrWhiteSpace(hlsUrl) || !Uri.TryCreate(hlsUrl, UriKind.Absolute, out _))
            {
                await WriteHttpHeadersAsync(outStream, 400, "text/plain", 0, ct: ct);
                return;
            }
            await ProxyAndroidStreamWithHlsAsync(hlsUrl, refUrl, method == "HEAD", req, outStream, ct);
            return;
        }

        if ((method == "GET" || method == "HEAD") && path.StartsWith("/api/stream/", StringComparison.Ordinal))
        {
            var segs = path["/api/stream/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length >= 2 && int.TryParse(segs[1], out var fileIndex))
            {
                (long Length, string MimeType) meta;
                try { meta = Streamer.GetFileMetadata(fileIndex); }
                catch { await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct); return; }

                long start = 0;
                long end = meta.Length - 1;
                var isRange = false;
                if (req.Headers.TryGetValue("Range", out var rangeHeader) &&
                    !string.IsNullOrWhiteSpace(rangeHeader) &&
                    rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var spec = rangeHeader[6..].Split(',')[0].Trim().Split('-');
                    if (spec.Length == 2 && long.TryParse(spec[0], out var ps))
                    {
                        start = Math.Clamp(ps, 0, meta.Length - 1);
                        end = long.TryParse(spec[1], out var pe) ? Math.Clamp(pe, start, meta.Length - 1) : meta.Length - 1;
                        isRange = true;
                    }
                }
                var len = end - start + 1;
                var contentRange = isRange ? $"bytes {start}-{end}/{meta.Length}" : null;
                await WriteHttpHeadersAsync(outStream, isRange ? 206 : 200, meta.MimeType, len, contentRange, acceptRanges: true, ct: ct);
                if (method == "HEAD") return;

                const int chunkSize = 256 * 1024;
                var buf = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    var currentOffset = start;
                    var remaining = len;
                    while (remaining > 0 && !ct.IsCancellationRequested)
                    {
                        var toRead = (int)Math.Min(chunkSize, remaining);
                        var bytesRead = await Streamer.ReadStreamChunkAsync(fileIndex, currentOffset, buf, toRead, ct);
                        if (bytesRead <= 0) break;
                        await outStream.WriteAsync(buf.AsMemory(0, bytesRead), ct);
                        currentOffset += bytesRead;
                        remaining -= bytesRead;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
                return;
            }
        }

        await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
    }

    private async Task ProxyAndroidStreamWithHlsAsync(
        string targetUrl,
        string? referer,
        bool isHead,
        SimpleHttpRequest req,
        Stream outStream,
        CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, targetUrl);
        msg.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        if (!string.IsNullOrWhiteSpace(referer))
            msg.Headers.TryAddWithoutValidation("Referer", referer);
        if (req.Headers.TryGetValue("Range", out var rangeVal) && !string.IsNullOrWhiteSpace(rangeVal))
            msg.Headers.TryAddWithoutValidation("Range", rangeVal);

        using var resp = await _streamProxyHttp.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
        var contentType = resp.Content.Headers.ContentType?.ToString() ?? string.Empty;
        var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(targetUrl);
        var isM3u8 = finalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                     contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

        if (isM3u8 && resp.IsSuccessStatusCode)
        {
            if (isHead)
            {
                await WriteHttpHeadersAsync(outStream, 200, "application/vnd.apple.mpegurl", 0, ct: ct);
                return;
            }
            var rawPlaylist = await resp.Content.ReadAsStringAsync(ct);
            var rewritten = RewriteM3u8Playlist(rawPlaylist, finalUri, referer);
            var bytes = Encoding.UTF8.GetBytes(rewritten);
            await WriteHttpHeadersAsync(outStream, 200, "application/vnd.apple.mpegurl", bytes.Length, ct: ct);
            await outStream.WriteAsync(bytes, ct);
            return;
        }

        var ctHdr = string.IsNullOrWhiteSpace(contentType) ? "video/mp4" : contentType;
        var crHdr = resp.Content.Headers.ContentRange?.ToString();
        await WriteHttpHeadersAsync(outStream, (int)resp.StatusCode, ctHdr, resp.Content.Headers.ContentLength, crHdr, acceptRanges: true, ct: ct);
        if (!isHead)
            await resp.Content.CopyToAsync(outStream, ct);
    }

    private static async Task ServeRangeFileAsync(
        string filePath,
        bool isHead,
        SimpleHttpRequest req,
        Stream outStream,
        CancellationToken ct)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length <= 0)
        {
            await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
            return;
        }

        var ext = fi.Extension.ToLowerInvariant();
        var mime = ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".ts" => "video/mp2t",
            ".m4s" => "video/iso.segment",
            ".aac" => "audio/aac",
            ".mp3" => "audio/mpeg",
            _ => "application/octet-stream"
        };

        var totalLen = fi.Length;
        long start = 0;
        long end = totalLen - 1;
        var isRange = false;

        if (req.Headers.TryGetValue("Range", out var rangeHeader) &&
            !string.IsNullOrWhiteSpace(rangeHeader) &&
            rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader[6..].Split(',')[0].Trim().Split('-');
            if (spec.Length == 2)
            {
                if (long.TryParse(spec[0], out var ps))
                {
                    start = Math.Clamp(ps, 0, totalLen - 1);
                    end = long.TryParse(spec[1], out var pe) ? Math.Clamp(pe, start, totalLen - 1) : totalLen - 1;
                    isRange = true;
                }
                else if (long.TryParse(spec[1], out var suffix) && suffix > 0)
                {
                    start = Math.Max(0, totalLen - suffix);
                    end = totalLen - 1;
                    isRange = true;
                }
            }
        }

        var len = end - start + 1;
        var contentRange = isRange ? $"bytes {start}-{end}/{totalLen}" : null;
        await WriteHttpHeadersAsync(outStream, isRange ? 206 : 200, mime, len, contentRange, acceptRanges: true, ct: ct);
        if (isHead) return;

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        fs.Seek(start, SeekOrigin.Begin);
        var buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var remaining = len;
            while (remaining > 0 && !ct.IsCancellationRequested)
            {
                var toRead = (int)Math.Min(buf.Length, remaining);
                var r = await fs.ReadAsync(buf.AsMemory(0, toRead), ct);
                if (r <= 0) break;
                await outStream.WriteAsync(buf.AsMemory(0, r), ct);
                remaining -= r;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task ServeStaticAsync(string path, bool isHead, Stream outStream, CancellationToken ct)
    {
        var rel = path.TrimStart('/');
        if (string.IsNullOrWhiteSpace(rel)) rel = "index.html";
        var full = Path.GetFullPath(Path.Combine(_wwwrootPath, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_wwwrootPath, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            await WriteHttpHeadersAsync(outStream, 404, "text/plain", 0, ct: ct);
            return;
        }
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var mime = ext switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            ".woff2" => "font/woff2",
            ".woff" => "font/woff",
            ".ttf" => "font/ttf",
            ".wasm" => "application/wasm",
            _ => "application/octet-stream"
        };
        var bytes = await File.ReadAllBytesAsync(full, ct);
        await WriteHttpHeadersAsync(outStream, 200, mime, bytes.Length, ct: ct);
        if (!isHead)
            await outStream.WriteAsync(bytes, ct);
    }
}
