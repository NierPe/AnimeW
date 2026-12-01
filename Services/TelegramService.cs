using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using AnimeW.Models;
#if !ANDROID
using Microsoft.AspNetCore.Http;
#endif
using TL;

namespace AnimeW.Services;

public sealed class TelegramService : IAsyncDisposable
{
    private readonly SourceStoreService _store;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CachedTelegramDocument> _docCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ChatBase> _chatCache = new();
    private WTelegram.Client? _client;
    private int _localServerPort;
    private string _authState = "disconnected"; // disconnected | waiting_code | waiting_password | connected
    private string? _lastError;
    private string? _connectedUserDisplay;

    private sealed record CachedTelegramDocument(
        long ChatId,
        int MessageId,
        Document Document,
        string FileName,
        string MimeType,
        DateTimeOffset CachedAt);

    public TelegramService(SourceStoreService store)
    {
        _store = store;
        WTelegram.Helpers.Log = (_, _) => { };
    }

    public void SetServerPort(int port) => _localServerPort = port;

    public static bool IsTelegramSource(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();

        if (trimmed.StartsWith("tg://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("telegram://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("@", StringComparison.Ordinal))
        {
            return true;
        }

        if (Regex.IsMatch(trimmed, @"^-?\d{6,16}$"))
        {
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out uri))
        {
            var host = uri.Host.ToLowerInvariant();
            if (host is "t.me" or "www.t.me" or "telegram.me" or "www.telegram.me")
                return true;
        }

        return false;
    }

    public static string NormalizeSourceUrl(string input)
    {
        var trimmed = input.Trim();
        if (Regex.IsMatch(trimmed, @"^-?\d{6,16}$"))
            return $"tg://{trimmed}";
        if (trimmed.StartsWith("@", StringComparison.Ordinal))
            return $"tg://{trimmed.TrimStart('@')}";
        return trimmed;
    }

    public static (long? NumericId, string? Username) ParseTelegramTarget(string input)
    {
        var trimmed = input.Trim();

        if (trimmed.StartsWith("tg://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..].Trim('/');
        else if (trimmed.StartsWith("telegram://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[11..].Trim('/');

        if (trimmed.StartsWith("resolve?domain=", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["resolve?domain=".Length..].Split('&')[0];

        if (trimmed.StartsWith("@", StringComparison.Ordinal))
            trimmed = trimmed[1..];

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out uri))
        {
            var host = uri.Host.ToLowerInvariant();
            if (host is "t.me" or "www.t.me" or "telegram.me" or "www.telegram.me")
            {
                var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length >= 2 && segs[0].Equals("s", StringComparison.OrdinalIgnoreCase))
                    trimmed = segs[1];
                else if (segs.Length >= 2 && segs[0].Equals("c", StringComparison.OrdinalIgnoreCase))
                    trimmed = segs[1];
                else if (segs.Length >= 1)
                    trimmed = segs[0];
            }
        }

        if (long.TryParse(trimmed, out var rawId))
        {
            var absId = Math.Abs(rawId);
            var str = absId.ToString();
            if (rawId < 0 && str.StartsWith("100", StringComparison.Ordinal) && str.Length > 10 &&
                long.TryParse(str[3..], out var channelId))
            {
                return (channelId, null);
            }
            return (absId, null);
        }

        return (null, string.IsNullOrWhiteSpace(trimmed) ? null : trimmed);
    }

    public async Task<TelegramStatusDto> GetStatusAsync()
    {
        var cfg = await _store.GetConfigAsync();
        var hasSession = File.Exists(GetSessionPath());
        var hasCreds = cfg.TelegramApiId is > 0 && !string.IsNullOrWhiteSpace(cfg.TelegramApiHash);

        if (_client is null && hasCreds && hasSession)
        {
            _ = TryAutoConnectAsync();
        }

        return new TelegramStatusDto
        {
            HasCredentials = hasCreds,
            HasSession = hasSession,
            AuthState = _authState,
            PhoneNumber = cfg.TelegramPhone,
            ConnectedUser = _connectedUserDisplay,
            LastError = _lastError
        };
    }

    public async Task<TelegramStatusDto> ConfigureAndStartLoginAsync(int apiId, string apiHash, string phoneNumber)
    {
        if (apiId <= 0 || string.IsNullOrWhiteSpace(apiHash) || string.IsNullOrWhiteSpace(phoneNumber))
            throw new ArgumentException("API ID, API Hash y número de teléfono son obligatorios.");

        await _store.UpdateTelegramConfigAsync(apiId, apiHash.Trim(), phoneNumber.Trim());

        await _clientLock.WaitAsync();
        try
        {
            await DisposeClientUnlockedAsync();
            _lastError = null;
            _client = CreateClient(apiId, apiHash.Trim(), phoneNumber.Trim());

            var next = await _client.Login(phoneNumber.Trim());
            UpdateAuthStateFromLoginResult(next);
            return await BuildStatusUnlockedAsync();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _authState = "disconnected";
            throw;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<TelegramStatusDto> SubmitVerificationAsync(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("El código o contraseña no puede estar vacío.");

        await _clientLock.WaitAsync();
        try
        {
            if (_client is null)
                throw new InvalidOperationException("No hay una sesión de inicio de sesión activa. Inicia primero con tus credenciales.");

            _lastError = null;
            var next = await _client.Login(value.Trim());
            UpdateAuthStateFromLoginResult(next);
            return await BuildStatusUnlockedAsync();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            throw;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<TelegramStatusDto> LogoutAsync()
    {
        await _clientLock.WaitAsync();
        try
        {
            if (_client is not null)
            {
                try { await _client.Auth_LogOut(); } catch { }
            }
            await DisposeClientUnlockedAsync();
            _chatCache.Clear();
            _docCache.Clear();
            _connectedUserDisplay = null;
            _lastError = null;
            _authState = "disconnected";

            var sessionPath = GetSessionPath();
            if (File.Exists(sessionPath))
            {
                try { File.Delete(sessionPath); } catch { }
            }

            return await BuildStatusUnlockedAsync();
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<CatalogResponse> FetchCatalogAsync(
        string rawSourceUrl,
        string? rawSearchQuery = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var client = await EnsureConnectedClientAsync(ct);
        var (numericId, username) = ParseTelegramTarget(rawSourceUrl);
        if (numericId is null && string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Identificador de grupo o canal de Telegram no válido.");

        var chat = await ResolveChatAsync(client, numericId, username, ct);
        var chatId = chat.ID;
        var chatTitle = chat.Title;

        const int pageSize = 40;
        var items = new List<CatalogItem>();

        if (!string.IsNullOrWhiteSpace(rawSearchQuery))
        {
            var offsetId = 0;
            var targetOffset = Math.Max(0, page - 1) * pageSize;
            var skipped = 0;

            var history = await client.Messages_Search(
                chat,
                q: rawSearchQuery.Trim(),
                filter: new InputMessagesFilterDocument(),
                offset_id: offsetId,
                limit: pageSize + targetOffset);

            var videoHistory = await client.Messages_Search(
                chat,
                q: rawSearchQuery.Trim(),
                filter: new InputMessagesFilterVideo(),
                offset_id: offsetId,
                limit: pageSize + targetOffset);

            var allMsgs = history.Messages
                .Concat(videoHistory.Messages)
                .OfType<Message>()
                .DistinctBy(m => m.id)
                .OrderByDescending(m => m.id);

            foreach (var msg in allMsgs)
            {
                if (skipped < targetOffset)
                {
                    skipped++;
                    continue;
                }
                var item = TryBuildCatalogItem(chatId, chatTitle, msg);
                if (item is not null)
                    items.Add(item);
                if (items.Count >= pageSize)
                    break;
            }
        }
        else
        {
            var offsetId = 0;
            var fetchedPages = 0;
            var targetSkip = Math.Max(0, page - 1) * pageSize;
            var matchedCount = 0;

            while (items.Count < pageSize && fetchedPages < 6)
            {
                ct.ThrowIfCancellationRequested();
                var history = await client.Messages_GetHistory(chat, offset_id: offsetId, limit: 60);
                if (history.Messages.Length == 0)
                    break;

                foreach (var msgBase in history.Messages)
                {
                    if (msgBase is not Message msg) continue;
                    var item = TryBuildCatalogItem(chatId, chatTitle, msg);
                    if (item is null) continue;

                    matchedCount++;
                    if (matchedCount <= targetSkip) continue;

                    items.Add(item);
                    if (items.Count >= pageSize) break;
                }

                offsetId = history.Messages[^1].ID;
                fetchedPages++;
                if (history.Messages.Length < 60)
                    break;
            }
        }

        return new CatalogResponse
        {
            SourceUrl = NormalizeSourceUrl(rawSourceUrl),
            SourceType = "telegram",
            FeedTitle = string.IsNullOrWhiteSpace(chatTitle) ? $"Telegram {chatId}" : $"Telegram · {chatTitle}",
            AppliedQuery = rawSearchQuery?.Trim() ?? string.Empty,
            Items = items
        };
    }

#if !ANDROID
    public Task HandleStreamRequestAsync(long chatId, int messageId, HttpContext ctx)
    {
        ctx.Request.Headers.TryGetValue("Range", out var rangeHeader);
        return HandleStreamCoreAsync(
            chatId,
            messageId,
            rangeHeader.ToString(),
            HttpMethods.IsHead(ctx.Request.Method),
            (statusCode, contentType, contentLength, contentRange) =>
            {
                ctx.Response.StatusCode = statusCode;
                if (!string.IsNullOrWhiteSpace(contentType))
                    ctx.Response.ContentType = contentType;
                if (contentLength.HasValue)
                    ctx.Response.ContentLength = contentLength.Value;
                ctx.Response.Headers.AcceptRanges = "bytes";
                if (!string.IsNullOrWhiteSpace(contentRange))
                    ctx.Response.Headers.ContentRange = contentRange;
                return Task.CompletedTask;
            },
            ctx.Response.Body,
            ctx.RequestAborted);
    }
#endif

    public async Task HandleStreamCoreAsync(
        long chatId,
        int messageId,
        string? rangeHeaderStr,
        bool isHead,
        Func<int, string?, long?, string?, Task> writeHeadersAsync,
        Stream outputStream,
        CancellationToken ct)
    {
        WTelegram.Client client;
        try
        {
            client = await EnsureConnectedClientAsync(ct);
        }
        catch (Exception ex)
        {
            await writeHeadersAsync(503, "text/plain; charset=utf-8", null, null);
            var errBytes = System.Text.Encoding.UTF8.GetBytes(ex.Message);
            await outputStream.WriteAsync(errBytes, ct);
            return;
        }

        var docInfo = await GetOrRefreshDocumentAsync(client, chatId, messageId, ct);
        if (docInfo is null)
        {
            await writeHeadersAsync(404, "text/plain; charset=utf-8", null, null);
            var errBytes = System.Text.Encoding.UTF8.GetBytes("Archivo de Telegram no encontrado.");
            await outputStream.WriteAsync(errBytes, ct);
            return;
        }

        var totalLength = docInfo.Document.size;
        if (totalLength <= 0)
        {
            await writeHeadersAsync(404, null, null, null);
            return;
        }

        long start = 0;
        long end = totalLength - 1;
        var isRange = false;

        if (!string.IsNullOrWhiteSpace(rangeHeaderStr))
        {
            var rangeStr = rangeHeaderStr.Trim();
            if (rangeStr.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var spec = rangeStr[6..].Split(',')[0].Trim();
                var parts = spec.Split('-');
                if (parts.Length == 2)
                {
                    if (string.IsNullOrEmpty(parts[0]) && long.TryParse(parts[1], out var suffixLen))
                    {
                        start = Math.Max(0, totalLength - suffixLen);
                        end = totalLength - 1;
                        isRange = true;
                    }
                    else if (long.TryParse(parts[0], out var parsedStart))
                    {
                        start = Math.Clamp(parsedStart, 0, totalLength - 1);
                        end = long.TryParse(parts[1], out var parsedEnd)
                            ? Math.Clamp(parsedEnd, start, totalLength - 1)
                            : totalLength - 1;
                        isRange = true;
                    }
                }
            }
        }

        var contentLength = end - start + 1;
        var contentRange = isRange ? $"bytes {start}-{end}/{totalLength}" : null;
        await writeHeadersAsync(isRange ? 206 : 200, docInfo.MimeType, contentLength, contentRange);

        if (isHead)
        {
            return;
        }

        const int chunkSize = 512 * 1024; // 512 KiB (múltiplo de 4096 requerido por MTProto)
        var currentPos = start;
        var doc = docInfo.Document;

        while (currentPos <= end && !ct.IsCancellationRequested)
        {
            var alignedOffset = (currentPos / 4096L) * 4096L;
            var skipInChunk = (int)(currentPos - alignedOffset);

            byte[] bytes;
            try
            {
                var location = new InputDocumentFileLocation
                {
                    id = doc.id,
                    access_hash = doc.access_hash,
                    file_reference = doc.file_reference,
                    thumb_size = ""
                };
                var fileResult = await client.Upload_GetFile(location, alignedOffset, chunkSize);
                if (fileResult is not Upload_File uf || uf.bytes is null || uf.bytes.Length == 0)
                    break;
                bytes = uf.bytes;
            }
            catch (RpcException rpcEx) when (rpcEx.Message.Contains("FILE_REFERENCE", StringComparison.OrdinalIgnoreCase))
            {
                var refreshed = await GetOrRefreshDocumentAsync(client, chatId, messageId, ct, forceRefresh: true);
                if (refreshed is null) break;
                doc = refreshed.Document;
                continue;
            }

            if (skipInChunk >= bytes.Length)
                break;

            var remaining = end - currentPos + 1;
            var toWrite = (int)Math.Min(bytes.Length - skipInChunk, remaining);
            if (toWrite <= 0)
                break;

            await outputStream.WriteAsync(bytes.AsMemory(skipInChunk, toWrite), ct);
            currentPos += toWrite;

            if (bytes.Length < chunkSize)
                break;
        }
    }

    private async Task<CachedTelegramDocument?> GetOrRefreshDocumentAsync(
        WTelegram.Client client,
        long chatId,
        int messageId,
        CancellationToken ct,
        bool forceRefresh = false)
    {
        var cacheKey = $"{chatId}:{messageId}";
        if (!forceRefresh && _docCache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(20))
        {
            return cached;
        }

        var chat = await ResolveChatAsync(client, chatId, null, ct);
        Messages_MessagesBase msgResp = chat is Channel ch
            ? await client.Channels_GetMessages(ch, new InputMessageID { id = messageId })
            : await client.Messages_GetMessages(new InputMessageID { id = messageId });

        var msg = msgResp.Messages.OfType<Message>().FirstOrDefault(m => m.id == messageId);
        if (msg?.media is not MessageMediaDocument { document: Document doc })
            return null;

        var fileName = doc.attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name
                       ?? $"telegram_{chatId}_{messageId}.mp4";
        var mime = !string.IsNullOrWhiteSpace(doc.mime_type) ? doc.mime_type : "video/mp4";

        var item = new CachedTelegramDocument(chatId, messageId, doc, fileName, mime, DateTimeOffset.UtcNow);
        _docCache[cacheKey] = item;
        return item;
    }

    private CatalogItem? TryBuildCatalogItem(long chatId, string chatTitle, Message msg)
    {
        if (msg.media is MessageMediaDocument { document: Document doc })
        {
            var fileName = doc.attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name;
            var isVideoMime = doc.mime_type?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
            var isVideoExt = !string.IsNullOrWhiteSpace(fileName) &&
                             (fileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".avi", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase));

            var isTorrent = doc.mime_type?.Contains("bittorrent", StringComparison.OrdinalIgnoreCase) == true ||
                            fileName?.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) == true;

            if (!isVideoMime && !isVideoExt && !isTorrent)
                return null;

            var mime = !string.IsNullOrWhiteSpace(doc.mime_type) ? doc.mime_type : "video/mp4";
            var safeFileName = !string.IsNullOrWhiteSpace(fileName) ? fileName : $"Episodio_{msg.id}.mp4";
            _docCache[$"{chatId}:{msg.id}"] = new CachedTelegramDocument(chatId, msg.id, doc, safeFileName, mime, DateTimeOffset.UtcNow);

            var captionLine = (msg.message ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            var rawTitle = !string.IsNullOrWhiteSpace(captionLine)
                ? captionLine
                : Path.GetFileNameWithoutExtension(safeFileName);

            var animeTitle = AnimeArtworkService.ExtractCleanAnimeTitle(rawTitle);
            if (string.IsNullOrWhiteSpace(animeTitle)) animeTitle = rawTitle;
            var episodeTag = AnimeArtworkService.ExtractEpisodeTag(rawTitle) ?? AnimeArtworkService.ExtractEpisodeTag(safeFileName);
            var (isLight, codecBadge) = DetectCodec(rawTitle + " " + safeFileName);

            var published = new DateTimeOffset(DateTime.SpecifyKind(msg.date, DateTimeKind.Utc));
            var streamUrl = _localServerPort > 0
                ? $"http://127.0.0.1:{_localServerPort}/api/telegram/stream/{chatId}/{msg.id}"
                : $"/api/telegram/stream/{chatId}/{msg.id}";

            return new CatalogItem
            {
                Id = $"tg_{chatId}_{msg.id}",
                Title = rawTitle,
                AnimeTitle = animeTitle,
                ReleaseGroup = string.IsNullOrWhiteSpace(chatTitle) ? $"Telegram {chatId}" : chatTitle,
                EpisodeTag = episodeTag,
                DirectStreamUrl = isTorrent ? null : streamUrl,
                PublishedAt = published,
                PublishedDisplay = FormatRelativeDate(published),
                IsRecent = DateTimeOffset.UtcNow - published < TimeSpan.FromHours(48),
                SizeBytes = doc.size,
                SizeDisplay = FormatBytes(doc.size),
                IsLightweight = isLight,
                CodecBadge = codecBadge,
                Category = "Telegram"
            };
        }

        if (!string.IsNullOrWhiteSpace(msg.message))
        {
            var magnetMatch = Regex.Match(msg.message, @"magnet:\?xt=urn:btih:[a-zA-Z0-9]+[^\s]*", RegexOptions.IgnoreCase);
            if (magnetMatch.Success)
            {
                var captionLine = msg.message
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault(l => !l.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) ?? "Magnet Telegram";
                var published = new DateTimeOffset(DateTime.SpecifyKind(msg.date, DateTimeKind.Utc));
                return new CatalogItem
                {
                    Id = $"tg_{chatId}_{msg.id}",
                    Title = captionLine,
                    AnimeTitle = AnimeArtworkService.ExtractCleanAnimeTitle(captionLine),
                    ReleaseGroup = string.IsNullOrWhiteSpace(chatTitle) ? $"Telegram {chatId}" : chatTitle,
                    EpisodeTag = AnimeArtworkService.ExtractEpisodeTag(captionLine),
                    MagnetUri = magnetMatch.Value,
                    PublishedAt = published,
                    PublishedDisplay = FormatRelativeDate(published),
                    IsRecent = DateTimeOffset.UtcNow - published < TimeSpan.FromHours(48),
                    Category = "Telegram"
                };
            }
        }

        return null;
    }

    private async Task<ChatBase> ResolveChatAsync(WTelegram.Client client, long? numericId, string? username, CancellationToken ct)
    {
        if (numericId is { } id && _chatCache.TryGetValue(id, out var cachedChat))
            return cachedChat;

        if (!string.IsNullOrWhiteSpace(username))
        {
            var resolved = await client.Contacts_ResolveUsername(username);
            var chat = resolved.chats.Values.FirstOrDefault();
            if (chat is not null)
            {
                _chatCache[chat.ID] = chat;
                return chat;
            }
        }

        var dialogs = await client.Messages_GetAllDialogs();
        foreach (var kv in dialogs.chats)
        {
            _chatCache[kv.Key] = kv.Value;
        }

        if (numericId is { } targetId)
        {
            if (_chatCache.TryGetValue(targetId, out var found))
                return found;

            var byAbs = dialogs.chats.Values.FirstOrDefault(c => Math.Abs(c.ID) == targetId);
            if (byAbs is not null)
                return byAbs;
        }

        throw new InvalidOperationException(
            $"No se encontró el grupo o canal '{numericId?.ToString() ?? username}' en tu cuenta de Telegram. Asegúrate de que tu cuenta sea miembro del grupo.");
    }

    private async Task<WTelegram.Client> EnsureConnectedClientAsync(CancellationToken ct)
    {
        await _clientLock.WaitAsync(ct);
        try
        {
            if (_client is not null && _authState == "connected" && _client.User is not null)
                return _client;

            var cfg = await _store.GetConfigAsync();
            if (cfg.TelegramApiId is not > 0 || string.IsNullOrWhiteSpace(cfg.TelegramApiHash))
                throw new InvalidOperationException("Telegram no está configurado. Abre ⚙ Opciones → Telegram para introducir tu API ID, API Hash e iniciar sesión.");

            if (!File.Exists(GetSessionPath()))
                throw new InvalidOperationException("No hay sesión de Telegram iniciada. Abre ⚙ Opciones → Telegram para iniciar sesión con tu cuenta.");

            _client ??= CreateClient(cfg.TelegramApiId.Value, cfg.TelegramApiHash, cfg.TelegramPhone ?? string.Empty);
            var next = await _client.Login(cfg.TelegramPhone ?? string.Empty);
            UpdateAuthStateFromLoginResult(next);

            if (_authState != "connected" || _client.User is null)
                throw new InvalidOperationException("La sesión de Telegram requiere verificación. Abre ⚙ Opciones → Telegram para completar el código.");

            return _client;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    private async Task TryAutoConnectAsync()
    {
        try
        {
            await EnsureConnectedClientAsync(CancellationToken.None);
        }
        catch
        {
            // Silencioso en arranque automático; el usuario verá el estado en Opciones
        }
    }

    private WTelegram.Client CreateClient(int apiId, string apiHash, string phone)
    {
        var sessionPath = GetSessionPath();
        return new WTelegram.Client(what => what switch
        {
            "api_id" => apiId.ToString(),
            "api_hash" => apiHash,
            "phone_number" => phone,
            "session_pathname" => sessionPath,
            _ => null
        });
    }

    private void UpdateAuthStateFromLoginResult(string? next)
    {
        if (next is null)
        {
            _authState = "connected";
            if (_client?.User is { } u)
            {
                var name = string.Join(" ", new[] { u.first_name, u.last_name }.Where(s => !string.IsNullOrWhiteSpace(s)));
                _connectedUserDisplay = !string.IsNullOrWhiteSpace(u.username) ? $"{name} (@{u.username})" : name;
            }
        }
        else if (next == "verification_code")
        {
            _authState = "waiting_code";
        }
        else if (next == "password")
        {
            _authState = "waiting_password";
        }
        else
        {
            _authState = next;
        }
    }

    private async Task<TelegramStatusDto> BuildStatusUnlockedAsync()
    {
        var cfg = await _store.GetConfigAsync();
        return new TelegramStatusDto
        {
            HasCredentials = cfg.TelegramApiId is > 0 && !string.IsNullOrWhiteSpace(cfg.TelegramApiHash),
            HasSession = File.Exists(GetSessionPath()),
            AuthState = _authState,
            PhoneNumber = cfg.TelegramPhone,
            ConnectedUser = _connectedUserDisplay,
            LastError = _lastError
        };
    }

    private string GetSessionPath() => Path.Combine(_store.DataDirectory, "telegram.session");

    private async Task DisposeClientUnlockedAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _clientLock.WaitAsync();
        try
        {
            await DisposeClientUnlockedAsync();
        }
        finally
        {
            _clientLock.Release();
            _clientLock.Dispose();
        }
    }

    private static (bool IsLight, string CodecBadge) DetectCodec(string text)
    {
        if (Regex.IsMatch(text, @"\b(x265|hevc|h\.?265)\b", RegexOptions.IgnoreCase))
            return (true, "HEVC");
        if (Regex.IsMatch(text, @"\bav1\b", RegexOptions.IgnoreCase))
            return (true, "AV1");
        if (Regex.IsMatch(text, @"\b(x264|h\.?264|avc)\b", RegexOptions.IgnoreCase))
            return (false, "H264");
        return (false, string.Empty);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{value:0.#} {units[idx]}";
    }

    private static string FormatRelativeDate(DateTimeOffset dt)
    {
        var diff = DateTimeOffset.UtcNow - dt;
        if (diff.TotalMinutes < 60) return $"Hace {Math.Max(1, (int)diff.TotalMinutes)} min";
        if (diff.TotalHours < 24) return $"Hace {(int)diff.TotalHours} h";
        if (diff.TotalDays < 7) return $"Hace {(int)diff.TotalDays} d";
        return dt.ToLocalTime().ToString("dd/MM/yyyy");
    }

    public async Task<bool> UploadBackupToSavedMessagesAsync(string jsonContent, CancellationToken ct = default)
    {
        var client = await EnsureConnectedClientAsync(ct);
        if (client is null)
        {
            return false;
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(jsonContent);
        await using var ms = new MemoryStream(bytes);
        var uploaded = await client.UploadFileAsync(ms, "animew-backup.json");
        await client.SendMessageAsync(
            InputPeer.Self,
            $"AnimeW Backup ({DateTimeOffset.Now:yyyy-MM-dd HH:mm})",
            media: new InputMediaUploadedDocument
            {
                file = uploaded,
                mime_type = "application/json",
                attributes = [new DocumentAttributeFilename { file_name = "animew-backup.json" }]
            });
        return true;
    }

    public async Task<string?> DownloadLatestBackupFromSavedMessagesAsync(CancellationToken ct = default)
    {
        var client = await EnsureConnectedClientAsync(ct);
        if (client is null)
        {
            return null;
        }

        var history = await client.Messages_GetHistory(InputPeer.Self, limit: 30);
        foreach (var msgBase in history.Messages)
        {
            if (msgBase is Message { media: MessageMediaDocument { document: Document doc } })
            {
                var fileName = doc.attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name;
                if (string.Equals(fileName, "animew-backup.json", StringComparison.OrdinalIgnoreCase))
                {
                    await using var ms = new MemoryStream();
                    await client.DownloadFileAsync(doc, ms);
                    return System.Text.Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }
        return null;
    }
}
