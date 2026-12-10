using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AnimeW.Models;
using AnimeW.Services;

namespace AnimeW.Bot;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string BotToken => Environment.GetEnvironmentVariable("BOT_TOKEN")?.Trim()
        ?? throw new InvalidOperationException("Falta BOT_TOKEN.");

    private static string BotApiBase => (Environment.GetEnvironmentVariable("BOT_API_URL")?.Trim().TrimEnd('/')
        ?? "https://api.telegram.org");

    private static string DataDir => Environment.GetEnvironmentVariable("DATA_DIR")?.Trim() is { Length: > 0 } d
        ? d : Path.Combine(AppContext.BaseDirectory, "data");

    private static readonly HashSet<long> AdminIds = (Environment.GetEnvironmentVariable("ADMIN_IDS") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(s => long.TryParse(s, out var id) ? id : 0)
        .Where(id => id != 0)
        .ToHashSet();

    private static readonly HttpClient BotHttp = new() { Timeout = TimeSpan.FromMinutes(30) };
    private static readonly HttpClient MediaHttp = new(NetworkSafety.CreateGuardedHandler()) { Timeout = TimeSpan.FromMinutes(15) };

    private const long RequestGroupChatId = -1003721142548;
    private const int RequestTopicThreadId = 5;

    private static readonly ConcurrentDictionary<string, List<CatalogItem>> SearchCache = new();
    private static readonly ConcurrentDictionary<string, CatalogItem> UserRequestCache = new();
    private static readonly ConcurrentDictionary<string, string> StoragePubCache = new();
    private static readonly ConcurrentDictionary<string, long> KnownUsernames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<long, string> PendingStartArgAfterVerify = new();
    private static readonly ConcurrentDictionary<long, string> PendingAdminInput = new();
    private static readonly ConcurrentDictionary<long, string> PendingUserInput = new();
    private static readonly ConcurrentDictionary<string, ActiveBatch> ActiveBatches = new();
    private static readonly SemaphoreSlim EnqueueBatchLock = new(1, 1);
    private static long BatchSeqCounter;
    private static int GlobalQueueStatusMsgId;
    private static long GlobalQueueNotifyChatId;
    private static int GlobalQueueTotalBatches;
    private static int GlobalQueueCompletedBatches;
    private static readonly Channel<UploadJob> UploadQueue = Channel.CreateUnbounded<UploadJob>();
    private static readonly List<UploadJob> PendingDisplay = [];
    private static UploadJob? ActiveJob;
    private static CancellationTokenSource? ActiveJobCts;
    private static readonly object QueueLock = new();

    private static BotState State = new();
    private static string StatePath => Path.Combine(DataDir, "bot-state.json");
    private static readonly SemaphoreSlim StateLock = new(1, 1);

    private static SourceStoreService Store = null!;
    private static FeedDiscoveryService Discovery = null!;
    private static AnimeFlvService AnimeFlv = null!;
    private static AnimeAv1Service AnimeAv1 = null!;
    private static TioAnimeService TioAnime = null!;
    private static JkAnimeService JkAnime = null!;
    private static MonosChinosService MonosChinos = null!;
    private static BiblioKudoService BiblioKudo = null!;
    private static AnimeArtworkService Artwork = null!;
    private static string BotUsername = "NierxMO_bot";

    public static async Task Main(string[] args)
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(Path.Combine(DataDir, "tmp"));

        Store = new SourceStoreService();
        Discovery = new FeedDiscoveryService(MediaHttp);
        AnimeFlv = new AnimeFlvService(MediaHttp);
        AnimeAv1 = new AnimeAv1Service(MediaHttp, AnimeFlv);
        TioAnime = new TioAnimeService(MediaHttp, AnimeFlv);
        JkAnime = new JkAnimeService(MediaHttp, AnimeFlv);
        MonosChinos = new MonosChinosService(MediaHttp, AnimeFlv);
        BiblioKudo = new BiblioKudoService(MediaHttp, AnimeFlv);
        Artwork = new AnimeArtworkService(Store, MediaHttp);

        if (args.Length >= 2 && args[0] == "--test-download")
        {
            var testUrl = args[1];
            var testTitle = args.Length >= 3 ? args[2] : "Shingeki no Kyojin Season 2 - Ep. 6";
            var testAnime = args.Length >= 4 ? args[3] : AnimeArtworkService.ExtractCleanAnimeTitle(testTitle);
            Console.WriteLine($"[TEST] ffmpeg={ToolLocatorService.FfmpegPath ?? "(null)"} ffprobe={ToolLocatorService.FfprobePath ?? "(null)"}");
            Console.WriteLine($"[TEST] Probando descarga real de: {testTitle} ({testUrl})");
            var testItem = new CatalogItem { Title = testTitle, AnimeTitle = testAnime, WebStreamPageUrl = testUrl };
            var tmpDir = Path.Combine(DataDir, "tmp");
            var safeId = "test_" + Guid.NewGuid().ToString("N")[..8];
            var (finalPath, height, serverUsed) = await DownloadEpisodeWithFallbacksAsync(
                testItem, tmpDir, safeId,
                (msg, pct) => { Console.WriteLine($"[TEST {pct:F0}%] {msg}"); return Task.CompletedTask; },
                CancellationToken.None);
            var lenMb = new FileInfo(finalPath).Length / (1024.0 * 1024.0);
            Console.WriteLine($"[TEST OK] Servidor={serverUsed} Ruta={finalPath} Tamaño={lenMb:F2} MB Altura={height}p");
            try { File.Delete(finalPath); } catch { }
            return;
        }

        await LoadStateAsync();
        if (long.TryParse(Environment.GetEnvironmentVariable("TARGET_CHAT_ID"), out var envChatId) && envChatId != 0 && State.TargetChatId is null)
        {
            State.TargetChatId = envChatId;
            await SaveStateAsync();
        }
        if (State.StorageChatId is null)
        {
            State.StorageChatId = -1006014585757;
            await SaveStateAsync();
        }

        await EnsureLocalBotApiReadyAsync();
        Console.WriteLine($"[AnimeW.Bot] Iniciado. Bot=@{BotUsername} BotApi={BotApiBase} TargetChat={State.TargetChatId?.ToString() ?? "(sin configurar)"} StorageChat={State.StorageChatId}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        _ = Task.Run(() => RunUploadWorkerAsync(cts.Token), cts.Token);
        _ = Task.Run(() => RunAutoPublishLoopAsync(cts.Token), cts.Token);

        await RunPollingLoopAsync(cts.Token);
    }

    private static async Task EnsureLocalBotApiReadyAsync()
    {
        if (BotApiBase.Contains("api.telegram.org", StringComparison.OrdinalIgnoreCase))
            return;

        for (var i = 0; i < 15; i++)
        {
            try
            {
                using var resp = await BotHttp.GetAsync($"{BotApiBase}/bot{BotToken}/getMe");
                if (resp.IsSuccessStatusCode)
                {
                    var meJson = await resp.Content.ReadAsStringAsync();
                    using var meDoc = JsonDocument.Parse(meJson);
                    if (meDoc.RootElement.TryGetProperty("result", out var r) &&
                        r.TryGetProperty("username", out var u) &&
                        !string.IsNullOrWhiteSpace(u.GetString()))
                    {
                        BotUsername = u.GetString()!;
                    }
                    return;
                }
                var body = await resp.Content.ReadAsStringAsync();
                if (body.Contains("Logged out", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("Bad Gateway", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Delay(2000);
                    continue;
                }
            }
            catch
            {
                await Task.Delay(2000);
            }
        }
    }

    private static async Task RunPollingLoopAsync(CancellationToken ct)
    {
        long offset = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = $"{BotApiBase}/bot{BotToken}/getUpdates?offset={offset}&timeout=30";
                using var resp = await BotHttp.GetAsync(url, ct);
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                {
                    await Task.Delay(2000, ct);
                    continue;
                }

                if (!doc.RootElement.TryGetProperty("result", out var results) || results.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var upd in results.EnumerateArray())
                {
                    if (upd.TryGetProperty("update_id", out var uidEl))
                        offset = uidEl.GetInt64() + 1;

                    var cloned = upd.Clone();
                    if (cloned.TryGetProperty("channel_post", out _))
                    {
                        await HandleUpdateSafeAsync(cloned, ct);
                    }
                    else
                    {
                        _ = Task.Run(() => HandleUpdateSafeAsync(cloned, ct), ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Poll] Error: {ex.Message}");
                await Task.Delay(3000, ct);
            }
        }
    }

    private static async Task HandleUpdateSafeAsync(JsonElement upd, CancellationToken ct)
    {
        try
        {
            // Detectar canal/grupo automáticamente cuando se añade al bot o se publica un mensaje ahí
            if (upd.TryGetProperty("channel_post", out var chPost) &&
                chPost.TryGetProperty("chat", out var chChat) &&
                chChat.TryGetProperty("id", out var chIdEl))
            {
                var chId = chIdEl.GetInt64();
                var chTitle = chChat.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Canal" : "Canal";
                if (State.TargetChatId is null && chId != State.StorageChatId)
                {
                    State.TargetChatId = chId;
                    await SaveStateAsync();
                    await NotifyAdminsAsync($"Canal detectado y configurado automáticamente:\n*{EscapeMd(chTitle)}* (`{chId}`)", ct);
                }
                if (State.StorageChatId == chId)
                {
                    await HandleStorageChannelPostAsync(chId, chPost, ct);
                }
                return;
            }

            if (upd.TryGetProperty("my_chat_member", out var mcm) &&
                mcm.TryGetProperty("chat", out var mChat) &&
                mChat.TryGetProperty("id", out var mIdEl))
            {
                var type = mChat.TryGetProperty("type", out var tyEl) ? tyEl.GetString() : "";
                if (type is "channel" or "group" or "supergroup")
                {
                    var mId = mIdEl.GetInt64();
                    var title = mChat.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? type : type;
                    if (State.TargetChatId is null && mId != State.StorageChatId)
                    {
                        State.TargetChatId = mId;
                        await SaveStateAsync();
                        await NotifyAdminsAsync($"Bot añadido a *{EscapeMd(title!)}* (`{mId}`). Listo para subir capítulos.", ct);
                    }
                }
                return;
            }

            if (upd.TryGetProperty("callback_query", out var cb))
            {
                await HandleCallbackAsync(cb, ct);
                return;
            }

            if (upd.TryGetProperty("message", out var msg))
            {
                await HandleMessageAsync(msg, ct);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Update] Error: {ex}");
        }
    }

    private static bool IsAdmin(long userId) => AdminIds.Count == 0 || AdminIds.Contains(userId);

    private static async Task HandleMessageAsync(JsonElement msg, CancellationToken ct)
    {
        if (!msg.TryGetProperty("chat", out var chatEl) || !chatEl.TryGetProperty("id", out var chatIdEl))
            return;
        var chatId = chatIdEl.GetInt64();
        var chatType = chatEl.TryGetProperty("type", out var tyEl) ? tyEl.GetString() ?? "private" : "private";
        var fromId = msg.TryGetProperty("from", out var frEl) && frEl.TryGetProperty("id", out var fidEl) ? fidEl.GetInt64() : chatId;

        if (msg.TryGetProperty("from", out var trackFromEl))
            TrackTelegramUser(trackFromEl);
        if (msg.TryGetProperty("reply_to_message", out var trackReplyEl) && trackReplyEl.TryGetProperty("from", out var trackReplyFromEl))
            TrackTelegramUser(trackReplyFromEl);

        if (chatType is "group" or "supergroup")
        {
            if (State.TargetChatId is null)
            {
                State.TargetChatId = chatId;
                await SaveStateAsync();
                await SendMessageAsync(chatId, $"Grupo configurado como destino (`{chatId}`).", ct);
            }

            var chatUsername = chatEl.TryGetProperty("username", out var cuEl) ? cuEl.GetString() : null;
            var msgIdForClean = msg.TryGetProperty("message_id", out var micEl) ? micEl.GetInt32() : 0;
            if (string.Equals(chatUsername, "AnimeWchat", StringComparison.OrdinalIgnoreCase))
            {
                if (State.WelcomeGroupChatId != chatId)
                {
                    State.WelcomeGroupChatId = chatId;
                    await SaveStateAsync();
                }

                if (msg.TryGetProperty("new_chat_members", out var newMembers) && newMembers.ValueKind == JsonValueKind.Array)
                {
                    int? threadId = msg.TryGetProperty("message_thread_id", out var mtEl) && mtEl.ValueKind == JsonValueKind.Number
                        ? mtEl.GetInt32()
                        : null;
                    await SendAnimeWchatWelcomeAsync(chatId, newMembers, threadId, ct);
                    if (msgIdForClean > 0)
                        await DeleteMessageSafeAsync(chatId, msgIdForClean, ct);
                    return;
                }

                if (msg.TryGetProperty("left_chat_member", out _))
                {
                    if (msgIdForClean > 0)
                        await DeleteMessageSafeAsync(chatId, msgIdForClean, ct);
                    return;
                }

                // Anti-spam / Anti-enlaces para usuarios normales en @AnimeWchat
                if (!IsAdmin(fromId) && fromId != 777000 && msgIdForClean > 0)
                {
                    var rawMsgText = (msg.TryGetProperty("text", out var tSpamEl) ? tSpamEl.GetString() : null)
                        ?? (msg.TryGetProperty("caption", out var cSpamEl) ? cSpamEl.GetString() : null)
                        ?? string.Empty;
                    if (ContainsUnauthorizedExternalLink(msg, rawMsgText))
                    {
                        await DeleteMessageSafeAsync(chatId, msgIdForClean, ct);
                        int? spamThreadId = msg.TryGetProperty("message_thread_id", out var smtEl) && smtEl.ValueKind == JsonValueKind.Number
                            ? smtEl.GetInt32()
                            : null;
                        var fn = msg.TryGetProperty("from", out var sfEl) && sfEl.TryGetProperty("first_name", out var sfnEl)
                            ? sfnEl.GetString() ?? "Usuario"
                            : "Usuario";
                        var un = msg.TryGetProperty("from", out var sfEl2) && sfEl2.TryGetProperty("username", out var sunEl)
                            ? sunEl.GetString()
                            : null;
                        var disp = !string.IsNullOrWhiteSpace(un) ? $"{fn} (@{un})" : fn;
                        await ApplyGroupWarnAsync(chatId, fromId, disp, "Enlace externo no permitido", spamThreadId, ct);
                        return;
                    }
                }
            }
        }

        var text = msg.TryGetProperty("text", out var txtEl) ? txtEl.GetString()?.Trim() ?? "" : "";
        Console.WriteLine($"[Msg] from={fromId} chat={chatId} type={chatType} text={text}");
        if (string.IsNullOrWhiteSpace(text)) return;

        var parts = text.Split(' ', 2, StringSplitOptions.TrimEntries);
        var cmd = parts[0].Split('@')[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : string.Empty;

        if (chatType is "group" or "supergroup" && IsAdmin(fromId) &&
            cmd is "/ban" or "/unban" or "/mute" or "/tmute" or "/unmute" or "/warn" or "/unwarn")
        {
            await HandleGroupModerationCommandAsync(chatId, msg, cmd, arg, ct);
            return;
        }

        // Verificación obligatoria de pertenencia a @AnimeWchat para usuarios en privado
        if (!IsAdmin(fromId) && chatType == "private")
        {
            if (!await IsUserMemberOfAnimeWchatAsync(fromId, ct))
            {
                PendingStartArgAfterVerify[fromId] = cmd == "/start" ? arg : string.Empty;
                await SendJoinRequiredPromptAsync(chatId, 0, ct);
                return;
            }
        }

        // Cualquier usuario puede abrir /start a_<slug> o /start d_<batchKey> desde el canal público
        if (cmd == "/start" && arg.StartsWith("a_", StringComparison.Ordinal))
        {
            await SendStoredAnimeToUserAsync(chatId, arg[2..], ct);
            return;
        }
        if (cmd == "/start" && arg.StartsWith("d_", StringComparison.Ordinal))
        {
            await SendDailyBatchToUserAsync(chatId, arg[2..], ct);
            return;
        }

        // Cualquier usuario normal puede pedir un anime con: #anime <nombre>
        if (text.StartsWith("#anime", StringComparison.OrdinalIgnoreCase))
        {
            var reqQuery = text.Length > 6 ? text[6..].Trim() : string.Empty;
            var firstName = msg.TryGetProperty("from", out var uEl) && uEl.TryGetProperty("first_name", out var fnEl)
                ? fnEl.GetString() ?? "Usuario"
                : "Usuario";
            var username = msg.TryGetProperty("from", out var uEl2) && uEl2.TryGetProperty("username", out var unEl)
                ? unEl.GetString()
                : null;
            var userDisplay = !string.IsNullOrWhiteSpace(username) ? $"{firstName} (@{username})" : firstName;

            await HandleUserAnimeTagAsync(chatId, fromId, userDisplay, reqQuery, ct);
            return;
        }

        if (!IsAdmin(fromId))
        {
            if (chatType == "private")
            {
                if (!text.StartsWith('/') && PendingUserInput.TryRemove(fromId, out var userPending) && userPending == "anime_query")
                {
                    var fn = msg.TryGetProperty("from", out var u1) && u1.TryGetProperty("first_name", out var fn1) ? fn1.GetString() ?? "Usuario" : "Usuario";
                    var un = msg.TryGetProperty("from", out var u2) && u2.TryGetProperty("username", out var un1) ? un1.GetString() : null;
                    var uDisp = !string.IsNullOrWhiteSpace(un) ? $"{fn} (@{un})" : fn;
                    await HandleUserAnimeTagAsync(chatId, fromId, uDisp, text, ct);
                    return;
                }

                if (cmd is "/start" or "/menu" or "/ayuda" or "/help" || !text.StartsWith('/'))
                {
                    PendingUserInput.TryRemove(fromId, out _);
                    await SendUserMenuAsync(chatId, 0, ct);
                    return;
                }
            }
            Console.WriteLine($"[Auth] Ignorado mensaje de fromId={fromId} chatId={chatId} (ADMIN_IDS={string.Join(",", AdminIds)})");
            return;
        }

        if (!text.StartsWith('/') && PendingAdminInput.TryRemove(fromId, out var pendingAction))
        {
            switch (pendingAction)
            {
                case "buscar":
                    await HandleSearchCommandAsync(chatId, text, ct);
                    return;

                case "subir":
                    if (!Uri.TryCreate(text, UriKind.Absolute, out _))
                    {
                        await SendMessageAsync(chatId, "❌ Enlace no válido. Usa el botón de nuevo o envía una URL válida.", ct);
                        return;
                    }
                    await EnqueueJobAsync(new CatalogItem { Title = text, WebStreamPageUrl = text }, chatId, ct);
                    return;

                case "hora":
                    var timeParts = text.Split(':');
                    if (timeParts.Length == 2 &&
                        int.TryParse(timeParts[0], out var hh) && hh >= 0 && hh <= 23 &&
                        int.TryParse(timeParts[1], out var mm) && mm >= 0 && mm <= 59)
                    {
                        State.AutoPublishHour = hh;
                        State.AutoPublishMinute = mm;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"✅ Hora de publicación diaria fijada a las `{hh:00}:{mm:00}`.", ct);
                        await SendAdminMenuAsync(chatId, 0, ct);
                    }
                    else if (int.TryParse(text, out var hOnly) && hOnly >= 0 && hOnly <= 23)
                    {
                        State.AutoPublishHour = hOnly;
                        State.AutoPublishMinute = 0;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"✅ Hora de publicación diaria fijada a las `{hOnly:00}:00`.", ct);
                        await SendAdminMenuAsync(chatId, 0, ct);
                    }
                    else
                    {
                        await SendMessageAsync(chatId, "❌ Formato no válido. Envía `23:58` (formato 24h).", ct);
                    }
                    return;

                case "canal":
                    if (long.TryParse(text, out var newTargetId))
                    {
                        State.TargetChatId = newTargetId;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"✅ Canal público actualizado a `{newTargetId}`.", ct);
                        await SendAdminMenuAsync(chatId, 0, ct);
                    }
                    else
                    {
                        await SendMessageAsync(chatId, "❌ ID no válido. Ejemplo: `-1001234567890`.", ct);
                    }
                    return;

                case "almacen":
                    if (long.TryParse(text, out var newStorageId))
                    {
                        State.StorageChatId = newStorageId;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"✅ Canal almacén actualizado a `{newStorageId}`.", ct);
                        await SendAdminMenuAsync(chatId, 0, ct);
                    }
                    else
                    {
                        await SendMessageAsync(chatId, "❌ ID no válido. Ejemplo: `-1001234567890`.", ct);
                    }
                    return;

                case "fuente":
                    if (Uri.TryCreate(text, UriKind.Absolute, out _))
                    {
                        if (!State.Sources.Contains(text, StringComparer.OrdinalIgnoreCase))
                            State.Sources.Insert(0, text);
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"✅ Fuente añadida: `{text}`", ct);
                        await SendAdminMenuAsync(chatId, 0, ct);
                    }
                    else
                    {
                        await SendMessageAsync(chatId, "❌ URL no válida. Ejemplo: `https://animeav1.com/`.", ct);
                    }
                    return;
            }
        }

        switch (cmd)
        {
            case "/start":
            case "/menu":
            case "/ayuda":
            case "/help":
                PendingAdminInput.TryRemove(fromId, out _);
                await SendAdminMenuAsync(chatId, 0, ct);
                break;

            case "/cancelar":
                lock (QueueLock)
                {
                    PendingDisplay.Clear();
                    ActiveBatches.Clear();
                    GlobalQueueStatusMsgId = 0;
                    GlobalQueueTotalBatches = 0;
                    GlobalQueueCompletedBatches = 0;
                    ActiveJobCts?.Cancel();
                }
                await SendMessageAsync(chatId, "Subida actual cancelada y cola vaciada.", ct);
                break;

            case "/almacen":
                if (long.TryParse(arg, out var newStorage))
                {
                    State.StorageChatId = newStorage;
                    await SaveStateAsync();
                    await SendMessageAsync(chatId, $"Canal almacén actualizado a `{newStorage}`.", ct);
                }
                else
                {
                    await SendMessageAsync(chatId, $"Canal almacén actual: `{(State.StorageChatId?.ToString() ?? "sin configurar")}`.\nUso: `/almacen -1001234567890`", ct);
                }
                break;

            case "/canal":
                if (long.TryParse(arg, out var newChat))
                {
                    State.TargetChatId = newChat;
                    await SaveStateAsync();
                    await SendMessageAsync(chatId, $"Canal destino actualizado a `{newChat}`.", ct);
                }
                else
                {
                    await SendMessageAsync(chatId, $"Canal destino actual: `{(State.TargetChatId?.ToString() ?? "sin configurar")}`.\nUso: `/canal -1001234567890`", ct);
                }
                break;

            case "/fuente":
                if (Uri.TryCreate(arg, UriKind.Absolute, out _))
                {
                    if (!State.Sources.Contains(arg, StringComparer.OrdinalIgnoreCase))
                        State.Sources.Insert(0, arg);
                    await SaveStateAsync();
                    await SendMessageAsync(chatId, $"Fuente añadida: `{arg}`", ct);
                }
                else
                {
                    await SendMessageAsync(chatId, $"Fuentes actuales:\n{string.Join("\n", State.Sources.Select(s => $"• `{s}`"))}", ct);
                }
                break;

            case "/auto":
                if (arg.Equals("on", StringComparison.OrdinalIgnoreCase))
                {
                    State.AutoPublishEnabled = true;
                    await SaveStateAsync();
                    await SendMessageAsync(chatId, $"Auto-publicación diaria **ACTIVADA** (1 vez al día a las `{State.AutoPublishHour:00}:{State.AutoPublishMinute:00}`, revisa últimas 24h).", ct);
                }
                else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    State.AutoPublishEnabled = false;
                    await SaveStateAsync();
                    lock (QueueLock)
                    {
                        PendingDisplay.RemoveAll(j => j.IsAuto);
                        if (ActiveJob?.IsAuto == true)
                        {
                            ActiveJobCts?.Cancel();
                        }
                    }
                    await SendMessageAsync(chatId, "Auto-publicación diaria **DESACTIVADA** y cola automática detenida.", ct);
                }
                else if (arg.StartsWith("hora", StringComparison.OrdinalIgnoreCase))
                {
                    var hourArg = arg[4..].Trim();
                    var timeParts = hourArg.Split(':');
                    if (timeParts.Length == 2 &&
                        int.TryParse(timeParts[0], out var hh) && hh >= 0 && hh <= 23 &&
                        int.TryParse(timeParts[1], out var mm) && mm >= 0 && mm <= 59)
                    {
                        State.AutoPublishHour = hh;
                        State.AutoPublishMinute = mm;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"Hora de publicación diaria fijada a las `{hh:00}:{mm:00}`.", ct);
                    }
                    else if (int.TryParse(hourArg, out var h) && h >= 0 && h <= 23)
                    {
                        State.AutoPublishHour = h;
                        State.AutoPublishMinute = 0;
                        await SaveStateAsync();
                        await SendMessageAsync(chatId, $"Hora de publicación diaria fijada a las `{h:00}:00`.", ct);
                    }
                    else
                    {
                        await SendMessageAsync(chatId, "Uso: `/auto hora 23:58` (formato 24h `HH:MM`).", ct);
                    }
                }
                else if (arg.Equals("ahora", StringComparison.OrdinalIgnoreCase))
                {
                    await RunDailyAutoPublishAsync(chatId, manual: true, ct);
                }
                else
                {
                    await SendMessageAsync(chatId,
                        $"Auto-publicación diaria: `{(State.AutoPublishEnabled ? "ON" : "OFF")}`\n" +
                        $"Hora programada: `{State.AutoPublishHour:00}:{State.AutoPublishMinute:00}`\n" +
                        $"Última ejecución: `{(State.LastAutoRunDate ?? "nunca")}`\n\n" +
                        $"Usa `/auto on`, `/auto off`, `/auto hora 23:58` o `/hoy`.", ct);
                }
                break;

            case "/hoy":
                await RunDailyAutoPublishAsync(chatId, manual: true, ct);
                break;

            case "/emision":
                await RunAiringAnimesUploadAsync(chatId, ct);
                break;

            case "/cola":
                await SendMessageAsync(chatId, BuildQueueSummary(), ct);
                break;

            case "/buscar":
                if (string.IsNullOrWhiteSpace(arg))
                {
                    await SendMessageAsync(chatId, "Uso: `/buscar Solo Leveling`", ct);
                    break;
                }
                await HandleSearchCommandAsync(chatId, arg, ct);
                break;

            case "/subir":
                if (!Uri.TryCreate(arg, UriKind.Absolute, out _))
                {
                    await SendMessageAsync(chatId, "Uso: `/subir https://animeav1.com/media/.../1`", ct);
                    break;
                }
                var directItem = new CatalogItem { Title = arg, WebStreamPageUrl = arg };
                await EnqueueJobAsync(directItem, chatId, ct);
                break;

            default:
                if (chatType == "private")
                {
                    await SendAdminMenuAsync(chatId, 0, ct);
                }
                break;
        }
    }

    private static async Task HandleSearchCommandAsync(long chatId, string query, CancellationToken ct)
    {
        var statusMsgId = await SendMessageAsync(chatId, $"Buscando *{EscapeMd(query)}*...", ct);
        var allItems = new List<CatalogItem>();

        foreach (var src in State.Sources)
        {
            try
            {
                var res = await Discovery.FetchCatalogAsync(src, query, forceLightweight: false, ct: ct);
                if (res.Items.Count > 0) allItems.AddRange(res.Items);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Search] {src}: {ex.Message}");
            }
        }

        if (allItems.Count == 0)
        {
            await EditMessageAsync(chatId, statusMsgId, $"No se encontraron resultados para *{EscapeMd(query)}*.", null, ct);
            return;
        }

        // Agrupar por serie/anime para no repetir botones
        var grouped = allItems
            .GroupBy(i => (i.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(i.Title)).Trim(), StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(g => g.First())
            .ToList();

        var key = Guid.NewGuid().ToString("N")[..8];
        SearchCache[key] = grouped;

        var buttons = grouped.Select((item, idx) => new[]
        {
            new InlineBtn(
                $"{item.AnimeTitle ?? item.Title} ({item.ReleaseGroup ?? item.Category})",
                $"s:{key}:{idx}")
        }).ToList();

        await EditMessageAsync(chatId, statusMsgId, $"Resultados para *{EscapeMd(query)}*:", buttons, ct);
    }

    private static async Task SendAdminMenuAsync(long chatId, int msgId, CancellationToken ct)
    {
        var autoText = State.AutoPublishEnabled
            ? $"⏰ Auto diario: ON ({State.AutoPublishHour:00}:{State.AutoPublishMinute:00})"
            : $"⏰ Auto diario: OFF ({State.AutoPublishHour:00}:{State.AutoPublishMinute:00})";

        var buttons = new List<InlineBtn[]>
        {
            new[]
            {
                new InlineBtn("📋 Animes de temporada", "adm:temporada:0"),
                new InlineBtn("📺 Subir en emisión (1 a 1)", "adm:emision:0")
            },
            new[]
            {
                new InlineBtn("📅 Publicar hoy (24h)", "adm:hoy:0"),
                new InlineBtn("🔍 Buscar anime", "adm:buscar:0")
            },
            new[]
            {
                new InlineBtn("🔗 Subir enlace", "adm:subir:0"),
                new InlineBtn(autoText, "adm:toggle_auto:0")
            },
            new[]
            {
                new InlineBtn("📊 Ver cola", "adm:cola:0"),
                new InlineBtn("⏹️ Cancelar cola", "adm:cancelar:0")
            },
            new[]
            {
                new InlineBtn("🗄️ Almacén (publicar)", "adm:almacen_list:0"),
                new InlineBtn("📈 Estadísticas", "adm:stats:0")
            },
            new[]
            {
                new InlineBtn("🔄 Actualizar", "adm:menu:0")
            }
        };

        int pendingCount;
        string activeTitle;
        lock (QueueLock)
        {
            pendingCount = PendingDisplay.Count;
            activeTitle = ActiveJob is not null ? EscapeMd(ActiveJob.Item.Title) : "ninguna";
        }

        var text =
            $"🎛️ *Panel de Administración — AnimeW Bot*\n\n" +
            $"• Canal público: `{(State.TargetChatId?.ToString() ?? "sin configurar")}`\n" +
            $"• Canal almacén: `{(State.StorageChatId?.ToString() ?? "sin configurar")}`\n" +
            $"• Auto diario: `{(State.AutoPublishEnabled ? $"ON ({State.AutoPublishHour:00}:{State.AutoPublishMinute:00})" : "OFF")}`\n" +
            $"• Subida activa: {activeTitle}\n" +
            $"• En cola: `{pendingCount}`";

        if (msgId > 0)
            await EditMessageAsync(chatId, msgId, text, buttons, ct);
        else
            await SendButtonsMessageAsync(chatId, text, buttons, ct);
    }

    private static async Task HandleAdminButtonAsync(long chatId, int msgId, long fromId, string op, CancellationToken ct)
    {
        switch (op)
        {
            case "menu":
                PendingAdminInput.TryRemove(fromId, out _);
                await SendAdminMenuAsync(chatId, msgId, ct);
                break;

            case "cancel_input":
                PendingAdminInput.TryRemove(fromId, out _);
                await SendAdminMenuAsync(chatId, msgId, ct);
                break;

            case "emision":
                await RunAiringAnimesUploadAsync(chatId, ct);
                break;

            case "temporada":
                await ShowSeasonalAnimesListAsync(chatId, msgId, ct);
                break;

            case "almacen_list":
                await ShowStorageAnimesPageAsync(chatId, msgId, 0, ct);
                break;

            case "stats":
                await ShowAdminStatsAsync(chatId, msgId, ct);
                break;

            case "hoy":
                await RunDailyAutoPublishAsync(chatId, manual: true, ct);
                break;

            case "toggle_auto":
                State.AutoPublishEnabled = !State.AutoPublishEnabled;
                await SaveStateAsync();
                if (!State.AutoPublishEnabled)
                {
                    lock (QueueLock)
                    {
                        PendingDisplay.RemoveAll(j => j.IsAuto);
                        if (ActiveJob?.IsAuto == true)
                            ActiveJobCts?.Cancel();
                    }
                }
                await SendAdminMenuAsync(chatId, msgId, ct);
                break;

            case "cola":
                await ShowAdminQueueAsync(chatId, msgId, ct);
                break;

            case "cancelar":
                lock (QueueLock)
                {
                    PendingDisplay.Clear();
                    ActiveBatches.Clear();
                    GlobalQueueStatusMsgId = 0;
                    GlobalQueueTotalBatches = 0;
                    GlobalQueueCompletedBatches = 0;
                    ActiveJobCts?.Cancel();
                }
                await EditMessageAsync(chatId, msgId, "⏹️ Subida actual cancelada y cola vaciada.", [[new InlineBtn("🔙 Volver al menú", "adm:menu:0")]], ct);
                break;

            case "buscar":
                PendingAdminInput[fromId] = "buscar";
                await EditMessageAsync(chatId, msgId, "🔍 *Escribe el nombre del anime que quieres buscar:*", [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;

            case "subir":
                PendingAdminInput[fromId] = "subir";
                await EditMessageAsync(chatId, msgId, "🔗 *Envía el enlace directo del episodio:*\nEjemplo: `https://animeav1.com/media/.../1`", [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;

            case "hora":
                PendingAdminInput[fromId] = "hora";
                await EditMessageAsync(chatId, msgId,
                    $"🕒 Hora actual programada: `{State.AutoPublishHour:00}:{State.AutoPublishMinute:00}`\n*Envía la nueva hora en formato 24h (`HH:MM`):*\nEjemplo: `23:58`",
                    [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;

            case "canal":
                PendingAdminInput[fromId] = "canal";
                await EditMessageAsync(chatId, msgId,
                    $"📢 Canal público actual: `{(State.TargetChatId?.ToString() ?? "sin configurar")}`\n*Envía el nuevo ID del canal público:*\nEjemplo: `-1001234567890`",
                    [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;

            case "almacen":
                PendingAdminInput[fromId] = "almacen";
                await EditMessageAsync(chatId, msgId,
                    $"🗄️ Canal almacén actual: `{(State.StorageChatId?.ToString() ?? "sin configurar")}`\n*Envía el nuevo ID del canal almacén:*\nEjemplo: `-1001234567890`",
                    [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;

            case "fuente":
                PendingAdminInput[fromId] = "fuente";
                await EditMessageAsync(chatId, msgId,
                    $"🌐 *Fuentes actuales:*\n{string.Join("\n", State.Sources.Select(s => $"• `{s}`"))}\n\n*Envía la URL de la nueva fuente para añadirla:*",
                    [[new InlineBtn("❌ Cancelar", "adm:cancel_input:0")]], ct);
                break;
        }
    }

    private static async Task HandleCallbackAsync(JsonElement cb, CancellationToken ct)
    {
        var cbId = cb.GetProperty("id").GetString() ?? "";
        var fromId = cb.TryGetProperty("from", out var fEl) && fEl.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
        var data = cb.TryGetProperty("data", out var dEl) ? dEl.GetString() ?? "" : "";
        var msg = cb.GetProperty("message");
        var chatId = msg.GetProperty("chat").GetProperty("id").GetInt64();
        var msgId = msg.GetProperty("message_id").GetInt32();

        var segs = data.Split(':');
        if (segs.Length < 3)
        {
            await AnswerCallbackAsync(cbId, ct);
            return;
        }

        var action = segs[0];
        var key = segs[1];

        if (action == "uverify")
        {
            if (!IsAdmin(fromId) && !await IsUserMemberOfAnimeWchatAsync(fromId, ct))
            {
                await AnswerCallbackAlertAsync(cbId, "❌ Aún no te has unido a @AnimeWchat. Únete primero y luego pulsa Verificar.", ct);
                return;
            }

            await AnswerCallbackAsync(cbId, ct);
            await EditMessageAsync(chatId, msgId, "✅ *¡Verificación completada! Ya puedes usar el bot.*", null, ct);

            if (PendingStartArgAfterVerify.TryRemove(fromId, out var pendingArg) && !string.IsNullOrWhiteSpace(pendingArg))
            {
                if (pendingArg.StartsWith("a_", StringComparison.Ordinal))
                {
                    await SendStoredAnimeToUserAsync(chatId, pendingArg[2..], ct);
                    return;
                }
                if (pendingArg.StartsWith("d_", StringComparison.Ordinal))
                {
                    await SendDailyBatchToUserAsync(chatId, pendingArg[2..], ct);
                    return;
                }
            }

            await SendUserMenuAsync(chatId, 0, ct);
            return;
        }

        await AnswerCallbackAsync(cbId, ct);

        if (!IsAdmin(fromId) && action is "dl" or "dlp" or "dlall" or "ureq")
        {
            if (!await IsUserMemberOfAnimeWchatAsync(fromId, ct))
            {
                await SendJoinRequiredPromptAsync(chatId, 0, ct);
                return;
            }
        }

        // Botones de descarga desde el almacén disponibles para cualquier usuario
        if (action is "dl" or "dlp" or "dlall")
        {
            await HandleUserDownloadCallbackAsync(chatId, msgId, action, key, segs[2], ct);
            return;
        }

        // Botones de usuario normal para solicitar y empezar subida de anime
        if (action == "ureq")
        {
            if (key == "ask")
            {
                PendingUserInput[fromId] = "anime_query";
                await EditMessageAsync(chatId, msgId,
                    "📩 *Solicitar anime*\n\n✍️ Escribe el nombre del anime que quieres buscar o solicitar:",
                    [[new InlineBtn("❌ Cancelar", "ureq:cancel:0")]], ct);
                return;
            }
            if (key == "cancel")
            {
                PendingUserInput.TryRemove(fromId, out _);
                await SendUserMenuAsync(chatId, msgId, ct);
                return;
            }
            if (key == "start")
            {
                await HandleUserStartUploadCallbackAsync(chatId, msgId, segs[2], ct);
                return;
            }
        }

        if (!IsAdmin(fromId)) return;

        // Botones de confirmación de solicitud en el tema del grupo
        if (action == "reqadm")
        {
            await HandleAdminRequestTopicCallbackAsync(chatId, msgId, key, segs[2], ct);
            return;
        }

        // Publicar directamente desde el almacén
        if (action == "palmp" && int.TryParse(segs[2], out var almPage))
        {
            await ShowStorageAnimesPageAsync(chatId, msgId, almPage, ct);
            return;
        }
        if (action == "pubalm")
        {
            var targetSlug = StoragePubCache.TryGetValue(key, out var mappedSlug) ? mappedSlug : key;
            await PublishStoredAnimeDirectlyAsync(chatId, targetSlug, ct);
            return;
        }

        if (action == "adm")
        {
            await HandleAdminButtonAsync(chatId, msgId, fromId, key, ct);
            return;
        }
        if (action == "qrm")
        {
            await RemoveBatchFromQueueToManualAsync(chatId, msgId, fromId, key, ct);
            return;
        }

        if (!SearchCache.TryGetValue(key, out var items))
        {
            await SendMessageAsync(chatId, "La búsqueda expiró. Pulsa *🔍 Buscar anime* en el menú.", ct);
            return;
        }

        if (action == "sp" && int.TryParse(segs[2], out var sPage))
        {
            await ShowSeasonalAnimesPageAsync(chatId, msgId, key, items, sPage, ct);
        }
        else if (action == "sa" && int.TryParse(segs[2], out var saIdx) && saIdx >= 0 && saIdx < items.Count)
        {
            await UploadSingleAnimeAllEpisodesAsync(chatId, items[saIdx], ct);
        }
        else if ((action == "s" || action == "sb") && int.TryParse(segs[2], out var animeIdx) && animeIdx >= 0 && animeIdx < items.Count)
        {
            var chosen = items[animeIdx];
            var animeName = chosen.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(chosen.Title);
            await EditMessageAsync(chatId, msgId, $"Cargando episodios de *{EscapeMd(animeName)}*...", null, ct);

            var sourceHint = Uri.TryCreate(chosen.WebStreamPageUrl, UriKind.Absolute, out var u)
                ? $"{u.Scheme}://{u.Authority}/"
                : State.Sources.FirstOrDefault();

            var eps = await Discovery.FetchAnimeEpisodesFastAsync(
                chosen.WebStreamPageUrl,
                sourceHint,
                animeName,
                chosen.CoverImageUrl,
                ct);

            if (eps.Count == 0) eps = [chosen];

            var epKey = Guid.NewGuid().ToString("N")[..8];
            SearchCache[epKey] = eps;
            await ShowEpisodesPageAsync(chatId, msgId, animeName, epKey, eps, 0, ct);
        }
        else if (action == "p" && int.TryParse(segs[2], out var page))
        {
            var animeName = items[0].AnimeTitle ?? "Episodios";
            await ShowEpisodesPageAsync(chatId, msgId, animeName, key, items, page, ct);
        }
        else if (action == "e" && int.TryParse(segs[2], out var epIdx) && epIdx >= 0 && epIdx < items.Count)
        {
            await EnqueueJobAsync(items[epIdx], chatId, ct);
        }
        else if (action == "all")
        {
            if (State.TargetChatId is null)
            {
                await SendMessageAsync(chatId, "Primero configura el canal destino: añade el bot como admin al canal y envía un mensaje ahí, o usa `/canal -100...`.", ct);
                return;
            }

            var allSorted = items
                .OrderBy(ExtractEpisodeNumber)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var animeName = allSorted[0].AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(allSorted[0].Title);
            var sortedEps = DeduplicateEpisodesForFullUpload(allSorted);
            if (sortedEps.Count == 0)
            {
                await SendMessageAsync(chatId, $"⏳ *{EscapeMd(animeName)}* ya está en la cola.", ct);
                return;
            }

            await EnqueueBatchLock.WaitAsync(ct);
            try
            {
                var batchId = $"anime_{Guid.NewGuid():N}"[..16];
                var batch = new ActiveBatch
                {
                    BatchId = batchId,
                    Kind = BatchKind.Anime,
                    TotalJobs = sortedEps.Count,
                    TargetChatId = State.TargetChatId.Value,
                    StorageChatId = State.StorageChatId ?? State.TargetChatId.Value,
                    NotifyChatId = chatId,
                    AnimeName = animeName,
                    OrderSeq = Interlocked.Increment(ref BatchSeqCounter)
                };
                ActiveBatches[batchId] = batch;
                if (ActiveBatches.Count == 1)
                {
                    GlobalQueueTotalBatches = 1;
                    GlobalQueueCompletedBatches = 0;
                }
                else
                {
                    GlobalQueueTotalBatches++;
                }

                foreach (var ep in sortedEps)
                {
                    await EnqueueJobAsync(ep, chatId, ct, silent: true, batchId: batchId);
                }
                await UpdateGlobalQueueStatusAsync(chatId, $"➕ Encolado: *{EscapeMd(animeName)}* ({sortedEps.Count} caps)", ct);
            }
            finally
            {
                EnqueueBatchLock.Release();
            }
        }
    }

    private static async Task ShowEpisodesPageAsync(
        long chatId, int msgId, string animeName, string epKey, List<CatalogItem> eps, int page, CancellationToken ct)
    {
        const int pageSize = 12;
        var totalPages = Math.Max(1, (int)Math.Ceiling(eps.Count / (double)pageSize));
        page = Math.Clamp(page, 0, totalPages - 1);

        var slice = eps.Skip(page * pageSize).Take(pageSize).ToList();
        var buttons = new List<InlineBtn[]>();

        foreach (var (ep, i) in slice.Select((e, idx) => (e, page * pageSize + idx)))
        {
            var label = !string.IsNullOrWhiteSpace(ep.EpisodeTag) ? $"{ep.EpisodeTag} · {ep.Title}" : ep.Title;
            if (label.Length > 48) label = label[..45] + "...";
            buttons.Add([new InlineBtn(label, $"e:{epKey}:{i}")]);
        }

        if (totalPages > 1)
        {
            var nav = new List<InlineBtn>();
            if (page > 0) nav.Add(new InlineBtn("⬅️ Anterior", $"p:{epKey}:{page - 1}"));
            if (page < totalPages - 1) nav.Add(new InlineBtn("Siguiente ➡️", $"p:{epKey}:{page + 1}"));
            if (nav.Count > 0) buttons.Add(nav.ToArray());
        }

        buttons.Add([new InlineBtn($"📥 Subir todos los capítulos ({eps.Count}) · 1 post", $"all:{epKey}:0")]);

        await EditMessageAsync(chatId, msgId, $"*{EscapeMd(animeName)}* ({eps.Count} eps):", buttons, ct);
    }

    private static async Task EnqueueJobAsync(CatalogItem item, long notifyChatId, CancellationToken ct, bool silent = false, bool isAuto = false, string? batchId = null)
    {
        if (State.TargetChatId is null)
        {
            await SendMessageAsync(notifyChatId, "Primero configura el canal destino: añade el bot como admin al canal y envía un mensaje ahí, o usa `/canal -100...`.", ct);
            return;
        }

        var job = new UploadJob(item, notifyChatId, IsAuto: isAuto, BatchId: batchId);
        lock (QueueLock) PendingDisplay.Add(job);
        await UploadQueue.Writer.WriteAsync(job, ct);
        if (!silent)
        {
            await SendMessageAsync(notifyChatId, $"Encolado: *{EscapeMd(item.Title)}*", ct);
        }
    }

    private static async Task RunUploadWorkerAsync(CancellationToken ct)
    {
        await foreach (var job in UploadQueue.Reader.ReadAllAsync(ct))
        {
            if (job.IsAuto && !State.AutoPublishEnabled)
            {
                lock (QueueLock) PendingDisplay.Remove(job);
                if (job.BatchId is not null && ActiveBatches.TryGetValue(job.BatchId, out var cancelledBatch))
                {
                    if (cancelledBatch.MarkOneCompleted())
                    {
                        ActiveBatches.TryRemove(job.BatchId, out _);
                        await FinalizeBatchAsync(cancelledBatch, CancellationToken.None);
                    }
                }
                continue;
            }

            CancellationTokenSource? jobCts = null;
            lock (QueueLock)
            {
                if (!PendingDisplay.Remove(job))
                {
                    // Fue cancelado de la cola antes de empezar (ej. /cancelar o /auto off)
                    continue;
                }
                ActiveJob = job;
                jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ActiveJobCts = jobCts;
            }

            try
            {
                await ProcessUploadJobAsync(job, jobCts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                await SendMessageAsync(job.NotifyChatId, $"⏹️ Cancelado: *{EscapeMd(job.Item.Title)}*", CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Upload] Error en {job.Item.Title}: {ex}");
                await SendMessageAsync(job.NotifyChatId, $"Error subiendo *{EscapeMd(job.Item.Title)}*: `{EscapeMd(ex.Message)}`", CancellationToken.None);

                if (job.BatchId is not null &&
                    ActiveBatches.TryGetValue(job.BatchId, out var failBatch) &&
                    failBatch.RequesterChatId is { } reqChatId)
                {
                    var failedCount = failBatch.IncrementFailed();
                    if ((failedCount >= 2 || failBatch.TotalJobs == 1) && failBatch.TryMarkAborted())
                    {
                        lock (QueueLock)
                        {
                            PendingDisplay.RemoveAll(j => j.BatchId == failBatch.BatchId);
                        }
                        ActiveBatches.TryRemove(failBatch.BatchId, out _);

                        var reqAnimeName = failBatch.AnimeName ?? job.Item.AnimeTitle ?? job.Item.Title;
                        var userMsg = $"❌ Los servidores de descarga fallaron para *{EscapeMd(reqAnimeName)}*, así que se canceló la subida automática.\n📩 Se creó automáticamente una solicitud para subirlo de forma manual; te avisaremos por aquí cuando esté listo.";
                        if (failBatch.UserStatusMsgId > 0)
                            await EditMessageAsync(reqChatId, failBatch.UserStatusMsgId, userMsg, null, CancellationToken.None);
                        else
                            await SendMessageAsync(reqChatId, userMsg, CancellationToken.None);

                        await SendMessageAsync(job.NotifyChatId,
                            $"⚠️ Subida automática de *{EscapeMd(reqAnimeName)}* cancelada por fallo en los servidores. Se creó un pedido manual.",
                            CancellationToken.None);

                        await CreateManualAnimeRequestAsync(
                            reqAnimeName,
                            reqChatId,
                            reqChatId,
                            $"Usuario {reqChatId}",
                            $"Fallo de servidores en subida automática ({ex.Message})",
                            CancellationToken.None);
                    }
                }
            }
            finally
            {
                lock (QueueLock)
                {
                    ActiveJob = null;
                    ActiveJobCts = null;
                }
                jobCts?.Dispose();

                if (job.BatchId is not null && ActiveBatches.TryGetValue(job.BatchId, out var batch))
                {
                    if (batch.MarkOneCompleted())
                    {
                        ActiveBatches.TryRemove(job.BatchId, out _);
                        try
                        {
                            await FinalizeBatchAsync(batch, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[Batch] Error finalizando {batch.BatchId}: {ex.Message}");
                        }
                    }
                }
            }
        }
    }

    private static async Task ProcessUploadJobAsync(UploadJob job, CancellationToken ct)
    {
        var targetChat = State.TargetChatId ?? throw new InvalidOperationException("Canal destino no configurado.");
        var item = job.Item;
        var batch = job.BatchId is not null && ActiveBatches.TryGetValue(job.BatchId, out var b) ? b : null;

        string FormatStatus(string phaseText, double epPercent)
        {
            if (batch is null) return phaseText;
            var label = batch.Kind == BatchKind.Anime
                ? (batch.AnimeName ?? item.AnimeTitle ?? item.Title)
                : $"Estrenos {batch.DateDisplay}";
            var idx = Math.Min(batch.TotalJobs, batch.GetCompletedCount() + 1);
            var totalPct = Math.Clamp((batch.GetCompletedCount() + Math.Clamp(epPercent, 0, 100) / 100.0) / Math.Max(1, batch.TotalJobs) * 100.0, 0, 100);
            var totalAnimes = Math.Max(GlobalQueueTotalBatches, ActiveBatches.Count);
            var currentAnimeNum = Math.Min(totalAnimes, GlobalQueueCompletedBatches + 1);
            var pendingAnimes = Math.Max(0, ActiveBatches.Count - 1);
            var queueHeader = totalAnimes > 1
                ? $"📦 *Cola:* Anime {currentAnimeNum}/{totalAnimes} ({pendingAnimes} en espera)\n"
                : string.Empty;
            return $"{queueHeader}🎬 *{EscapeMd(label)}* · Cap. {idx}/{batch.TotalJobs}\n`{RenderBar(totalPct)}` {totalPct:F1}%\n{phaseText}";
        }

        int statusMsgId = 0;
        async Task UpdateProgressUiAsync(string phaseText, double epPercent)
        {
            var text = FormatStatus(phaseText, epPercent);
            if (batch is not null)
            {
                await UpdateGlobalQueueStatusAsync(job.NotifyChatId, text, ct);
                statusMsgId = GlobalQueueStatusMsgId;

                if (batch.RequesterChatId is { } reqChat && reqChat != job.NotifyChatId)
                {
                    var label = batch.AnimeName ?? item.AnimeTitle ?? item.Title;
                    var idx = Math.Min(batch.TotalJobs, batch.GetCompletedCount() + 1);
                    var totalPct = Math.Clamp((batch.GetCompletedCount() + Math.Clamp(epPercent, 0, 100) / 100.0) / Math.Max(1, batch.TotalJobs) * 100.0, 0, 100);
                    var userText = $"🎬 *{EscapeMd(label)}* · Cap. {idx}/{batch.TotalJobs}\n`{RenderBar(totalPct)}` {totalPct:F1}%\n{phaseText}";
                    if (batch.UserStatusMsgId > 0)
                        await EditMessageAsync(reqChat, batch.UserStatusMsgId, userText, null, ct);
                    else
                        batch.UserStatusMsgId = await SendMessageAsync(reqChat, userText, ct);
                }
            }
            else
            {
                if (statusMsgId > 0)
                    await EditMessageAsync(job.NotifyChatId, statusMsgId, text, null, ct);
                else
                    statusMsgId = await SendMessageAsync(job.NotifyChatId, text, ct);
            }
        }

        await UpdateProgressUiAsync($"🔍 Preparando: {EscapeMd(item.Title)}", 0);

        var safeId = Guid.NewGuid().ToString("N")[..12];
        var tmpDir = Path.Combine(DataDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        string outPath = Path.Combine(tmpDir, $"{safeId}.mp4");
        string? hlsCacheRoot = null;

        try
        {
            var (downloadedPath, actualHeight, _) = await DownloadEpisodeWithFallbacksAsync(
                item,
                tmpDir,
                safeId,
                async (msgText, pct) =>
                {
                    var uiMsg = batch is not null ? msgText : $"{msgText}\n`{RenderBar(pct)}` {pct:F1}%";
                    await UpdateProgressUiAsync(uiMsg, pct);
                },
                ct);
            outPath = downloadedPath;

            var sizeMb = new FileInfo(outPath).Length / (1024.0 * 1024.0);
            var uploadTarget = State.StorageChatId ?? targetChat;
            await UpdateProgressUiAsync(
                batch is not null
                    ? $"📤 Subiendo al almacén ({sizeMb:F1} MB): {EscapeMd(item.Title)}"
                    : $"📤 *Subiendo al almacén ({sizeMb:F1} MB):* {EscapeMd(item.Title)}\n`{RenderBar(100)}` 100%",
                99);

            var qualityLabel = actualHeight > 0 && actualHeight <= 720 ? "720p HD" : "1080p FHD";
            var caption = $"🎬 *{EscapeMd(item.Title)}*\n📺 {qualityLabel} · {sizeMb:F1} MB";

            if (job.BatchId is not null && ActiveBatches.TryGetValue(job.BatchId, out var preBatch) && preBatch.Kind == BatchKind.Anime)
            {
                if (preBatch.TryMarkHeaderStarted())
                {
                    await PublishAnimeHeaderBeforeEpisodesAsync(preBatch, item, ct);
                }
            }
            else if (job.BatchId is null && State.StorageChatId is { } stId && stId != targetChat)
            {
                var singleStored = await PrepareStoredAnimeMetadataAsync(item, null, ct);
                if (!singleStored.StorageCardPosted)
                {
                    await SendAnimeCardToChatAsync(stId, singleStored, BuildPresentationCaption(singleStored, Math.Max(1, singleStored.Episodes.Count)), replyMarkup: null, ct);
                    singleStored.StorageCardPosted = true;
                    await SaveStateAsync();
                }
            }

            var uploaded = await UploadVideoToTelegramAsync(uploadTarget, outPath, item.Title, caption, ct);

            if (job.BatchId is not null && ActiveBatches.TryGetValue(job.BatchId, out var activeBatch))
            {
                activeBatch.AddUploaded(new UploadedEpisodeInfo(item, uploaded.MessageId, uploaded.FileId, sizeMb));
            }
            else if (State.StorageChatId is { } storageId && storageId != targetChat)
            {
                await RegisterAndPublishPresentationAsync(targetChat, storageId, item, uploaded.MessageId, uploaded.FileId, sizeMb, ct);
            }
            else
            {
                await PostAnimeCardIfAvailableAsync(targetChat, item, ct);
            }

            var dedupKey = BuildDedupKey(item);
            State.UploadedKeys.Add(dedupKey);
            await SaveStateAsync();

            if (batch is null)
            {
                await EditMessageAsync(job.NotifyChatId, statusMsgId, $"✅ Subido: *{EscapeMd(item.Title)}* ({sizeMb:F1} MB)", null, ct);
            }
            else
            {
                await UpdateProgressUiAsync($"✅ Guardado en almacén: {EscapeMd(item.Title)} ({sizeMb:F1} MB)", 100);
            }
        }
        finally
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            try { if (hlsCacheRoot is not null && Directory.Exists(hlsCacheRoot)) Directory.Delete(hlsCacheRoot, true); } catch { }
        }
    }

    private static async Task DownloadDirectFileAsync(
        string url,
        string? referer,
        string destPath,
        Func<double, long, long, long, Task>? onProgress,
        CancellationToken ct)
    {
        const int workers = 8;
        const long minParallelBytes = 2 * 1024 * 1024;
        const string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        long totalBytes = 0;
        var supportsRanges = false;
        try
        {
            using var probeReq = new HttpRequestMessage(HttpMethod.Get, url);
            probeReq.Headers.UserAgent.ParseAdd(ua);
            probeReq.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            if (!string.IsNullOrWhiteSpace(referer))
                probeReq.Headers.TryAddWithoutValidation("Referer", referer);

            using var probeResp = await MediaHttp.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);
            var probeType = probeResp.Content.Headers.ContentType?.MediaType ?? "";
            if (probeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                probeType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"El servidor devolvió contenido no multimedia ({probeType}).");
            }
            if (probeResp.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                probeResp.Content.Headers.ContentRange?.Length is { } len && len >= minParallelBytes)
            {
                totalBytes = len;
                supportsRanges = true;
            }
            else if (probeResp.Content.Headers.ContentLength is { } cl && cl > 0)
            {
                if (cl < 100 * 1024)
                    throw new InvalidOperationException($"El archivo del servidor es demasiado pequeño ({cl} bytes).");
                totalBytes = cl;
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
        }

        if (supportsRanges && totalBytes >= minParallelBytes)
        {
            using (var fsInit = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                fsInit.SetLength(totalBytes);
            }

            long downloaded = 0;
            long prevSampleBytes = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var handle = File.OpenHandle(destPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous);

            var chunkSize = (totalBytes + workers - 1) / workers;
            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var reporter = Task.Run(async () =>
            {
                var lastMs = 0L;
                while (!pollCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(1500, pollCts.Token).ConfigureAwait(false);
                    var nowMs = sw.ElapsedMilliseconds;
                    var cur = Interlocked.Read(ref downloaded);
                    var delta = cur - prevSampleBytes;
                    var sec = Math.Max(0.2, (nowMs - lastMs) / 1000.0);
                    prevSampleBytes = cur;
                    lastMs = nowMs;
                    var pct = Math.Clamp(cur * 100.0 / totalBytes, 0, 100);
                    if (onProgress is not null)
                        await onProgress(pct, cur, totalBytes, (long)(delta / sec));
                }
            }, pollCts.Token);

            try
            {
                var tasks = Enumerable.Range(0, workers).Select(async w =>
                {
                    var start = w * chunkSize;
                    if (start >= totalBytes) return;
                    var end = Math.Min(totalBytes - 1, start + chunkSize - 1);

                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.UserAgent.ParseAdd(ua);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                    if (!string.IsNullOrWhiteSpace(referer))
                        req.Headers.TryAddWithoutValidation("Referer", referer);

                    using var resp = await MediaHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    resp.EnsureSuccessStatusCode();
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);

                    var buf = new byte[128 * 1024];
                    var offset = start;
                    int read;
                    while ((read = await src.ReadAsync(buf, ct)) > 0)
                    {
                        await RandomAccess.WriteAsync(handle, buf.AsMemory(0, read), offset, ct);
                        offset += read;
                        Interlocked.Add(ref downloaded, read);
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
            }
            finally
            {
                pollCts.Cancel();
                try { await reporter; } catch { }
            }
            if (Interlocked.Read(ref downloaded) <= 0)
                throw new InvalidOperationException("La descarga directa paralela no recibió datos (0 bytes).");
            return;
        }

        using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, url);
        fallbackReq.Headers.UserAgent.ParseAdd(ua);
        if (!string.IsNullOrWhiteSpace(referer))
            fallbackReq.Headers.TryAddWithoutValidation("Referer", referer);

        using var fallbackResp = await MediaHttp.SendAsync(fallbackReq, HttpCompletionOption.ResponseHeadersRead, ct);
        fallbackResp.EnsureSuccessStatusCode();

        totalBytes = fallbackResp.Content.Headers.ContentLength ?? totalBytes;
        long singleDone = 0;
        long windowBytes = 0;
        var singleSw = System.Diagnostics.Stopwatch.StartNew();
        var lastReportMs = -2000L;
        var buffer = new byte[128 * 1024];

        await using var singleSrc = await fallbackResp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true);
        int singleRead;
        while ((singleRead = await singleSrc.ReadAsync(buffer, ct)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, singleRead), ct);
            singleDone += singleRead;
            windowBytes += singleRead;

            var nowMs = singleSw.ElapsedMilliseconds;
            if (onProgress is not null && nowMs - lastReportMs >= 1500)
            {
                var elapsedSec = Math.Max(0.2, (nowMs - Math.Max(0, lastReportMs)) / 1000.0);
                var bps = (long)(windowBytes / elapsedSec);
                var pct = totalBytes > 0 ? Math.Clamp(singleDone * 100.0 / totalBytes, 0, 100) : 0;
                windowBytes = 0;
                lastReportMs = nowMs;
                await onProgress(pct, singleDone, totalBytes, bps);
            }
        }
        if (singleDone <= 0)
            throw new InvalidOperationException("La descarga directa no recibió datos (0 bytes).");
    }

    private static string RenderBar(double percent)
    {
        var filled = (int)Math.Clamp(Math.Round(percent / 100.0 * 16), 0, 16);
        return "[" + new string('█', filled) + new string('░', 16 - filled) + "]";
    }

    private static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024) return $"{bytesPerSec / (1024.0 * 1024.0):F1} MB/s";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024.0:F0} KiB/s";
        return $"{bytesPerSec} B/s";
    }

    private static async Task<(int MessageId, string? FileId)> UploadVideoToTelegramAsync(long chatId, string filePath, string title, string caption, CancellationToken ct)
    {
        var fileName = SanitizeFileName(title) + Path.GetExtension(filePath);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId.ToString()), "chat_id");
            form.Add(new StringContent(caption), "caption");
            form.Add(new StringContent("Markdown"), "parse_mode");
            form.Add(new StringContent("true"), "supports_streaming");

            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, true);
            var streamContent = new StreamContent(fs);
            streamContent.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            form.Add(streamContent, "video", fileName);

            using var resp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/sendVideo", form, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if ((int)resp.StatusCode == 429 && attempt < 2)
            {
                var waitSec = TryParseRetryAfterSeconds(body);
                await Task.Delay(TimeSpan.FromSeconds(waitSec), ct);
                continue;
            }
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Telegram ({(int)resp.StatusCode}): {body}");
            }

            using var doc = JsonDocument.Parse(body);
            var res = doc.RootElement.GetProperty("result");
            var msgId = res.TryGetProperty("message_id", out var mEl) ? mEl.GetInt32() : 0;
            string? fileId = null;
            if (res.TryGetProperty("video", out var vEl) && vEl.TryGetProperty("file_id", out var vf))
                fileId = vf.GetString();
            else if (res.TryGetProperty("document", out var dEl) && dEl.TryGetProperty("file_id", out var df))
                fileId = df.GetString();
            return (msgId, fileId);
        }
        throw new InvalidOperationException("No se pudo subir el video tras reintentos por límite de Telegram.");
    }

    private static async Task RunAutoPublishLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                await MaybeSendScheduledWelcomePromoAsync(ct);
                if (!State.AutoPublishEnabled || State.TargetChatId is null) continue;

                var now = DateTimeOffset.Now;
                var todayKey = now.ToString("yyyy-MM-dd");
                if (string.Equals(State.LastAutoRunDate, todayKey, StringComparison.Ordinal))
                    continue;
                if (now.Hour < State.AutoPublishHour || (now.Hour == State.AutoPublishHour && now.Minute < State.AutoPublishMinute))
                    continue;

                State.LastAutoRunDate = todayKey;
                await SaveStateAsync();

                var adminChat = AdminIds.FirstOrDefault();
                var notifyChat = adminChat != 0 ? adminChat : State.TargetChatId.Value;
                await RunDailyAutoPublishAsync(notifyChat, manual: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { Console.WriteLine($"[Auto] {ex.Message}"); }
        }
    }

    private static async Task RunDailyAutoPublishAsync(long notifyChatId, bool manual, CancellationToken ct)
    {
        if (State.TargetChatId is null)
        {
            if (manual)
                await SendMessageAsync(notifyChatId, "Primero configura el canal destino con `/canal -100...`.", ct);
            return;
        }

        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(24);
        var toQueue = new List<CatalogItem>();
        var seenInBatch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in State.Sources)
        {
            try
            {
                var cat = await Discovery.FetchCatalogAsync(src, null, forceLightweight: false, ct: ct);
                foreach (var ep in cat.Items)
                {
                    var isLast24h = ep.PublishedAt.HasValue
                        ? ep.PublishedAt.Value >= cutoff
                        : ep.IsRecent;
                    if (!isLast24h) continue;

                    var k = BuildDedupKey(ep);
                    if (State.UploadedKeys.Contains(k)) continue;

                    var cleanName = !string.IsNullOrWhiteSpace(ep.AnimeTitle)
                        ? ep.AnimeTitle
                        : AnimeArtworkService.ExtractCleanAnimeTitle(ep.Title);
                    var epLabel = !string.IsNullOrWhiteSpace(ep.EpisodeTag) ? ep.EpisodeTag : ep.Title;
                    var semanticKey = $"{MakeSlug(cleanName)}|{epLabel.Trim().ToLowerInvariant()}";
                    if (!seenInBatch.Add(semanticKey)) continue;

                    bool alreadyQueued;
                    lock (QueueLock)
                    {
                        alreadyQueued = (ActiveJob is not null && BuildDedupKey(ActiveJob.Item) == k)
                            || PendingDisplay.Any(j => BuildDedupKey(j.Item) == k);
                    }
                    if (alreadyQueued) continue;

                    toQueue.Add(ep);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DailyAuto] {src}: {ex.Message}");
            }
        }

        if (toQueue.Count == 0)
        {
            if (manual)
                await SendMessageAsync(notifyChatId, "No hay animes nuevos en las últimas 24h para subir.", ct);
            return;
        }

        var now = DateTimeOffset.Now;
        var baseKey = now.ToString("yyyy-MM-dd");
        var batchKey = baseKey;
        var suffix = 2;
        while (State.DailyBatches.ContainsKey(batchKey) || ActiveBatches.ContainsKey($"daily_{batchKey}"))
        {
            batchKey = $"{baseKey}_{suffix++}";
        }

        var batchId = $"daily_{batchKey}";
        var batch = new ActiveBatch
        {
            BatchId = batchId,
            Kind = BatchKind.Daily,
            TotalJobs = toQueue.Count,
            TargetChatId = State.TargetChatId.Value,
            StorageChatId = State.StorageChatId ?? State.TargetChatId.Value,
            NotifyChatId = notifyChatId,
            DateDisplay = now.ToString("dd/MM/yyyy"),
            DailyKey = batchKey,
            OrderSeq = Interlocked.Increment(ref BatchSeqCounter)
        };
        ActiveBatches[batchId] = batch;

        foreach (var ep in toQueue)
        {
            await EnqueueJobAsync(ep, notifyChatId, ct, silent: true, isAuto: !manual, batchId: batchId);
        }

        await SendMessageAsync(notifyChatId,
            $"📅 Revisión 24h: encolados *{toQueue.Count}* capítulo(s). Al finalizar todos se publicará el post del día.", ct);
    }

    private static async Task RunAiringAnimesUploadAsync(long notifyChatId, CancellationToken ct)
    {
        if (State.TargetChatId is null)
        {
            await SendMessageAsync(notifyChatId, "Primero configura el canal destino con `/canal -100...`.", ct);
            return;
        }

        await SendMessageAsync(notifyChatId, "🔍 Buscando todos los animes en emisión...", ct);

        var airingAnimes = new List<(string Slug, string CleanTitle, CatalogItem Sample, string SourceUrl)>();
        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in State.Sources)
        {
            try
            {
                var cat = await Discovery.FetchCatalogAsync(src, null, forceLightweight: false, ct: ct);
                foreach (var ep in cat.Items)
                {
                    var cleanTitle = !string.IsNullOrWhiteSpace(ep.AnimeTitle)
                        ? ep.AnimeTitle
                        : AnimeArtworkService.ExtractCleanAnimeTitle(ep.Title);
                    if (string.IsNullOrWhiteSpace(cleanTitle)) continue;

                    var slug = MakeSlug(cleanTitle);
                    if (!seenSlugs.Add(slug)) continue;

                    airingAnimes.Add((slug, cleanTitle, ep, src));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Emision] {src}: {ex.Message}");
            }
        }

        if (airingAnimes.Count == 0)
        {
            await SendMessageAsync(notifyChatId, "No se encontraron animes en emisión en las fuentes.", ct);
            return;
        }

        var enqueuedAnimes = 0;
        var enqueuedEpisodes = 0;

        foreach (var (slug, cleanTitle, sample, src) in airingAnimes)
        {
            try
            {
                var eps = await Discovery.FetchAnimeEpisodesFastAsync(
                    sample.WebStreamPageUrl,
                    src,
                    cleanTitle,
                    sample.CoverImageUrl,
                    ct);

                if (eps.Count == 0) eps = [sample];

                // Filtrar por si la búsqueda devolvió capítulos de otro anime relacionado
                var matching = eps
                    .Where(e =>
                    {
                        var t = !string.IsNullOrWhiteSpace(e.AnimeTitle)
                            ? e.AnimeTitle
                            : AnimeArtworkService.ExtractCleanAnimeTitle(e.Title);
                        return MakeSlug(t) == slug;
                    })
                    .ToList();
                if (matching.Count == 0) matching = eps;

                var allSorted = matching
                    .OrderBy(ExtractEpisodeNumber)
                    .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var sorted = FilterMissingEpisodesForAnime(slug, allSorted);

                if (sorted.Count == 0) continue;

                await EnqueueBatchLock.WaitAsync(ct);
                try
                {
                    var batchId = $"anime_{Guid.NewGuid():N}"[..16];
                    var batch = new ActiveBatch
                    {
                        BatchId = batchId,
                        Kind = BatchKind.Anime,
                        TotalJobs = sorted.Count,
                        TargetChatId = State.TargetChatId.Value,
                        StorageChatId = State.StorageChatId ?? State.TargetChatId.Value,
                        NotifyChatId = notifyChatId,
                        AnimeName = cleanTitle,
                        OrderSeq = Interlocked.Increment(ref BatchSeqCounter)
                    };
                    ActiveBatches[batchId] = batch;
                    if (ActiveBatches.Count == 1)
                    {
                        GlobalQueueTotalBatches = 1;
                        GlobalQueueCompletedBatches = 0;
                    }
                    else
                    {
                        GlobalQueueTotalBatches++;
                    }

                    foreach (var ep in sorted)
                    {
                        await EnqueueJobAsync(ep, notifyChatId, ct, silent: true, batchId: batchId);
                    }
                }
                finally
                {
                    EnqueueBatchLock.Release();
                }

                enqueuedAnimes++;
                enqueuedEpisodes += sorted.Count;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Emision] Error cargando {cleanTitle}: {ex.Message}");
            }
        }

        if (enqueuedAnimes == 0)
        {
            await SendMessageAsync(notifyChatId, "✅ Todos los capítulos de los animes en emisión ya estaban subidos.", ct);
            return;
        }

        await UpdateGlobalQueueStatusAsync(notifyChatId,
            $"📺 Encolados *{enqueuedAnimes}* animes (*{enqueuedEpisodes}* capítulos en total). Iniciando...", ct);
    }

    private static async Task ShowStorageAnimesPageAsync(long chatId, int msgId, int page, CancellationToken ct)
    {
        if (page == 0 && State.TargetChatId is { } targetChat)
        {
            var toVerify = State.StoredAnimes.Values
                .Where(a => (a.Episodes.Count > 0 || !string.IsNullOrWhiteSpace(a.CoverFileId)) && a.PublicMessageId > 0)
                .OrderByDescending(a => a.UpdatedAt)
                .Take(5)
                .ToList();

            if (toVerify.Count > 0)
            {
                using var vCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                vCts.CancelAfter(TimeSpan.FromSeconds(3));
                var results = await Task.WhenAll(toVerify.Select(async item =>
                    (item, exists: await VerifyPublicMessageExistsAsync(targetChat, item, vCts.Token))));

                var changed = false;
                foreach (var (item, exists) in results)
                {
                    if (!exists)
                    {
                        item.PublicMessageId = 0;
                        changed = true;
                    }
                }
                if (changed) await SaveStateAsync();
            }
        }

        var list = State.StoredAnimes.Values
            .Where(a => (a.Episodes.Count > 0 || !string.IsNullOrWhiteSpace(a.CoverFileId)) && a.PublicMessageId <= 0)
            .OrderByDescending(a => a.UpdatedAt)
            .ThenByDescending(a => a.Episodes.Count > 0 ? a.Episodes.Max(e => e.MessageId) : 0)
            .ToList();

        if (list.Count == 0)
        {
            await EditMessageAsync(chatId, msgId, "✅ No hay animes pendientes por publicar en el almacén.",
                [[new InlineBtn("🔙 Volver al menú", "adm:menu:0")]], ct);
            return;
        }

        const int pageSize = 8;
        var totalPages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)pageSize));
        page = Math.Clamp(page, 0, totalPages - 1);

        var slice = list.Skip(page * pageSize).Take(pageSize).ToList();
        var buttons = new List<InlineBtn[]>();

        foreach (var anime in slice)
        {
            var coverIcon = (!string.IsNullOrWhiteSpace(anime.CoverUrl) || !string.IsNullOrWhiteSpace(anime.CoverFileId)) ? "🖼️" : "🆕";
            var label = $"{coverIcon} {anime.Title} ({anime.Episodes.Count} caps)";
            if (label.Length > 52) label = label[..49] + "...";
            var tok = Guid.NewGuid().ToString("N")[..8];
            StoragePubCache[tok] = anime.Slug;
            buttons.Add([new InlineBtn(label, $"pubalm:{tok}:0")]);
        }

        if (totalPages > 1)
        {
            var nav = new List<InlineBtn>();
            if (page > 0) nav.Add(new InlineBtn("⬅️ Anterior", $"palmp:{page - 1}:0"));
            if (page < totalPages - 1) nav.Add(new InlineBtn("Siguiente ➡️", $"palmp:{page + 1}:0"));
            if (nav.Count > 0) buttons.Add(nav.ToArray());
        }

        buttons.Add([new InlineBtn("🔙 Volver al menú", "adm:menu:0")]);

        await EditMessageAsync(chatId, msgId,
            $"🗄️ *Pendientes en almacén* ({list.Count} sin publicar · Pág. {page + 1}/{totalPages})\n" +
            $"Toca cualquier anime para *publicarlo en el canal principal* con su portada y ficha:",
            buttons, ct);
    }

    private static async Task PublishStoredAnimeDirectlyAsync(long notifyChatId, string slug, CancellationToken ct)
    {
        if (State.TargetChatId is not { } targetChat)
        {
            await SendMessageAsync(notifyChatId, "Primero configura el canal destino.", ct);
            return;
        }

        if (!State.StoredAnimes.TryGetValue(slug, out var stored) || (stored.Episodes.Count == 0 && string.IsNullOrWhiteSpace(stored.CoverFileId)))
        {
            await SendMessageAsync(notifyChatId, "No se encontró ese anime en el almacén.", ct);
            return;
        }

        if (stored.Episodes.Count == 0)
        {
            await SendMessageAsync(notifyChatId,
                $"⚠️ *{EscapeMd(stored.Title)}* solo tiene la portada; reenvía o sube también el video/capítulo debajo en el almacén para poder publicarlo.",
                ct);
            return;
        }

        // Asegurar que tenga portada, sinopsis y ficha completa antes de publicar
        if ((string.IsNullOrWhiteSpace(stored.CoverUrl) && string.IsNullOrWhiteSpace(stored.CoverFileId)) ||
            string.IsNullOrWhiteSpace(stored.Synopsis) || string.IsNullOrWhiteSpace(stored.Studio))
        {
            var meta = await FetchAniListExtraMetaAsync(stored.Title, ct);
            if (meta is not null)
            {
                stored.CoverUrl ??= meta.CoverUrl;
                if (string.IsNullOrWhiteSpace(stored.Synopsis) && !string.IsNullOrWhiteSpace(meta.Synopsis))
                    stored.Synopsis = CleanSynopsis(meta.Synopsis);
                if (stored.Genres.Count == 0 && meta.Genres.Count > 0)
                    stored.Genres = meta.Genres.Take(4).ToList();
                stored.Year ??= meta.Year;
                stored.MediaType ??= meta.MediaType;
                stored.SourceMaterial ??= meta.SourceMaterial;
                stored.Studio ??= meta.Studio;
                stored.AiringStatus ??= meta.AiringStatus;
                stored.TotalEpisodes ??= meta.TotalEpisodes;
            }
            if (string.IsNullOrWhiteSpace(stored.CoverUrl))
            {
                var hits = await Artwork.SuggestAnimeAsync(stored.Title, ct);
                var hit = hits.FirstOrDefault();
                if (hit is not null)
                {
                    stored.CoverUrl ??= hit.CoverUrl ?? hit.BannerUrl;
                    if (string.IsNullOrWhiteSpace(stored.Synopsis) && !string.IsNullOrWhiteSpace(hit.Synopsis))
                        stored.Synopsis = CleanSynopsis(hit.Synopsis);
                    if (stored.Genres.Count == 0 && hit.Genres.Count > 0)
                        stored.Genres = hit.Genres.Take(4).Select(TranslateGenre).ToList();
                    stored.Year ??= hit.Year;
                }
            }
        }

        stored.Episodes = stored.Episodes
            .OrderBy(e => ExtractEpisodeNumberFromText(e.EpisodeLabel) ?? ExtractEpisodeNumberFromUrl(null) ?? ExtractEpisodeNumberFromText(e.Title) ?? int.MaxValue)
            .ThenBy(e => e.EpisodeLabel, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var isManualCaption = !string.IsNullOrWhiteSpace(stored.ManualCaption);
        var caption = isManualCaption
            ? stored.ManualCaption!
            : BuildPresentationCaption(stored);
        var deepLink = $"https://t.me/{BotUsername}?start=a_{stored.Slug}";
        var replyMarkup = new
        {
            inline_keyboard = new[]
            {
                new[] { new { text = $"📥 Descargar ({stored.Episodes.Count} capítulos)", url = deepLink } }
            }
        };

        var msgId = await UpsertAnimeCardToChatAsync(targetChat, stored, stored.PublicMessageId, caption, replyMarkup, ct, useMarkdown: !isManualCaption);
        if (msgId > 0) stored.PublicMessageId = msgId;
        await SaveStateAsync();

        await SendMessageAsync(notifyChatId,
            $"✅ Publicado en el canal principal desde el almacén: *{EscapeMd(stored.Title)}* ({stored.Episodes.Count} capítulos).",
            ct);
    }

    private static async Task ShowSeasonalAnimesListAsync(long chatId, int msgId, CancellationToken ct)
    {
        await EditMessageAsync(chatId, msgId, "📋 Cargando animes de temporada...", null, ct);

        var seasonal = new List<CatalogItem>();
        var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in State.Sources)
        {
            try
            {
                var cat = await Discovery.FetchCatalogAsync(src, null, forceLightweight: false, ct: ct);
                foreach (var ep in cat.Items)
                {
                    var cleanTitle = !string.IsNullOrWhiteSpace(ep.AnimeTitle)
                        ? ep.AnimeTitle
                        : AnimeArtworkService.ExtractCleanAnimeTitle(ep.Title);
                    if (string.IsNullOrWhiteSpace(cleanTitle)) continue;

                    var slug = MakeSlug(cleanTitle);
                    if (!seenSlugs.Add(slug)) continue;

                    seasonal.Add(ep);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Temporada] {src}: {ex.Message}");
            }
        }

        if (seasonal.Count == 0)
        {
            await EditMessageAsync(chatId, msgId, "No se encontraron animes de temporada en las fuentes.",
                [[new InlineBtn("🔙 Volver al menú", "adm:menu:0")]], ct);
            return;
        }

        var seasonKey = Guid.NewGuid().ToString("N")[..8];
        SearchCache[seasonKey] = seasonal;
        await ShowSeasonalAnimesPageAsync(chatId, msgId, seasonKey, seasonal, 0, ct);
    }

    private static async Task ShowSeasonalAnimesPageAsync(
        long chatId, int msgId, string seasonKey, List<CatalogItem> items, int page, CancellationToken ct)
    {
        const int pageSize = 8;
        var totalPages = Math.Max(1, (int)Math.Ceiling(items.Count / (double)pageSize));
        page = Math.Clamp(page, 0, totalPages - 1);

        var slice = items.Skip(page * pageSize).Take(pageSize).ToList();
        var buttons = new List<InlineBtn[]>();

        foreach (var (ep, idx) in slice.Select((e, i) => (e, page * pageSize + i)))
        {
            var cleanTitle = !string.IsNullOrWhiteSpace(ep.AnimeTitle)
                ? ep.AnimeTitle
                : AnimeArtworkService.ExtractCleanAnimeTitle(ep.Title);
            var label = !string.IsNullOrWhiteSpace(ep.EpisodeTag)
                ? $"🎌 {cleanTitle} ({ep.EpisodeTag})"
                : $"🎌 {cleanTitle}";
            if (label.Length > 52) label = label[..49] + "...";

            buttons.Add([new InlineBtn(label, $"sb:{seasonKey}:{idx}")]);
            var inQueue = ActiveBatches.Values.Any(b => b.Kind == BatchKind.Anime && MakeSlug(b.AnimeName ?? "") == MakeSlug(cleanTitle));
            buttons.Add([new InlineBtn(inQueue ? "⏳ Ya en cola" : "➕ Añadir a la cola", $"sa:{seasonKey}:{idx}")]);
        }

        if (totalPages > 1)
        {
            var nav = new List<InlineBtn>();
            if (page > 0) nav.Add(new InlineBtn("⬅️ Anterior", $"sp:{seasonKey}:{page - 1}"));
            if (page < totalPages - 1) nav.Add(new InlineBtn("Siguiente ➡️", $"sp:{seasonKey}:{page + 1}"));
            if (nav.Count > 0) buttons.Add(nav.ToArray());
        }

        var queuedAnimesCount = ActiveBatches.Values.Count(b => b.Kind == BatchKind.Anime);
        buttons.Add([
            new InlineBtn($"📊 Ver cola ({queuedAnimesCount})", "adm:cola:0"),
            new InlineBtn("🔙 Volver al menú", "adm:menu:0")
        ]);

        await EditMessageAsync(chatId, msgId,
            $"📋 *Animes de temporada* ({items.Count} encontrados · Pág. {page + 1}/{totalPages}):",
            buttons, ct);
    }

    private static async Task UploadSingleAnimeAllEpisodesAsync(long notifyChatId, CatalogItem sample, CancellationToken ct)
    {
        if (State.TargetChatId is null)
        {
            await SendMessageAsync(notifyChatId, "Primero configura el canal destino.", ct);
            return;
        }

        var cleanTitle = !string.IsNullOrWhiteSpace(sample.AnimeTitle)
            ? sample.AnimeTitle
            : AnimeArtworkService.ExtractCleanAnimeTitle(sample.Title);
        var slug = MakeSlug(cleanTitle);

        var sourceHint = Uri.TryCreate(sample.WebStreamPageUrl, UriKind.Absolute, out var u)
            ? $"{u.Scheme}://{u.Authority}/"
            : State.Sources.FirstOrDefault();

        var statusMsgId = await SendMessageAsync(notifyChatId, $"🔍 Obteniendo todos los capítulos de *{EscapeMd(cleanTitle)}*...", ct);

        var eps = await Discovery.FetchAnimeEpisodesFastAsync(
            sample.WebStreamPageUrl,
            sourceHint,
            cleanTitle,
            sample.CoverImageUrl,
            ct);

        if (eps.Count == 0) eps = [sample];

        var matching = eps
            .Where(e =>
            {
                var t = !string.IsNullOrWhiteSpace(e.AnimeTitle)
                    ? e.AnimeTitle
                    : AnimeArtworkService.ExtractCleanAnimeTitle(e.Title);
                return MakeSlug(t) == slug;
            })
            .ToList();
        if (matching.Count == 0) matching = eps;

        var allSorted = matching
            .OrderBy(ExtractEpisodeNumber)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sorted = DeduplicateEpisodesForFullUpload(allSorted);

        if (sorted.Count == 0)
        {
            await EditMessageAsync(notifyChatId, statusMsgId,
                $"⏳ *{EscapeMd(cleanTitle)}* ya está en la cola.", null, ct);
            return;
        }

        await EnqueueBatchLock.WaitAsync(ct);
        try
        {
            var batchId = $"anime_{Guid.NewGuid():N}"[..16];
            var batch = new ActiveBatch
            {
                BatchId = batchId,
                Kind = BatchKind.Anime,
                TotalJobs = sorted.Count,
                TargetChatId = State.TargetChatId.Value,
                StorageChatId = State.StorageChatId ?? State.TargetChatId.Value,
                NotifyChatId = notifyChatId,
                AnimeName = cleanTitle,
                OrderSeq = Interlocked.Increment(ref BatchSeqCounter)
            };
            ActiveBatches[batchId] = batch;
            if (ActiveBatches.Count == 1)
            {
                GlobalQueueTotalBatches = 1;
                GlobalQueueCompletedBatches = 0;
            }
            else
            {
                GlobalQueueTotalBatches++;
            }

            foreach (var ep in sorted)
            {
                await EnqueueJobAsync(ep, notifyChatId, ct, silent: true, batchId: batchId);
            }
        }
        finally
        {
            EnqueueBatchLock.Release();
        }

        // Borrar el mensaje temporal de "Obteniendo..." y actualizar la barra única global
        await DeleteMessageSafeAsync(notifyChatId, statusMsgId, ct);
        await UpdateGlobalQueueStatusAsync(notifyChatId,
            $"➕ Añadido: *{EscapeMd(cleanTitle)}* ({sorted.Count} caps) · Animes en cola: *{ActiveBatches.Count}*", ct);
    }

    private static List<CatalogItem> DeduplicateEpisodesForFullUpload(List<CatalogItem> sorted)
    {
        var result = new List<CatalogItem>();
        var seenNums = new HashSet<int>();
        foreach (var e in sorted)
        {
            var epNum = ExtractEpisodeNumber(e);
            if (epNum != int.MaxValue && !seenNums.Add(epNum)) continue;

            var k = BuildDedupKey(e);
            bool alreadyQueued;
            lock (QueueLock)
            {
                alreadyQueued = (ActiveJob is not null && BuildDedupKey(ActiveJob.Item) == k)
                    || PendingDisplay.Any(j => BuildDedupKey(j.Item) == k);
            }
            if (alreadyQueued) continue;
            result.Add(e);
        }
        return result;
    }

    private static List<CatalogItem> FilterMissingEpisodesForAnime(string slug, List<CatalogItem> sorted)
    {
        State.StoredAnimes.TryGetValue(slug, out var stored);
        var existingEpNums = new HashSet<int>();
        var existingLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (stored is not null)
        {
            foreach (var ep in stored.Episodes)
            {
                if (ep.MessageId <= 0 && string.IsNullOrWhiteSpace(ep.FileId)) continue;
                if (!string.IsNullOrWhiteSpace(ep.EpisodeLabel))
                    existingLabels.Add(ep.EpisodeLabel.Trim());
                var num = ExtractEpisodeNumberFromText(ep.EpisodeLabel) ?? ExtractEpisodeNumberFromText(ep.Title);
                if (num.HasValue) existingEpNums.Add(num.Value);
            }
        }

        var result = new List<CatalogItem>();
        var seenNums = new HashSet<int>();
        foreach (var e in sorted)
        {
            var epLabel = (!string.IsNullOrWhiteSpace(e.EpisodeTag) ? e.EpisodeTag! : e.Title).Trim();
            var epNum = ExtractEpisodeNumber(e);

            if (epNum != int.MaxValue)
            {
                if (existingEpNums.Contains(epNum)) continue;
                if (!seenNums.Add(epNum)) continue;
            }
            else if (existingLabels.Contains(epLabel))
            {
                continue;
            }

            var k = BuildDedupKey(e);
            bool alreadyQueued;
            lock (QueueLock)
            {
                alreadyQueued = (ActiveJob is not null && BuildDedupKey(ActiveJob.Item) == k)
                    || PendingDisplay.Any(j => BuildDedupKey(j.Item) == k);
            }
            if (alreadyQueued) continue;

            result.Add(e);
        }
        return result;
    }

    private static async Task UpdateGlobalQueueStatusAsync(long chatId, string text, CancellationToken ct)
    {
        if (GlobalQueueStatusMsgId > 0 && GlobalQueueNotifyChatId == chatId)
        {
            await EditMessageAsync(chatId, GlobalQueueStatusMsgId, text, null, ct);
        }
        else
        {
            GlobalQueueNotifyChatId = chatId;
            GlobalQueueStatusMsgId = await SendMessageAsync(chatId, text, ct);
        }
    }

    private static async Task DeleteMessageSafeAsync(long chatId, int messageId, CancellationToken ct)
    {
        if (messageId <= 0) return;
        try
        {
            var payload = new { chat_id = chatId, message_id = messageId };
            await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/deleteMessage",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
        }
        catch { }
    }

    private static async Task ShowAdminQueueAsync(long chatId, int msgId, CancellationToken ct)
    {
        var batches = ActiveBatches.Values.OrderBy(b => b.OrderSeq).ToList();
        var sb = new StringBuilder();
        var buttons = new List<InlineBtn[]>();

        if (batches.Count == 0)
        {
            sb.AppendLine("📭 *Cola vacía*");
            sb.AppendLine("No hay animes subiéndose ni en espera.");
        }
        else
        {
            var totalRemainingCaps = batches.Sum(b => Math.Max(0, b.TotalJobs - b.GetCompletedCount()));
            sb.AppendLine($"📦 *Cola de subida ({batches.Count} anime(s) · {totalRemainingCaps} caps restantes):*\n");

            var pos = 0;
            foreach (var b in batches)
            {
                pos++;
                var isRunning = ActiveJob?.BatchId == b.BatchId;
                var name = b.Kind == BatchKind.Anime
                    ? (b.AnimeName ?? "Anime")
                    : $"Estrenos {b.DateDisplay}";
                var done = b.GetCompletedCount();
                var icon = isRunning ? "▶️" : $"#{pos}";
                var reqNote = b.RequesterChatId.HasValue ? $" · 👤 `{b.RequesterChatId.Value}`" : "";

                sb.AppendLine($"{icon} *{EscapeMd(name)}* ({done}/{b.TotalJobs} caps){reqNote}");

                var btnLabel = name.Length > 32 ? name[..29] + "..." : name;
                buttons.Add([new InlineBtn($"❌ Quitar: {btnLabel}", $"qrm:{b.BatchId}:0")]);
            }

            lock (QueueLock)
            {
                if (ActiveJob is not null)
                    sb.AppendLine($"\n🎬 *Capítulo actual:* {EscapeMd(ActiveJob.Item.Title)}");
            }
        }

        buttons.Add([new InlineBtn("🔄 Actualizar cola", "adm:cola:0"), new InlineBtn("🔙 Volver al menú", "adm:menu:0")]);
        await EditMessageAsync(chatId, msgId, sb.ToString(), buttons, ct);
    }

    private static async Task RemoveBatchFromQueueToManualAsync(long chatId, int msgId, long adminId, string batchId, CancellationToken ct)
    {
        if (!ActiveBatches.TryRemove(batchId, out var batch))
        {
            await ShowAdminQueueAsync(chatId, msgId, ct);
            return;
        }

        batch.TryMarkAborted();

        lock (QueueLock)
        {
            PendingDisplay.RemoveAll(j => j.BatchId == batchId);
            if (ActiveJob?.BatchId == batchId)
            {
                ActiveJobCts?.Cancel();
            }
        }

        var animeName = batch.Kind == BatchKind.Anime
            ? (batch.AnimeName ?? "Anime")
            : $"Estrenos {batch.DateDisplay}";

        await UpdateQueuedUsersPositionsAsync(ct);

        if (batch.RequesterChatId is { } reqChatId)
        {
            var userMsg = $"⏹️ *{EscapeMd(animeName)}* fue movido de la cola automática a *subida manual*.\n📩 Te avisaremos por aquí en cuanto esté subido.";
            if (batch.UserStatusMsgId > 0)
                await EditMessageAsync(reqChatId, batch.UserStatusMsgId, userMsg, null, ct);
            else
                await SendMessageAsync(reqChatId, userMsg, ct);

            await CreateManualAnimeRequestAsync(
                animeName,
                reqChatId,
                reqChatId,
                $"Usuario {reqChatId}",
                "Quitado de la cola para subida manual",
                ct);
        }
        else
        {
            await CreateManualAnimeRequestAsync(
                animeName,
                adminId,
                chatId,
                "Admin",
                "Quitado de la cola para subida manual",
                ct);
        }

        await ShowAdminQueueAsync(chatId, msgId, ct);
    }

    private static string BuildQueueSummary()
    {
        var sb = new StringBuilder();
        var batches = ActiveBatches.Values.OrderBy(b => b.OrderSeq).ToList();

        if (batches.Count > 0)
        {
            var current = batches.FirstOrDefault(b => ActiveJob?.BatchId == b.BatchId) ?? batches[0];
            var curName = current.Kind == BatchKind.Anime
                ? (current.AnimeName ?? "Anime")
                : $"Estrenos {current.DateDisplay}";
            var pendingAnimes = Math.Max(0, batches.Count - 1);
            var totalRemainingCaps = batches.Sum(b => Math.Max(0, b.TotalJobs - b.GetCompletedCount()));

            sb.AppendLine($"📦 *Animes en cola:* {batches.Count} ({totalRemainingCaps} capítulos pendientes)");
            sb.AppendLine($"▶️ *Subiendo ahora:* {EscapeMd(curName)} ({current.GetCompletedCount()}/{current.TotalJobs} caps)");
            if (pendingAnimes > 0)
                sb.AppendLine($"⏳ *En espera:* {pendingAnimes} anime(s)");
            sb.AppendLine();
        }

        lock (QueueLock)
        {
            if (ActiveJob is not null)
                sb.AppendLine($"🎬 *Capítulo actual:* {EscapeMd(ActiveJob.Item.Title)}");
            else if (batches.Count == 0)
                sb.AppendLine("• Cola vacía");
        }

        return sb.ToString();
    }

    private static async Task PublishAnimeHeaderBeforeEpisodesAsync(ActiveBatch batch, CatalogItem sample, CancellationToken ct)
    {
        try
        {
            var stored = await PrepareStoredAnimeMetadataAsync(sample, batch.AnimeName, ct);
            var displayCount = Math.Max(stored.Episodes.Count, batch.TotalJobs);
            var caption = BuildPresentationCaption(stored, displayCount);

            // Publicar imagen + ficha primero en el almacén; al canal público se publica al terminar todos los capítulos
            await SendAnimeCardToChatAsync(batch.StorageChatId, stored, caption, replyMarkup: null, ct);
            stored.StorageCardPosted = true;

            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Header] Error publicando ficha previa: {ex.Message}");
        }
    }

    private static async Task<StoredAnime> PrepareStoredAnimeMetadataAsync(CatalogItem item, string? overrideTitle, CancellationToken ct)
    {
        await Artwork.EnrichCatalogItemsAsync([item], ct, onlyMissingCovers: false);
        var cleanTitle = !string.IsNullOrWhiteSpace(overrideTitle)
            ? overrideTitle
            : (!string.IsNullOrWhiteSpace(item.AnimeTitle)
                ? item.AnimeTitle
                : AnimeArtworkService.ExtractCleanAnimeTitle(item.Title));

        var cover = item.CoverImageUrl ?? item.BannerImageUrl;
        var synopsis = item.Synopsis;
        var genres = item.Genres;
        var year = item.Year;
        var score = item.AverageScore;

        if (string.IsNullOrWhiteSpace(cover) || string.IsNullOrWhiteSpace(synopsis))
        {
            var hits = await Artwork.SuggestAnimeAsync(cleanTitle, ct);
            var hit = hits.FirstOrDefault();
            if (hit is not null)
            {
                cover ??= hit.CoverUrl ?? hit.BannerUrl;
                if (string.IsNullOrWhiteSpace(synopsis)) synopsis = hit.Synopsis;
                if (genres.Count == 0) genres = hit.Genres;
                year ??= hit.Year;
                score ??= hit.AverageScore;
            }
        }

        var extraMeta = await FetchAniListExtraMetaAsync(cleanTitle, ct);
        if (extraMeta is not null)
        {
            cover ??= extraMeta.CoverUrl;
            if (string.IsNullOrWhiteSpace(synopsis)) synopsis = extraMeta.Synopsis;
            if (genres.Count == 0 && extraMeta.Genres.Count > 0) genres = extraMeta.Genres;
            year ??= extraMeta.Year;
        }

        if (cover is not null && cover.StartsWith("/api/proxy-image?url=", StringComparison.OrdinalIgnoreCase))
        {
            cover = Uri.UnescapeDataString(cover["/api/proxy-image?url=".Length..]);
        }

        var slug = MakeSlug(cleanTitle);
        if (!State.StoredAnimes.TryGetValue(slug, out var stored))
        {
            stored = new StoredAnime
            {
                Slug = slug,
                Title = cleanTitle,
                CoverUrl = cover,
                Year = year,
                Score = score,
                Genres = genres.Take(4).Select(TranslateGenre).ToList(),
                Synopsis = CleanSynopsis(synopsis),
                MediaType = extraMeta?.MediaType,
                SourceMaterial = extraMeta?.SourceMaterial,
                Studio = extraMeta?.Studio,
                AiringStatus = extraMeta?.AiringStatus,
                TotalEpisodes = extraMeta?.TotalEpisodes
            };
            State.StoredAnimes[slug] = stored;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(cover)) stored.CoverUrl ??= cover;
            if (string.IsNullOrWhiteSpace(stored.Synopsis) && !string.IsNullOrWhiteSpace(synopsis))
                stored.Synopsis = CleanSynopsis(synopsis);
            if (stored.Genres.Count == 0 && genres.Count > 0)
                stored.Genres = genres.Take(4).Select(TranslateGenre).ToList();
            stored.Year ??= year;
            stored.MediaType ??= extraMeta?.MediaType;
            stored.SourceMaterial ??= extraMeta?.SourceMaterial;
            stored.Studio ??= extraMeta?.Studio;
            stored.AiringStatus ??= extraMeta?.AiringStatus;
            stored.TotalEpisodes ??= extraMeta?.TotalEpisodes;
            stored.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return stored;
    }

    private static async Task<bool> VerifyPublicMessageExistsAsync(long targetChatId, StoredAnime stored, CancellationToken ct)
    {
        if (stored.PublicMessageId <= 0) return false;
        try
        {
            var deepLink = $"https://t.me/{BotUsername}?start=a_{stored.Slug}";
            var payload = new
            {
                chat_id = targetChatId,
                message_id = stored.PublicMessageId,
                reply_markup = new
                {
                    inline_keyboard = new[]
                    {
                        new[] { new { text = $"📥 Descargar ({stored.Episodes.Count} capítulos)", url = deepLink } }
                    }
                }
            };
            using var resp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/editMessageReplyMarkup",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
            if (resp.IsSuccessStatusCode) return true;

            var body = await resp.Content.ReadAsStringAsync(ct);
            if (body.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                return true;
            if (body.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("MESSAGE_ID_INVALID", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
        catch
        {
            return true;
        }
    }

    private static async Task<int> UpsertAnimeCardToChatAsync(long chatId, StoredAnime stored, int existingMessageId, string caption, object? replyMarkup, CancellationToken ct, bool useMarkdown = true)
    {
        var hasPhoto = !string.IsNullOrWhiteSpace(stored.CoverFileId) ||
                       (!string.IsNullOrWhiteSpace(stored.CoverUrl) && Uri.TryCreate(stored.CoverUrl, UriKind.Absolute, out _));
        if (existingMessageId > 0)
        {
            var editEndpoint = hasPhoto ? "editMessageCaption" : "editMessageText";
            object editPayload = hasPhoto
                ? (useMarkdown
                    ? (replyMarkup is not null
                        ? new { chat_id = chatId, message_id = existingMessageId, caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                        : new { chat_id = chatId, message_id = existingMessageId, caption, parse_mode = "Markdown" })
                    : (replyMarkup is not null
                        ? new { chat_id = chatId, message_id = existingMessageId, caption, reply_markup = replyMarkup }
                        : new { chat_id = chatId, message_id = existingMessageId, caption }))
                : (useMarkdown
                    ? (replyMarkup is not null
                        ? new { chat_id = chatId, message_id = existingMessageId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                        : new { chat_id = chatId, message_id = existingMessageId, text = caption, parse_mode = "Markdown" })
                    : (replyMarkup is not null
                        ? new { chat_id = chatId, message_id = existingMessageId, text = caption, reply_markup = replyMarkup }
                        : new { chat_id = chatId, message_id = existingMessageId, text = caption }));

            using var editResp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/{editEndpoint}",
                new StringContent(JsonSerializer.Serialize(editPayload), Encoding.UTF8, "application/json"),
                ct);
            if (editResp.IsSuccessStatusCode)
                return existingMessageId;
        }

        return await SendAnimeCardToChatAsync(chatId, stored, caption, replyMarkup, ct, useMarkdown);
    }

    private static async Task<int> SendAnimeCardToChatAsync(long chatId, StoredAnime stored, string caption, object? replyMarkup, CancellationToken ct, bool useMarkdown = true)
    {
        var photoTarget = !string.IsNullOrWhiteSpace(stored.CoverFileId)
            ? stored.CoverFileId
            : (!string.IsNullOrWhiteSpace(stored.CoverUrl) && Uri.TryCreate(stored.CoverUrl, UriKind.Absolute, out _) ? stored.CoverUrl : null);

        if (!string.IsNullOrWhiteSpace(photoTarget))
        {
            object photoPayload = useMarkdown
                ? (replyMarkup is not null
                    ? new { chat_id = chatId, photo = photoTarget, caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                    : new { chat_id = chatId, photo = photoTarget, caption, parse_mode = "Markdown" })
                : (replyMarkup is not null
                    ? new { chat_id = chatId, photo = photoTarget, caption, reply_markup = replyMarkup }
                    : new { chat_id = chatId, photo = photoTarget, caption });

            using var resp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendPhoto",
                new StringContent(JsonSerializer.Serialize(photoPayload), Encoding.UTF8, "application/json"),
                ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                    return m.GetInt32();
                return 0;
            }
        }

        object txtPayload = useMarkdown
            ? (replyMarkup is not null
                ? new { chat_id = chatId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                : new { chat_id = chatId, text = caption, parse_mode = "Markdown" })
            : (replyMarkup is not null
                ? new { chat_id = chatId, text = caption, reply_markup = replyMarkup }
                : new { chat_id = chatId, text = caption });

        using var txtResp = await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(txtPayload), Encoding.UTF8, "application/json"),
            ct);
        var txtBody = await txtResp.Content.ReadAsStringAsync(ct);
        if (txtResp.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(txtBody);
            if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                return m.GetInt32();
        }
        return 0;
    }

    private static async Task FinalizeBatchAsync(ActiveBatch batch, CancellationToken ct)
    {
        var uploaded = batch.GetUploadedSnapshot();
        if (uploaded.Count == 0)
        {
            await SendMessageAsync(batch.NotifyChatId, "⚠️ El lote terminó sin capítulos subidos.", ct);
            return;
        }

        if (batch.Kind == BatchKind.Anime)
        {
            var firstItem = uploaded[0].Item;
            var cleanTitle = !string.IsNullOrWhiteSpace(batch.AnimeName)
                ? batch.AnimeName
                : (!string.IsNullOrWhiteSpace(firstItem.AnimeTitle)
                    ? firstItem.AnimeTitle
                    : AnimeArtworkService.ExtractCleanAnimeTitle(firstItem.Title));

            await Artwork.EnrichCatalogItemsAsync([firstItem], ct, onlyMissingCovers: false);
            var cover = firstItem.CoverImageUrl ?? firstItem.BannerImageUrl;
            var synopsis = firstItem.Synopsis;
            var genres = firstItem.Genres;
            var year = firstItem.Year;
            var score = firstItem.AverageScore;

            if (string.IsNullOrWhiteSpace(cover) || string.IsNullOrWhiteSpace(synopsis))
            {
                var hits = await Artwork.SuggestAnimeAsync(cleanTitle, ct);
                var hit = hits.FirstOrDefault();
                if (hit is not null)
                {
                    cover ??= hit.CoverUrl ?? hit.BannerUrl;
                    if (string.IsNullOrWhiteSpace(synopsis)) synopsis = hit.Synopsis;
                    if (genres.Count == 0) genres = hit.Genres;
                    year ??= hit.Year;
                    score ??= hit.AverageScore;
                }
            }

            var extraMeta = await FetchAniListExtraMetaAsync(cleanTitle, ct);
            if (extraMeta is not null)
            {
                cover ??= extraMeta.CoverUrl;
                if (string.IsNullOrWhiteSpace(synopsis)) synopsis = extraMeta.Synopsis;
                if (genres.Count == 0 && extraMeta.Genres.Count > 0) genres = extraMeta.Genres;
                year ??= extraMeta.Year;
            }

            if (cover is not null && cover.StartsWith("/api/proxy-image?url=", StringComparison.OrdinalIgnoreCase))
            {
                cover = Uri.UnescapeDataString(cover["/api/proxy-image?url=".Length..]);
            }

            var slug = MakeSlug(cleanTitle);
            if (!State.StoredAnimes.TryGetValue(slug, out var stored))
            {
                stored = new StoredAnime
                {
                    Slug = slug,
                    Title = cleanTitle,
                    CoverUrl = cover,
                    Year = year,
                    Score = score,
                    Genres = genres.Take(4).Select(TranslateGenre).ToList(),
                    Synopsis = CleanSynopsis(synopsis),
                    MediaType = extraMeta?.MediaType,
                    SourceMaterial = extraMeta?.SourceMaterial,
                    Studio = extraMeta?.Studio,
                    AiringStatus = extraMeta?.AiringStatus,
                    TotalEpisodes = extraMeta?.TotalEpisodes
                };
                State.StoredAnimes[slug] = stored;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(cover)) stored.CoverUrl ??= cover;
                if (string.IsNullOrWhiteSpace(stored.Synopsis) && !string.IsNullOrWhiteSpace(synopsis))
                    stored.Synopsis = CleanSynopsis(synopsis);
                if (stored.Genres.Count == 0 && genres.Count > 0)
                    stored.Genres = genres.Take(4).Select(TranslateGenre).ToList();
                stored.Year ??= year;
                stored.MediaType ??= extraMeta?.MediaType;
                stored.SourceMaterial ??= extraMeta?.SourceMaterial;
                stored.Studio ??= extraMeta?.Studio;
                stored.AiringStatus ??= extraMeta?.AiringStatus;
                stored.TotalEpisodes ??= extraMeta?.TotalEpisodes;
            }

            foreach (var u in uploaded.OrderBy(x => ExtractEpisodeNumber(x.Item)))
            {
                var epLabel = !string.IsNullOrWhiteSpace(u.Item.EpisodeTag) ? u.Item.EpisodeTag! : u.Item.Title;
                stored.Episodes.RemoveAll(e => string.Equals(e.EpisodeLabel, epLabel, StringComparison.OrdinalIgnoreCase));
                stored.Episodes.Add(new StoredEpisode
                {
                    Title = u.Item.Title,
                    EpisodeLabel = epLabel,
                    StorageChatId = batch.StorageChatId,
                    MessageId = u.StorageMessageId,
                    FileId = u.FileId,
                    SizeMb = u.SizeMb
                });
            }

            stored.Episodes = stored.Episodes
                .OrderBy(e => ExtractEpisodeNumberFromText(e.EpisodeLabel) ?? ExtractEpisodeNumberFromText(e.Title) ?? int.MaxValue)
                .ThenBy(e => e.EpisodeLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var caption = !string.IsNullOrWhiteSpace(stored.ManualCaption)
            ? stored.ManualCaption
            : BuildPresentationCaption(stored);
            var deepLink = $"https://t.me/{BotUsername}?start=a_{slug}";
            var replyMarkup = new
            {
                inline_keyboard = new[]
                {
                    new[] { new { text = $"📥 Descargar ({stored.Episodes.Count} capítulos)", url = deepLink } }
                }
            };

            if (stored.PublicMessageId > 0)
            {
                var editEndpoint = !string.IsNullOrWhiteSpace(stored.CoverUrl) ? "editMessageCaption" : "editMessageText";
                object editPayload = !string.IsNullOrWhiteSpace(stored.CoverUrl)
                    ? new { chat_id = batch.TargetChatId, message_id = stored.PublicMessageId, caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                    : new { chat_id = batch.TargetChatId, message_id = stored.PublicMessageId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup };

                using var editResp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/{editEndpoint}",
                    new StringContent(JsonSerializer.Serialize(editPayload), Encoding.UTF8, "application/json"),
                    ct);
                if (editResp.IsSuccessStatusCode)
                {
                    await SaveStateAsync();
                    Interlocked.Increment(ref GlobalQueueCompletedBatches);
                    await NotifyBatchRequesterCompletedAsync(batch, cleanTitle, slug, uploaded.Count, ct);
                    await UpdateQueuedUsersPositionsAsync(ct);
                    await ReportBatchCompletionToGlobalStatusAsync(batch.NotifyChatId,
                        $"✅ *{EscapeMd(cleanTitle)}* ({uploaded.Count}/{batch.TotalJobs} caps) publicado en el canal principal.", ct);
                    return;
                }
            }

            var posted = false;
            if (!string.IsNullOrWhiteSpace(stored.CoverUrl) && Uri.TryCreate(stored.CoverUrl, UriKind.Absolute, out _))
            {
                var photoPayload = new { chat_id = batch.TargetChatId, photo = stored.CoverUrl, caption, parse_mode = "Markdown", reply_markup = replyMarkup };
                using var resp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendPhoto",
                    new StringContent(JsonSerializer.Serialize(photoPayload), Encoding.UTF8, "application/json"),
                    ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                        stored.PublicMessageId = m.GetInt32();
                    posted = true;
                }
            }

            if (!posted)
            {
                var txtPayload = new { chat_id = batch.TargetChatId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup };
                using var txtResp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendMessage",
                    new StringContent(JsonSerializer.Serialize(txtPayload), Encoding.UTF8, "application/json"),
                    ct);
                var txtBody = await txtResp.Content.ReadAsStringAsync(ct);
                if (txtResp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(txtBody);
                    if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                        stored.PublicMessageId = m.GetInt32();
                }
            }

            await SaveStateAsync();
            Interlocked.Increment(ref GlobalQueueCompletedBatches);
            await NotifyBatchRequesterCompletedAsync(batch, cleanTitle, slug, uploaded.Count, ct);
            await UpdateQueuedUsersPositionsAsync(ct);
            await ReportBatchCompletionToGlobalStatusAsync(batch.NotifyChatId,
                $"✅ *{EscapeMd(cleanTitle)}* ({uploaded.Count}/{batch.TotalJobs} caps) publicado en el canal principal.", ct);
            return;
        }

        if (batch.Kind == BatchKind.Daily)
        {
            var dailyKey = batch.DailyKey ?? DateTimeOffset.Now.ToString("yyyy-MM-dd");
            var dailyEpisodes = new List<StoredEpisode>();
            var citedLines = new List<string>();

            foreach (var u in uploaded)
            {
                var cleanTitle = !string.IsNullOrWhiteSpace(u.Item.AnimeTitle)
                    ? u.Item.AnimeTitle
                    : AnimeArtworkService.ExtractCleanAnimeTitle(u.Item.Title);
                var epLabel = !string.IsNullOrWhiteSpace(u.Item.EpisodeTag) ? u.Item.EpisodeTag! : u.Item.Title;

                var storedEp = new StoredEpisode
                {
                    Title = u.Item.Title,
                    EpisodeLabel = epLabel,
                    StorageChatId = batch.StorageChatId,
                    MessageId = u.StorageMessageId,
                    FileId = u.FileId,
                    SizeMb = u.SizeMb
                };
                dailyEpisodes.Add(storedEp);
                citedLines.Add($"• *{EscapeMd(cleanTitle)}* — {EscapeMd(epLabel)}");

                var slug = MakeSlug(cleanTitle);
                if (!State.StoredAnimes.TryGetValue(slug, out var stored))
                {
                    stored = new StoredAnime { Slug = slug, Title = cleanTitle };
                    State.StoredAnimes[slug] = stored;
                }
                stored.Episodes.RemoveAll(e => string.Equals(e.EpisodeLabel, epLabel, StringComparison.OrdinalIgnoreCase));
                stored.Episodes.Add(storedEp);
            }

            var dailyBatch = new DailyBatch
            {
                Key = dailyKey,
                DateDisplay = batch.DateDisplay ?? DateTimeOffset.Now.ToString("dd/MM/yyyy"),
                Episodes = dailyEpisodes
            };

            var sb = new StringBuilder();
            sb.AppendLine($"📅 *Animes del día ({EscapeMd(dailyBatch.DateDisplay)})*");
            sb.AppendLine();
            sb.AppendLine($"🎬 *Estrenos de las últimas 24h ({dailyEpisodes.Count} capítulos):*");

            var addedCount = 0;
            foreach (var line in citedLines)
            {
                if (sb.Length + line.Length > 3800)
                {
                    sb.AppendLine($"... y {citedLines.Count - addedCount} más");
                    break;
                }
                sb.AppendLine(line);
                addedCount++;
            }

            sb.AppendLine();
            sb.Append("📺 Calidad: *1080p FHD*");

            var deepLink = $"https://t.me/{BotUsername}?start=d_{dailyKey}";
            var replyMarkup = new
            {
                inline_keyboard = new[]
                {
                    new[] { new { text = $"📥 Descargar animes del día ({dailyEpisodes.Count})", url = deepLink } }
                }
            };

            var txtPayload = new
            {
                chat_id = batch.TargetChatId,
                text = sb.ToString(),
                parse_mode = "Markdown",
                reply_markup = replyMarkup
            };
            using var resp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(txtPayload), Encoding.UTF8, "application/json"),
                ct);
            var respBody = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(respBody);
                if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                    dailyBatch.PublicMessageId = m.GetInt32();
            }

            State.DailyBatches[dailyKey] = dailyBatch;
            if (State.DailyBatches.Count > 60)
            {
                foreach (var oldKey in State.DailyBatches.Keys.OrderBy(k => k).Take(State.DailyBatches.Count - 60).ToList())
                    State.DailyBatches.Remove(oldKey);
            }

            // Compartir también el resumen diario en @AnimeWchat
            try
            {
                object groupTarget = State.WelcomeGroupChatId is { } wgId ? wgId : "@AnimeWchat";
                var groupPayload = new
                {
                    chat_id = groupTarget,
                    text = sb.ToString(),
                    parse_mode = "Markdown",
                    reply_markup = replyMarkup
                };
                await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendMessage",
                    new StringContent(JsonSerializer.Serialize(groupPayload), Encoding.UTF8, "application/json"),
                    ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DailyGroupPost] {ex.Message}");
            }
            await SaveStateAsync();
            Interlocked.Increment(ref GlobalQueueCompletedBatches);
            await ReportBatchCompletionToGlobalStatusAsync(batch.NotifyChatId,
                $"✅ Post del día publicado (*{dailyEpisodes.Count}* capítulos de *{EscapeMd(dailyBatch.DateDisplay)}*).", ct);
        }
    }

    private static async Task NotifyBatchRequesterCompletedAsync(ActiveBatch batch, string cleanTitle, string slug, int uploadedCount, CancellationToken ct)
    {
        if (batch.RequesterChatId is not { } reqChat) return;

        var doneMsg = $"✅ *{EscapeMd(cleanTitle)}* ({uploadedCount} capítulos) ya está completamente subido y publicado en el canal principal.";
        if (batch.UserStatusMsgId > 0 && reqChat != batch.NotifyChatId)
        {
            await EditMessageAsync(reqChat, batch.UserStatusMsgId, doneMsg, null, ct);
        }

        var deepLink = $"https://t.me/{BotUsername}?start=a_{slug}";
        var payload = new
        {
            chat_id = reqChat,
            text = $"🎉 ¡Tu anime *{EscapeMd(cleanTitle)}* ya está listo para descargar!",
            parse_mode = "Markdown",
            reply_markup = new
            {
                inline_keyboard = new[]
                {
                    new[] { new { text = $"📥 Descargar ({uploadedCount} capítulos)", url = deepLink } }
                }
            }
        };
        await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
    }

    private static async Task UpdateQueuedUsersPositionsAsync(CancellationToken ct)
    {
        var waiting = ActiveBatches.Values
            .Where(b => b.RequesterChatId.HasValue && b.UserStatusMsgId > 0 && ActiveJob?.BatchId != b.BatchId)
            .OrderBy(b => b.OrderSeq)
            .ToList();

        if (waiting.Count == 0) return;
        var orderedAll = ActiveBatches.Values.OrderBy(b => b.OrderSeq).ToList();

        foreach (var b in waiting)
        {
            var pos = orderedAll.FindIndex(x => x.BatchId == b.BatchId) + 1;
            if (pos <= 0 || b.RequesterChatId is not { } reqChat) continue;
            var name = b.AnimeName ?? "Tu anime";
            var txt = pos == 1
                ? $"⏳ *{EscapeMd(name)}* está siguiente en turno. Iniciando en breve..."
                : $"⏳ Tu anime *{EscapeMd(name)}* está en cola de subida.\n📍 Posición en la cola: *#{pos}*";
            await EditMessageAsync(reqChat, b.UserStatusMsgId, txt, null, ct);
        }
    }

    private static async Task<bool> IsUserMemberOfAnimeWchatAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) return false;
        try
        {
            object targetChat = State.WelcomeGroupChatId is { } gid ? gid : "@AnimeWchat";
            var payload = new { chat_id = targetChat, user_id = userId };
            using var resp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/getChatMember",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct);
                Console.WriteLine($"[VerifyJoin] getChatMember HTTP {(int)resp.StatusCode}: {err}");
                return false;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return false;
            if (!doc.RootElement.TryGetProperty("result", out var resEl))
                return false;

            var status = resEl.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
            if (status is "creator" or "administrator" or "member")
                return true;
            if (status == "restricted")
                return resEl.TryGetProperty("is_member", out var imEl) && imEl.ValueKind == JsonValueKind.True;

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VerifyJoin] Error: {ex.Message}");
            return false;
        }
    }

    private static async Task SendJoinRequiredPromptAsync(long chatId, int editMsgId, CancellationToken ct)
    {
        var text =
            "🔒 *Acceso al bot*\n\n" +
            "Para poder usar el bot y descargar animes, primero debes unirte a nuestro grupo oficial:\n" +
            "👉 https://t.me/AnimeWchat\n\n" +
            "1️⃣ Pulsa *📢 Unirme a @AnimeWchat*\n" +
            "2️⃣ Vuelve aquí y toca *✅ Verificar*";

        var replyMarkup = new
        {
            inline_keyboard = new[]
            {
                new object[] { new { text = "📢 Unirme a @AnimeWchat", url = "https://t.me/AnimeWchat" } },
                new object[] { new { text = "✅ Verificar", callback_data = "uverify:check:0" } }
            }
        };

        var endpoint = editMsgId > 0 ? "editMessageText" : "sendMessage";
        object payload = editMsgId > 0
            ? new { chat_id = chatId, message_id = editMsgId, text, parse_mode = "Markdown", reply_markup = replyMarkup }
            : new { chat_id = chatId, text, parse_mode = "Markdown", reply_markup = replyMarkup };

        await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/{endpoint}",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
    }

    private static async Task AnswerCallbackAlertAsync(string callbackQueryId, string alertText, CancellationToken ct)
    {
        try
        {
            var payload = new { callback_query_id = callbackQueryId, text = alertText, show_alert = true };
            await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/answerCallbackQuery",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
        }
        catch { }
    }

    private static async Task MaybeSendScheduledWelcomePromoAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (State.LastGroupPromoAt is { } last && (now - last) < TimeSpan.FromHours(8))
            return;

        object target = State.WelcomeGroupChatId is { } gid ? gid : "@AnimeWchat";
        var newPromoId = await PostAnimeWchatWelcomeCardAsync(target, who: null, messageThreadId: null, ct);
        if (newPromoId > 0)
        {
            if (State.LastGroupPromoMessageId > 0 && State.LastGroupPromoMessageId != newPromoId && State.WelcomeGroupChatId is { } cleanGid)
            {
                await DeleteMessageSafeAsync(cleanGid, State.LastGroupPromoMessageId, ct);
            }
            State.LastGroupPromoMessageId = newPromoId;
            State.LastGroupPromoAt = now;
            await SaveStateAsync();
            Console.WriteLine($"[WelcomePromo] Publicación automática enviada a {target} (msg={newPromoId})");
        }
    }

    private static void TrackTelegramUser(JsonElement userEl)
    {
        if (!userEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number)
            return;
        var uid = idEl.GetInt64();
        if (uid <= 0) return;
        if (userEl.TryGetProperty("username", out var unEl))
        {
            var uname = unEl.GetString()?.Trim().TrimStart('@');
            if (!string.IsNullOrWhiteSpace(uname))
            {
                KnownUsernames[uname] = uid;
                State.KnownUsers[uname] = uid;
            }
        }
    }

    private static async Task HandleGroupModerationCommandAsync(long chatId, JsonElement msg, string cmd, string arg, CancellationToken ct)
    {
        int? threadId = msg.TryGetProperty("message_thread_id", out var mtEl) && mtEl.ValueKind == JsonValueKind.Number
            ? mtEl.GetInt32()
            : null;
        var msgId = msg.TryGetProperty("message_id", out var midEl) ? midEl.GetInt32() : 0;

        async Task ReplyAsync(string txt)
        {
            object payload = threadId.HasValue
                ? new { chat_id = chatId, message_thread_id = threadId.Value, reply_to_message_id = msgId, text = txt, parse_mode = "Markdown" }
                : new { chat_id = chatId, reply_to_message_id = msgId, text = txt, parse_mode = "Markdown" };
            await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
        }

        // Parsear tiempo si es /tmute (ej. 30m, 2h, 7d) y usuario objetivo (reply, text_mention, @username o ID)
        TimeSpan? muteDuration = null;
        string? durationLabel = null;
        var tokens = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var remainingTokens = new List<string>();

        foreach (var tok in tokens)
        {
            if (cmd == "/tmute" && muteDuration is null)
            {
                var dm = System.Text.RegularExpressions.Regex.Match(tok, @"^(\d+)\s*([mhdMHD])$");
                if (dm.Success && int.TryParse(dm.Groups[1].Value, out var val) && val > 0)
                {
                    var unit = char.ToLowerInvariant(dm.Groups[2].Value[0]);
                    muteDuration = unit switch
                    {
                        'm' => TimeSpan.FromMinutes(val),
                        'h' => TimeSpan.FromHours(val),
                        'd' => TimeSpan.FromDays(val),
                        _ => null
                    };
                    durationLabel = unit switch
                    {
                        'm' => $"{val} min",
                        'h' => $"{val} h",
                        'd' => $"{val} día(s)",
                        _ => tok
                    };
                    continue;
                }
            }
            remainingTokens.Add(tok);
        }

        if (cmd == "/tmute" && muteDuration is null)
        {
            await ReplyAsync("❌ Indica el tiempo para `/tmute`. Ejemplo:\n• `/tmute 30m` (respondiendo al mensaje)\n• `/tmute 2h @usuario`\n• `/tmute 7d @usuario`\nUnidades: `m` = minutos, `h` = horas, `d` = días.");
            return;
        }

        long targetUserId = 0;
        string targetDisplay = string.Empty;

        // 1) Respondiendo a un mensaje
        if (msg.TryGetProperty("reply_to_message", out var replyEl) &&
            replyEl.TryGetProperty("from", out var rFromEl) &&
            rFromEl.TryGetProperty("id", out var rIdEl))
        {
            targetUserId = rIdEl.GetInt64();
            var fn = rFromEl.TryGetProperty("first_name", out var fnEl) ? fnEl.GetString() ?? "Usuario" : "Usuario";
            var un = rFromEl.TryGetProperty("username", out var unEl) ? unEl.GetString() : null;
            targetDisplay = !string.IsNullOrWhiteSpace(un) ? $"{fn} (@{un})" : $"{fn} (`{targetUserId}`)";
        }
        // 2) Entity text_mention (usuarios sin @username)
        else if (msg.TryGetProperty("entities", out var entsEl) && entsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var ent in entsEl.EnumerateArray())
            {
                if (ent.TryGetProperty("type", out var et) && et.GetString() == "text_mention" &&
                    ent.TryGetProperty("user", out var uEl) && uEl.TryGetProperty("id", out var uIdEl))
                {
                    targetUserId = uIdEl.GetInt64();
                    var fn = uEl.TryGetProperty("first_name", out var fnEl) ? fnEl.GetString() ?? "Usuario" : "Usuario";
                    targetDisplay = $"{fn} (`{targetUserId}`)";
                    break;
                }
            }
        }

        // 3) @username o ID numérico en los argumentos
        if (targetUserId == 0 && remainingTokens.Count > 0)
        {
            var userTok = remainingTokens.FirstOrDefault(t => t.StartsWith('@') || long.TryParse(t, out _));
            if (!string.IsNullOrWhiteSpace(userTok))
            {
                if (long.TryParse(userTok, out var numericId) && numericId > 0)
                {
                    targetUserId = numericId;
                    targetDisplay = $"`{numericId}`";
                }
                else
                {
                    var cleanUname = userTok.TrimStart('@');
                    if (KnownUsernames.TryGetValue(cleanUname, out var cachedId) ||
                        State.KnownUsers.TryGetValue(cleanUname, out cachedId))
                    {
                        targetUserId = cachedId;
                        targetDisplay = $"@{cleanUname}";
                    }
                    else
                    {
                        await ReplyAsync($"❌ No tengo registrado el ID de `@{EscapeMd(cleanUname)}` todavía. Responde directamente a un mensaje suyo para aplicar `{cmd}`.");
                        return;
                    }
                }
            }
        }

        if (targetUserId <= 0)
        {
            await ReplyAsync($"ℹ️ Uso de `{cmd}`:\n• Responde a un mensaje del usuario con `{cmd}{(cmd == "/tmute" ? " 30m" : "")}`\n• O menciona su usuario: `{cmd}{(cmd == "/tmute" ? " 30m" : "")} @usuario`");
            return;
        }

        if (IsAdmin(targetUserId))
        {
            await ReplyAsync("⚠️ No se puede sancionar a un administrador del bot.");
            return;
        }

        try
        {
            if (cmd == "/ban")
            {
                var payload = new { chat_id = chatId, user_id = targetUserId };
                using var resp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/banChatMember",
                    new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync(ct);
                    await ReplyAsync($"❌ No se pudo banear (verifica que el bot sea admin con permiso de banear):\n`{EscapeMd(err)}`");
                    return;
                }
                await ReplyAsync($"🔨 *Usuario baneado:* {EscapeMd(targetDisplay)}");
            }
            else if (cmd == "/unban")
            {
                var payload = new { chat_id = chatId, user_id = targetUserId, only_if_banned = true };
                using var resp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/unbanChatMember",
                    new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync(ct);
                    await ReplyAsync($"❌ No se pudo desbanear:\n`{EscapeMd(err)}`");
                    return;
                }
                await ReplyAsync($"✅ *Usuario desbaneado:* {EscapeMd(targetDisplay)}");
            }
            else if (cmd is "/mute" or "/tmute")
            {
                var untilUnix = 0L;
                if (muteDuration is { } dur)
                {
                    var effective = dur < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : dur;
                    untilUnix = DateTimeOffset.UtcNow.Add(effective).ToUnixTimeSeconds();
                }

                var payload = new
                {
                    chat_id = chatId,
                    user_id = targetUserId,
                    until_date = untilUnix,
                    permissions = new
                    {
                        can_send_messages = false,
                        can_send_audios = false,
                        can_send_documents = false,
                        can_send_photos = false,
                        can_send_videos = false,
                        can_send_video_notes = false,
                        can_send_voice_notes = false,
                        can_send_polls = false,
                        can_send_other_messages = false,
                        can_add_web_page_previews = false
                    }
                };
                using var resp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/restrictChatMember",
                    new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync(ct);
                    await ReplyAsync($"❌ No se pudo mutear (verifica que el bot sea admin con permiso de restringir usuarios):\n`{EscapeMd(err)}`");
                    return;
                }
                var labelTxt = durationLabel is not null ? $" durante *{EscapeMd(durationLabel)}*" : " de forma *permanente*";
                await ReplyAsync($"🔇 *Usuario muteado*{labelTxt}: {EscapeMd(targetDisplay)}");
            }
            else if (cmd == "/warn")
            {
                await ApplyGroupWarnAsync(chatId, targetUserId, targetDisplay, "Advertencia de administrador", threadId, ct);
            }
            else if (cmd == "/unwarn")
            {
                State.UserWarns.Remove(targetUserId);
                await SaveStateAsync();
                await ReplyAsync($"✅ *Advertencias limpiadas* para {EscapeMd(targetDisplay)} (0/3).");
            }
            else if (cmd == "/unmute")
            {
                State.UserWarns.Remove(targetUserId);
                await SaveStateAsync();
                var payload = new
                {
                    chat_id = chatId,
                    user_id = targetUserId,
                    permissions = new
                    {
                        can_send_messages = true,
                        can_send_audios = true,
                        can_send_documents = true,
                        can_send_photos = true,
                        can_send_videos = true,
                        can_send_video_notes = true,
                        can_send_voice_notes = true,
                        can_send_polls = true,
                        can_send_other_messages = true,
                        can_add_web_page_previews = true
                    }
                };
                using var resp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/restrictChatMember",
                    new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var err = await resp.Content.ReadAsStringAsync(ct);
                    await ReplyAsync($"❌ No se pudo desmutear:\n`{EscapeMd(err)}`");
                    return;
                }
                await ReplyAsync($"🔊 *Usuario desmuteado:* {EscapeMd(targetDisplay)}");
            }
        }
        catch (Exception ex)
        {
            await ReplyAsync($"❌ Error aplicando moderación: `{EscapeMd(ex.Message)}`");
        }
    }

    private static async Task SendAnimeWchatWelcomeAsync(long chatId, JsonElement newMembers, int? messageThreadId, CancellationToken ct)
    {
        var names = new List<string>();
        foreach (var member in newMembers.EnumerateArray())
        {
            TrackTelegramUser(member);
            if (member.TryGetProperty("is_bot", out var botEl) && botEl.ValueKind == JsonValueKind.True)
                continue;

            var firstName = member.TryGetProperty("first_name", out var fnEl) ? fnEl.GetString() : null;
            var username = member.TryGetProperty("username", out var unEl) ? unEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(firstName))
                names.Add(!string.IsNullOrWhiteSpace(username) ? $"{firstName} (@{username})" : firstName);
            else if (!string.IsNullOrWhiteSpace(username))
                names.Add($"@{username}");
            else
                names.Add("Nakama");
        }

        if (names.Count == 0) return;

        var who = string.Join(", ", names.Select(EscapeMd));
        await PostAnimeWchatWelcomeCardAsync(chatId, who, messageThreadId, ct);
    }

    private static async Task<int> PostAnimeWchatWelcomeCardAsync(object chatTarget, string? who, int? messageThreadId, CancellationToken ct)
    {
        var greeting = string.IsNullOrWhiteSpace(who)
            ? "👋 *¡Bienvenido/a a AnimeW!*"
            : $"👋 ¡Bienvenido/a a *AnimeW*, {who}!";
        var botHandle = string.IsNullOrWhiteSpace(BotUsername) ? "el bot" : $"@{EscapeMd(BotUsername)}";
        var botUrl = string.IsNullOrWhiteSpace(BotUsername) ? "https://t.me/AnimeW93" : $"https://t.me/{BotUsername}?start=menu";

        var text =
            $"{greeting}\n\n" +
            $"Pide cualquier anime usando nuestro bot ({botHandle}):\n" +
            $"1️⃣ *En el bot:* toca *🤖 Ir al bot* (si ya estás registrado escribe `/start`), pulsa *📩 Solicitar anime* y escribe el nombre correcto.\n" +
            $"2️⃣ *En el chat:* escribe `#anime` seguido del nombre (ej: `#anime Solo Leveling`).\n\n" +
            $"✨ *¿Qué pasa después?*\n" +
            $"Si ya está en @AnimeW93 te lo mostramos al instante; si no, podrás subirlo viendo el progreso en vivo o se enviará al equipo para buscarlo.\n\n" +
            $"🚀 *¡Prueba nuestra App oficial AnimeW!*\n" +
            $"Disfruta tus animes en streaming rápido, sin anuncios y con descargas directas en *Android* y *PC (Windows)* (¡hasta puedes usar tu móvil como mando de la PC!).\n" +
            $"👇 *Descárgala gratis aquí abajo:*";

        var replyMarkup = new
        {
            inline_keyboard = new[]
            {
                new[] { new { text = "🤖 Ir al bot para pedir anime", url = botUrl } },
                new[]
                {
                    new { text = "📱 App Android", url = "https://github.com/NierPe/AnimeW/releases/download/v2.9.4/AnimeW.v2.9.4.apk" },
                    new { text = "💻 App PC", url = "https://github.com/NierPe/AnimeW/releases/download/v2.9.4/AnimeW-Setup.v2.9.4.exe" }
                }
            }
        };

        var welcomeImgPath = Path.Combine(AppContext.BaseDirectory, "welcome.jpg");
        if (File.Exists(welcomeImgPath))
        {
            try
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(chatTarget.ToString() ?? "@AnimeWchat"), "chat_id");
                if (messageThreadId.HasValue)
                    form.Add(new StringContent(messageThreadId.Value.ToString()), "message_thread_id");
                form.Add(new StringContent(text), "caption");
                form.Add(new StringContent("Markdown"), "parse_mode");
                form.Add(new StringContent(JsonSerializer.Serialize(replyMarkup)), "reply_markup");

                await using var fs = File.OpenRead(welcomeImgPath);
                var imgContent = new StreamContent(fs);
                imgContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                form.Add(imgContent, "photo", "welcome.jpg");

                using var photoResp = await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/sendPhoto", form, ct);
                if (photoResp.IsSuccessStatusCode)
                {
                    var pBody = await photoResp.Content.ReadAsStringAsync(ct);
                    using var pDoc = JsonDocument.Parse(pBody);
                    return pDoc.RootElement.TryGetProperty("result", out var pr) && pr.TryGetProperty("message_id", out var pm)
                        ? pm.GetInt32() : 1;
                }

                var photoErr = await photoResp.Content.ReadAsStringAsync(ct);
                Console.WriteLine($"[WelcomePhoto] Error {(int)photoResp.StatusCode}: {photoErr}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[WelcomePhoto] Excepción: {ex.Message}");
            }
        }

        object payload = messageThreadId.HasValue
            ? new { chat_id = chatTarget, message_thread_id = messageThreadId.Value, text, parse_mode = "Markdown", reply_markup = replyMarkup }
            : new { chat_id = chatTarget, text, parse_mode = "Markdown", reply_markup = replyMarkup };

        using var resp = await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"[Welcome] Error {(int)resp.StatusCode}: {err}");
            return 0;
        }
        var mBody = await resp.Content.ReadAsStringAsync(ct);
        using var mDoc = JsonDocument.Parse(mBody);
        return mDoc.RootElement.TryGetProperty("result", out var mr) && mr.TryGetProperty("message_id", out var mm)
            ? mm.GetInt32() : 1;
    }

    private static async Task SendUserMenuAsync(long chatId, int msgId, CancellationToken ct)
    {
        var text = "🎌 *AnimeW Bot*\n\nPulsa el botón de abajo para buscar o solicitar un anime:";
        var buttons = new List<InlineBtn[]>
        {
            new[] { new InlineBtn("📩 Solicitar anime", "ureq:ask:0") }
        };
        if (msgId > 0)
            await EditMessageAsync(chatId, msgId, text, buttons, ct);
        else
            await SendButtonsMessageAsync(chatId, text, buttons, ct);
    }

    private static async Task HandleUserAnimeTagAsync(long chatId, long fromId, string userDisplay, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            await SendMessageAsync(chatId, "Uso: `#anime Nombre del anime`", ct);
            return;
        }

        var normQuery = NormalizeSearchKey(query);
        var queryTokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeSearchKey)
            .Where(t => t.Length >= 2)
            .ToList();

        var statusMsgId = await SendMessageAsync(chatId, $"🔍 Buscando *{EscapeMd(query)}*...", ct);

        // 0) Revisar primero qué entregas ya están publicadas en el canal principal (@AnimeW93)
        var channelMatches = State.StoredAnimes.Values
            .Where(a => a.PublicMessageId > 0 && a.Episodes.Count > 0)
            .Where(a => MatchesAnimeQueryFuzzy(a.Title, normQuery, queryTokens))
            .OrderByDescending(a => string.Equals(NormalizeSearchKey(a.Title), normQuery, StringComparison.Ordinal))
            .ThenByDescending(a => NormalizeSearchKey(a.Title).StartsWith(normQuery, StringComparison.Ordinal))
            .ThenBy(a => a.Title, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        var verifiedInChannel = new List<StoredAnime>();
        if (channelMatches.Count > 0 && State.TargetChatId is { } pubTargetChat)
        {
            var stateChanged = false;
            foreach (var cand in channelMatches)
            {
                if (await VerifyPublicMessageExistsAsync(pubTargetChat, cand, ct))
                    verifiedInChannel.Add(cand);
                else
                {
                    cand.PublicMessageId = 0;
                    stateChanged = true;
                }
            }
            if (stateChanged) await SaveStateAsync();
        }

        var matches = new List<CatalogItem>();
        var av1Uri = new Uri("https://animeav1.com/");
        var tioUri = new Uri("https://tioanime.com/");
        var foundSourceLabel = "AnimeAV1";

        bool MatchesQuery(CatalogItem item)
        {
            return MatchesAnimeQueryFuzzy(item.AnimeTitle, normQuery, queryTokens) ||
                   MatchesAnimeQueryFuzzy(item.Title, normQuery, queryTokens);
        }

        // Construir variantes de consulta (original + AniList + corrección fonética)
        var candidateQueries = new List<string> { query };
        List<AnimeArtworkInfo> aniHits = [];
        try
        {
            aniHits = await Artwork.SuggestAnimeAsync(query, ct);
            foreach (var h in aniHits.Take(3))
            {
                if (!string.IsNullOrWhiteSpace(h.DisplayTitle))
                    candidateQueries.Add(h.DisplayTitle);
            }
        }
        catch { }

        var phonetic = query.Replace('y', 'i').Replace("kio", "kyo", StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(phonetic, query, StringComparison.OrdinalIgnoreCase))
            candidateQueries.Add(phonetic);

        var longestTok = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .OrderByDescending(t => t.Length)
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(longestTok) && longestTok.Length >= 4)
        {
            var fixedTok = longestTok.Replace('y', 'i').Replace("kio", "kyo", StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(fixedTok, longestTok, StringComparison.OrdinalIgnoreCase))
                candidateQueries.Add(fixedTok);
        }

        // 1) Buscar primero en AnimeAV1 (tiene servidores modernos VOE 720p / MP4Upload vivos incluso en animes antiguos)
        foreach (var q in candidateQueries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var res = await AnimeAv1.FetchCatalogAsync(av1Uri, q, ct: ct);
                if (res.Items.Count == 0) continue;

                var qNorm = NormalizeSearchKey(q);
                var qTokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(NormalizeSearchKey).Where(t => t.Length >= 2).ToList();

                var filtered = res.Items.Where(item =>
                    MatchesQuery(item) ||
                    MatchesAnimeQueryFuzzy(item.AnimeTitle, qNorm, qTokens) ||
                    MatchesAnimeQueryFuzzy(item.Title, qNorm, qTokens)).ToList();

                if (filtered.Count > 0)
                {
                    matches.AddRange(filtered);
                    foundSourceLabel = "AnimeAV1";
                    break;
                }
                if (string.Equals(q, query, StringComparison.OrdinalIgnoreCase) ||
                    aniHits.Any(h => string.Equals(h.DisplayTitle, q, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.AddRange(res.Items);
                    foundSourceLabel = "AnimeAV1";
                    break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[UserAnimeSearch-AV1] {ex.Message}");
            }
        }

        // 2) Si no apareció en AnimeAV1, buscar automáticamente en TioAnime
        if (matches.Count == 0)
        {
            foreach (var q in candidateQueries.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var res = await TioAnime.FetchCatalogAsync(tioUri, q, page: 1, ct: ct);
                    if (res.Items.Count == 0) continue;

                    var qNorm = NormalizeSearchKey(q);
                    var qTokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(NormalizeSearchKey).Where(t => t.Length >= 2).ToList();

                    var filtered = res.Items.Where(item =>
                        MatchesQuery(item) ||
                        MatchesAnimeQueryFuzzy(item.AnimeTitle, qNorm, qTokens) ||
                        MatchesAnimeQueryFuzzy(item.Title, qNorm, qTokens)).ToList();

                    if (filtered.Count > 0)
                    {
                        matches.AddRange(filtered);
                        foundSourceLabel = "TioAnime";
                        break;
                    }
                    if (string.Equals(q, query, StringComparison.OrdinalIgnoreCase) ||
                        aniHits.Any(h => string.Equals(h.DisplayTitle, q, StringComparison.OrdinalIgnoreCase)))
                    {
                        matches.AddRange(res.Items);
                        foundSourceLabel = "TioAnime";
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[UserAnimeSearch-TioAnime] {ex.Message}");
                }
            }
        }

        var grouped = matches
            .GroupBy(i => (i.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(i.Title)).Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var uploadedKeys = verifiedInChannel
            .Select(v => NormalizeSearchKey(v.Title))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.Ordinal);
        var uploadedSlugs = verifiedInChannel
            .Select(v => v.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var notYetUploaded = grouped
            .Where(opt =>
            {
                var optName = (opt.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(opt.Title)).Trim();
                var optKey = NormalizeSearchKey(optName);
                var optSlug = MakeSlug(optName);
                return !uploadedKeys.Contains(optKey) && !uploadedSlugs.Contains(optSlug);
            })
            .OrderByDescending(i => NormalizeSearchKey(i.AnimeTitle ?? i.Title) == normQuery)
            .ThenByDescending(i => NormalizeSearchKey(i.AnimeTitle ?? i.Title).StartsWith(normQuery, StringComparison.Ordinal))
            .ThenBy(i => i.AnimeTitle ?? i.Title, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

        if (verifiedInChannel.Count > 0 || notYetUploaded.Count > 0)
        {
            var kbRows = new List<object[]>();
            foreach (var v in verifiedInChannel.Take(6))
            {
                var vTitle = v.Title.Length > 30 ? v.Title[..27] + "..." : v.Title;
                kbRows.Add(new object[]
                {
                    new { text = $"📥 {vTitle} ({v.Episodes.Count} caps)", url = $"https://t.me/{BotUsername}?start=a_{v.Slug}" }
                });
            }

            foreach (var opt in notYetUploaded)
            {
                var optName = (opt.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(opt.Title)).Trim();
                var reqKey = Guid.NewGuid().ToString("N")[..8];
                UserRequestCache[reqKey] = opt;
                var label = optName.Length > 36 ? optName[..33] + "..." : optName;
                kbRows.Add(new object[]
                {
                    new { text = $"🚀 Subir: {label}", callback_data = $"ureq:start:{reqKey}" }
                });
            }

            var msgText = (verifiedInChannel.Count, notYetUploaded.Count) switch
            {
                ( > 0, > 0) => $"🔎 *Resultados para \"{EscapeMd(query)}\":*\n\n📥 *Ya disponibles en @AnimeW93:* toca para descargar.\n🚀 *Disponibles para subir:* elige 1 a 1 la entrega que falta.",
                ( > 0, 0) => $"✅ *Ya disponible en @AnimeW93:*\nToca abajo para recibir los capítulos:",
                (0, 1) => $"✅ *Anime disponible:* {EscapeMd((notYetUploaded[0].AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(notYetUploaded[0].Title)).Trim())}\n📺 Fuente: {foundSourceLabel}",
                _ => $"✅ *Encontré {notYetUploaded.Count} opciones/temporadas para \"{EscapeMd(query)}\":*\n📺 Fuente: {foundSourceLabel}\n\nElige una por una la temporada que quieres subir:"
            };

            var editPayload = new
            {
                chat_id = chatId,
                message_id = statusMsgId,
                text = msgText,
                parse_mode = "Markdown",
                reply_markup = new { inline_keyboard = kbRows }
            };
            await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/editMessageText",
                new StringContent(JsonSerializer.Serialize(editPayload), Encoding.UTF8, "application/json"),
                ct);
            return;
        }

        // No encontrado en ninguna fuente -> notificar admin y publicar solicitud en el tema del grupo
        await EditMessageAsync(chatId, statusMsgId,
            $"❌ No se encontró *{EscapeMd(query)}* en el catálogo.\n📩 Se envió tu solicitud; te notificaremos por aquí cuando esté subido o si no se encontró.",
            null, ct);

        await CreateManualAnimeRequestAsync(query, fromId, chatId, userDisplay, "No encontrado en catálogo", ct);
    }

    private static async Task CreateManualAnimeRequestAsync(
        string query,
        long userId,
        long userChatId,
        string userDisplay,
        string reason,
        CancellationToken ct)
    {
        var reqId = Guid.NewGuid().ToString("N")[..8];
        var req = new PendingAnimeRequest
        {
            Id = reqId,
            Query = query,
            UserId = userId,
            UserChatId = userChatId,
            UserDisplay = userDisplay,
            CreatedAt = DateTimeOffset.UtcNow
        };
        State.AnimeRequests[reqId] = req;
        State.TotalRequestsHandled++;
        await SaveStateAsync();

        await NotifyAdminsAsync(
            $"📩 *Nueva solicitud manual*\n• Pedido: *{EscapeMd(query)}*\n• Usuario: {EscapeMd(userDisplay)} (`{userId}`)\n• Motivo: {EscapeMd(reason)}",
            ct);

        var topicMsgId = await SendButtonsMessageAsync(
            RequestGroupChatId,
            $"📩 *Nueva solicitud de anime*\n🎬 *Pedido:* {EscapeMd(query)}\n👤 *Usuario:* {EscapeMd(userDisplay)} (`{userId}`)\n📝 *Motivo:* {EscapeMd(reason)}\n⏳ *Estado:* Pendiente",
            [[
                new InlineBtn("✅ Confirmar subido", $"reqadm:ok:{reqId}"),
                new InlineBtn("❌ No se ha encontrado", $"reqadm:nf:{reqId}")
            ]],
            ct,
            messageThreadId: RequestTopicThreadId);

        if (topicMsgId > 0)
        {
            req.TopicMessageId = topicMsgId;
            await SaveStateAsync();
        }
    }

    private static async Task HandleUserStartUploadCallbackAsync(long chatId, int msgId, string reqKey, CancellationToken ct)
    {
        if (!IsAdmin(chatId))
        {
            if (ActiveBatches.Values.Any(b => b.RequesterChatId == chatId))
            {
                await EditMessageAsync(chatId, msgId,
                    "⏳ Ya tienes un anime en la cola de subida. Espera a que termine antes de pedir otro.",
                    null, ct);
                return;
            }

            var today = DateTimeOffset.Now.ToString("yyyy-MM-dd");
            var todayCount = 0;
            if (State.UserDailyRequests.TryGetValue(chatId, out var prevRec) && prevRec.StartsWith(today + ":", StringComparison.Ordinal))
            {
                int.TryParse(prevRec[(today.Length + 1)..], out todayCount);
            }
            if (todayCount >= 2)
            {
                await EditMessageAsync(chatId, msgId,
                    "⚠️ Has alcanzado el límite de *2 pedidos automáticos por día*.\nPuedes descargar cualquier anime ya publicado en @AnimeW93 o volver mañana.",
                    null, ct);
                return;
            }

            State.UserDailyRequests[chatId] = $"{today}:{todayCount + 1}";
            State.TotalRequestsHandled++;
            await SaveStateAsync();
        }
        else
        {
            State.TotalRequestsHandled++;
        }

        if (!UserRequestCache.TryRemove(reqKey, out var chosen))
        {
            await SendMessageAsync(chatId, "Esta búsqueda expiró. Vuelve a escribir `#anime Nombre del anime`.", ct);
            return;
        }

        if (State.TargetChatId is null)
        {
            await SendMessageAsync(chatId, "El canal destino aún no está configurado.", ct);
            return;
        }

        var animeName = chosen.AnimeTitle ?? AnimeArtworkService.ExtractCleanAnimeTitle(chosen.Title);
        var slug = MakeSlug(animeName);
        await EditMessageAsync(chatId, msgId, $"🔍 Preparando capítulos de *{EscapeMd(animeName)}*...", null, ct);

        var sourceOrigin = Uri.TryCreate(chosen.WebStreamPageUrl, UriKind.Absolute, out var chosenUri)
            ? $"{chosenUri.Scheme}://{chosenUri.Authority}/"
            : "https://animeav1.com/";

        var eps = await Discovery.FetchAnimeEpisodesFastAsync(
            chosen.WebStreamPageUrl,
            sourceOrigin,
            animeName,
            chosen.CoverImageUrl,
            ct);

        if (eps.Count == 0) eps = [chosen];

        var matching = eps
            .Where(e =>
            {
                var t = !string.IsNullOrWhiteSpace(e.AnimeTitle)
                    ? e.AnimeTitle
                    : AnimeArtworkService.ExtractCleanAnimeTitle(e.Title);
                return MakeSlug(t) == slug;
            })
            .ToList();
        if (matching.Count == 0) matching = eps;

        var allSorted = matching
            .OrderBy(ExtractEpisodeNumber)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var sorted = DeduplicateEpisodesForFullUpload(allSorted);
        if (sorted.Count == 0)
        {
            await EditMessageAsync(chatId, msgId, $"⏳ *{EscapeMd(animeName)}* ya está en la cola de subida.", null, ct);
            return;
        }

        var adminChat = AdminIds.FirstOrDefault();
        var notifyAdminChat = adminChat != 0 ? adminChat : State.TargetChatId.Value;

        await EnqueueBatchLock.WaitAsync(ct);
        int pos;
        bool isBusyNow;
        ActiveBatch batch;
        try
        {
            var batchId = $"anime_{Guid.NewGuid():N}"[..16];
            batch = new ActiveBatch
            {
                BatchId = batchId,
                Kind = BatchKind.Anime,
                TotalJobs = sorted.Count,
                TargetChatId = State.TargetChatId.Value,
                StorageChatId = State.StorageChatId ?? State.TargetChatId.Value,
                NotifyChatId = notifyAdminChat,
                AnimeName = animeName,
                OrderSeq = Interlocked.Increment(ref BatchSeqCounter),
                RequesterChatId = chatId,
                UserStatusMsgId = msgId
            };
            isBusyNow = ActiveJob is not null || !ActiveBatches.IsEmpty;
            ActiveBatches[batchId] = batch;
            if (ActiveBatches.Count == 1)
            {
                GlobalQueueTotalBatches = 1;
                GlobalQueueCompletedBatches = 0;
            }
            else
            {
                GlobalQueueTotalBatches++;
            }

            pos = ActiveBatches.Values.OrderBy(b => b.OrderSeq).ToList().FindIndex(b => b.BatchId == batchId) + 1;

            foreach (var ep in sorted)
            {
                await EnqueueJobAsync(ep, notifyAdminChat, ct, silent: true, batchId: batchId);
            }
        }
        finally
        {
            EnqueueBatchLock.Release();
        }

        if (isBusyNow && pos > 1)
        {
            await EditMessageAsync(chatId, msgId,
                $"⏳ Tu anime *{EscapeMd(animeName)}* ({sorted.Count} capítulos) está en cola de subida.\n" +
                $"📍 Posición en la cola: *#{pos}*\n" +
                $"Cuando llegue su turno verás aquí la barra de progreso.",
                null, ct);
        }
        else
        {
            await EditMessageAsync(chatId, msgId,
                $"🚀 Iniciando subida de *{EscapeMd(animeName)}* ({sorted.Count} capítulos)...",
                null, ct);
        }

        await UpdateGlobalQueueStatusAsync(notifyAdminChat,
            $"➕ Pedido de usuario: *{EscapeMd(animeName)}* ({sorted.Count} caps) · Animes en cola: *{ActiveBatches.Count}*",
            ct);
    }

    private static async Task HandleAdminRequestTopicCallbackAsync(long chatId, int msgId, string decision, string reqId, CancellationToken ct)
    {
        if (!State.AnimeRequests.TryGetValue(reqId, out var req))
        {
            await EditMessageAsync(chatId, msgId, "ℹ️ Esta solicitud ya fue procesada o no se encontró.", null, ct);
            return;
        }

        if (decision == "ok")
        {
            await EditMessageAsync(chatId, msgId,
                $"✅ *Pedido confirmado como subido*\n🎬 *Anime:* {EscapeMd(req.Query)}\n👤 *Usuario:* {EscapeMd(req.UserDisplay)}",
                null, ct);
            await SendMessageAsync(req.UserChatId,
                $"✅ ¡Buenas noticias! Tu pedido *{EscapeMd(req.Query)}* ya fue subido y está disponible.",
                ct);
        }
        else if (decision == "nf")
        {
            await EditMessageAsync(chatId, msgId,
                $"❌ *Pedido marcado como no encontrado*\n🎬 *Anime:* {EscapeMd(req.Query)}\n👤 *Usuario:* {EscapeMd(req.UserDisplay)}",
                null, ct);
            await SendMessageAsync(req.UserChatId,
                $"❌ Lo sentimos, tu pedido *{EscapeMd(req.Query)}* no se ha encontrado disponible.",
                ct);
        }

        State.AnimeRequests.Remove(reqId);
        await SaveStateAsync();
    }

    private static async Task ReportBatchCompletionToGlobalStatusAsync(long notifyChatId, string message, CancellationToken ct)
    {
        if (ActiveBatches.IsEmpty)
        {
            await UpdateGlobalQueueStatusAsync(notifyChatId, message + "\n🎉 Cola finalizada.", ct);
            GlobalQueueStatusMsgId = 0;
            GlobalQueueTotalBatches = 0;
            GlobalQueueCompletedBatches = 0;
        }
        else
        {
            await UpdateGlobalQueueStatusAsync(notifyChatId,
                message + $"\n⏳ Pasando al siguiente anime ({ActiveBatches.Count} restante(s))...", ct);
        }
    }

    private static async Task SendStoredAnimeToUserAsync(long chatId, string slug, CancellationToken ct)
    {
        if (!State.StoredAnimes.TryGetValue(slug, out var anime) || anime.Episodes.Count == 0)
        {
            await SendMessageAsync(chatId, "No se encontraron capítulos disponibles para este anime.", ct);
            return;
        }

        anime.DownloadCount++;
        await SaveStateAsync();

        await SendMessageAsync(chatId,
            $"🎌 *{EscapeMd(anime.Title)}*\nEnviando {anime.Episodes.Count} capítulo(s) en 720p...", ct);

        var delayMs = anime.Episodes.Count > 30 ? 900 : 350;
        foreach (var ep in anime.Episodes)
        {
            await DeliverEpisodeFromStorageAsync(chatId, ep, ct);
            await Task.Delay(delayMs, ct);
        }
    }

    private static async Task SendDailyBatchToUserAsync(long chatId, string batchKey, CancellationToken ct)
    {
        if (!State.DailyBatches.TryGetValue(batchKey, out var batch) || batch.Episodes.Count == 0)
        {
            await SendMessageAsync(chatId, "No se encontraron capítulos para esa fecha.", ct);
            return;
        }

        await SendMessageAsync(chatId,
            $"📅 *Animes del {EscapeMd(batch.DateDisplay)}*\nEnviando {batch.Episodes.Count} capítulo(s) en 1080p...", ct);

        foreach (var ep in batch.Episodes)
        {
            await DeliverEpisodeFromStorageAsync(chatId, ep, ct);
            await Task.Delay(350, ct);
        }
    }

    private static int ExtractEpisodeNumber(CatalogItem item)
        => ExtractEpisodeNumberFromText(item.EpisodeTag)
           ?? ExtractEpisodeNumberFromUrl(item.WebStreamPageUrl)
           ?? ExtractEpisodeNumberFromText(item.Title)
           ?? int.MaxValue;

    private static int? ExtractEpisodeNumberFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            url.TrimEnd('/'),
            @"(?:/|-|ep)(\d{1,4})(?:\.html)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    private static int? ExtractEpisodeNumberFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var explicitMatch = System.Text.RegularExpressions.Regex.Match(
            text,
            @"(?:ep\.?|cap\.?|episodio|capitulo|#|x)\s*(\d{1,4})(?:\b|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (explicitMatch.Success && int.TryParse(explicitMatch.Groups[1].Value, out var n1))
            return n1;

        var last = System.Text.RegularExpressions.Regex.Match(text, @"(\d{1,4})\s*$");
        return last.Success && int.TryParse(last.Groups[1].Value, out var n2) ? n2 : null;
    }

    private static async Task HandleStorageChannelPostAsync(long storageChatId, JsonElement chPost, CancellationToken ct)
    {
        try
        {
            var msgId = chPost.TryGetProperty("message_id", out var mEl) ? mEl.GetInt32() : 0;
            if (msgId <= 0) return;

            var caption = chPost.TryGetProperty("caption", out var capEl) ? capEl.GetString() ?? "" : "";

            // 1) Portada + ficha publicada manualmente en el almacén
            if (chPost.TryGetProperty("photo", out var photoArr) && photoArr.ValueKind == JsonValueKind.Array && photoArr.GetArrayLength() > 0)
            {
                var bestPhoto = photoArr[photoArr.GetArrayLength() - 1];
                var photoFileId = bestPhoto.TryGetProperty("file_id", out var pfEl) ? pfEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(photoFileId)) return;

                var titleMatch = System.Text.RegularExpressions.Regex.Match(caption, @"T[ií]tulo:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var rawTitle = titleMatch.Success
                    ? titleMatch.Groups[1].Value.Trim()
                    : (caption.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"Anime {msgId}");
                if (string.IsNullOrWhiteSpace(rawTitle)) rawTitle = $"Anime {msgId}";

                var slug = MakeSlug(rawTitle);
                if (!State.StoredAnimes.TryGetValue(slug, out var stored))
                {
                    stored = new StoredAnime { Slug = slug, Title = rawTitle };
                    State.StoredAnimes[slug] = stored;
                }

                stored.Title = rawTitle;
                stored.CoverFileId = photoFileId;
                stored.StorageCardPosted = true;
                stored.UpdatedAt = DateTimeOffset.UtcNow;

                var tipoMatch = System.Text.RegularExpressions.Regex.Match(caption, @"Tipo:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (tipoMatch.Success) stored.MediaType = tipoMatch.Groups[1].Value.Trim();

                var estudioMatch = System.Text.RegularExpressions.Regex.Match(caption, @"Estudio:\s*(.+)|Studio:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (estudioMatch.Success)
                    stored.Studio = !string.IsNullOrWhiteSpace(estudioMatch.Groups[1].Value) ? estudioMatch.Groups[1].Value.Trim() : estudioMatch.Groups[2].Value.Trim();

                var estrenoMatch = System.Text.RegularExpressions.Regex.Match(caption, @"Estreno:.*?(\d{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (estrenoMatch.Success && int.TryParse(estrenoMatch.Groups[1].Value, out var yr))
                    stored.Year = yr;

                var estadoMatch = System.Text.RegularExpressions.Regex.Match(caption, @"Estado:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (estadoMatch.Success) stored.AiringStatus = estadoMatch.Groups[1].Value.Trim();

                var generoMatch = System.Text.RegularExpressions.Regex.Match(caption, @"G[eé]nero:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (generoMatch.Success)
                {
                    var gList = generoMatch.Groups[1].Value
                        .Replace("#", " ")
                        .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Take(4)
                        .ToList();
                    if (gList.Count > 0) stored.Genres = gList;
                }

                var synIdx = caption.IndexOf("Sinopsis:", StringComparison.OrdinalIgnoreCase);
                if (synIdx >= 0)
                    stored.Synopsis = CleanSynopsis(caption[(synIdx + "Sinopsis:".Length)..].Trim());

                if (!string.IsNullOrWhiteSpace(caption) && caption.Length > 20)
                {
                    stored.ManualCaption = caption.Length > 1000 ? caption[..997] + "..." : caption;
                }

                if (stored.PublicMessageId > 0 && State.TargetChatId is { } pubChatId)
                {
                    if (!await VerifyPublicMessageExistsAsync(pubChatId, stored, ct))
                        stored.PublicMessageId = 0;
                }

                State.ActiveManualStorageSlug = slug;
                await SaveStateAsync();
                Console.WriteLine($"[StorageIndex] Portada indexada: {rawTitle} ({slug})");
                return;
            }

            // 2) Video o documento subido manualmente en el almacén
            JsonElement mediaObj = default;
            var hasMedia = false;
            if (chPost.TryGetProperty("video", out var vidEl) && vidEl.ValueKind == JsonValueKind.Object)
            {
                mediaObj = vidEl;
                hasMedia = true;
            }
            else if (chPost.TryGetProperty("document", out var docEl) && docEl.ValueKind == JsonValueKind.Object)
            {
                mediaObj = docEl;
                hasMedia = true;
            }
            if (!hasMedia) return;

            var fileId = mediaObj.TryGetProperty("file_id", out var fiEl) ? fiEl.GetString() : null;
            var fileSize = mediaObj.TryGetProperty("file_size", out var fsEl) && fsEl.ValueKind == JsonValueKind.Number ? fsEl.GetInt64() : 0;
            var fileName = mediaObj.TryGetProperty("file_name", out var fnEl) ? fnEl.GetString() : null;
            var sizeMb = fileSize > 0 ? fileSize / (1024.0 * 1024.0) : 0;

            var epTitle = !string.IsNullOrWhiteSpace(caption)
                ? caption.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "Episodio"
                : (!string.IsNullOrWhiteSpace(fileName) ? Path.GetFileNameWithoutExtension(fileName) : $"Episodio {msgId}");

            var targetSlug = State.ActiveManualStorageSlug;
            if (string.IsNullOrWhiteSpace(targetSlug) || !State.StoredAnimes.TryGetValue(targetSlug, out var targetAnime))
            {
                var inferredTitle = AnimeArtworkService.ExtractCleanAnimeTitle(epTitle);
                if (string.IsNullOrWhiteSpace(inferredTitle)) inferredTitle = epTitle;
                targetSlug = MakeSlug(inferredTitle);
                if (!State.StoredAnimes.TryGetValue(targetSlug, out targetAnime))
                {
                    targetAnime = new StoredAnime { Slug = targetSlug, Title = inferredTitle };
                    State.StoredAnimes[targetSlug] = targetAnime;
                }
                State.ActiveManualStorageSlug = targetSlug;
            }

            if (targetAnime.Episodes.Any(e => e.MessageId == msgId))
                return;

            var existingDupIdx = targetAnime.Episodes.FindIndex(e =>
                (!string.IsNullOrWhiteSpace(fileId) && string.Equals(e.FileId, fileId, StringComparison.Ordinal)) ||
                (string.Equals(e.Title.Trim(), epTitle.Trim(), StringComparison.OrdinalIgnoreCase) &&
                 Math.Abs(e.SizeMb - sizeMb) < 0.05));

            var epNum = ExtractEpisodeNumberFromText(epTitle) ?? (existingDupIdx >= 0 ? existingDupIdx + 1 : targetAnime.Episodes.Count + 1);
            var epLabel = $"Ep. {epNum}";
            var newEp = new StoredEpisode
            {
                Title = epTitle,
                EpisodeLabel = epLabel,
                StorageChatId = storageChatId,
                MessageId = msgId,
                FileId = fileId,
                SizeMb = sizeMb
            };
            if (existingDupIdx >= 0)
                targetAnime.Episodes[existingDupIdx] = newEp;
            else
                targetAnime.Episodes.Add(newEp);
            targetAnime.UpdatedAt = DateTimeOffset.UtcNow;

            // Autocompletar portada/ficha desde AniList si se subió video manual sin portada previa
            if (string.IsNullOrWhiteSpace(targetAnime.CoverFileId) &&
                (string.IsNullOrWhiteSpace(targetAnime.CoverUrl) || string.IsNullOrWhiteSpace(targetAnime.Synopsis)))
            {
                try
                {
                    var meta = await FetchAniListExtraMetaAsync(targetAnime.Title, ct);
                    if (meta is not null)
                    {
                        targetAnime.CoverUrl ??= meta.CoverUrl;
                        if (string.IsNullOrWhiteSpace(targetAnime.Synopsis) && !string.IsNullOrWhiteSpace(meta.Synopsis))
                            targetAnime.Synopsis = CleanSynopsis(meta.Synopsis);
                        if (targetAnime.Genres.Count == 0 && meta.Genres.Count > 0)
                            targetAnime.Genres = meta.Genres.Take(4).ToList();
                        targetAnime.Year ??= meta.Year;
                        targetAnime.MediaType ??= meta.MediaType;
                        targetAnime.SourceMaterial ??= meta.SourceMaterial;
                        targetAnime.Studio ??= meta.Studio;
                        targetAnime.AiringStatus ??= meta.AiringStatus;
                        targetAnime.TotalEpisodes ??= meta.TotalEpisodes;
                    }
                    if (string.IsNullOrWhiteSpace(targetAnime.CoverUrl))
                    {
                        var hits = await Artwork.SuggestAnimeAsync(targetAnime.Title, ct);
                        var hit = hits.FirstOrDefault();
                        if (hit is not null)
                        {
                            targetAnime.CoverUrl ??= hit.CoverUrl ?? hit.BannerUrl;
                            if (string.IsNullOrWhiteSpace(targetAnime.Synopsis) && !string.IsNullOrWhiteSpace(hit.Synopsis))
                                targetAnime.Synopsis = CleanSynopsis(hit.Synopsis);
                            if (targetAnime.Genres.Count == 0 && hit.Genres.Count > 0)
                                targetAnime.Genres = hit.Genres.Take(4).Select(TranslateGenre).ToList();
                            targetAnime.Year ??= hit.Year;
                        }
                    }
                }
                catch { }
            }

            await SaveStateAsync();
            Console.WriteLine($"[StorageIndex] Video indexado en {targetAnime.Title}: msg={msgId}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StorageIndex] Error: {ex.Message}");
        }
    }

    private static bool IsAnimeAv1Source(CatalogItem item, string? referer)
    {
        return (!string.IsNullOrWhiteSpace(item.WebStreamPageUrl) && item.WebStreamPageUrl.Contains("animeav1.com", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(item.DirectStreamUrl) && item.DirectStreamUrl.Contains("animeav1.com", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(referer) && referer.Contains("animeav1.com", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> Prefer720pHlsVariantAsync(string masterUrl, string? referer, CancellationToken ct)
    {
        try
        {
            if (!Uri.TryCreate(masterUrl, UriKind.Absolute, out var masterUri))
                return masterUrl;

            using var req = new HttpRequestMessage(HttpMethod.Get, masterUri);
            if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
                req.Headers.Referrer = refUri;

            using var resp = await BotHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return masterUrl;

            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!text.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                return masterUrl;

            // Si tiene pistas de audio separadas, dejamos que HlsSession maneje el master completo
            if (text.Contains("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase))
                return masterUrl;

            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var variants = new List<(string Url, int Height, long Bandwidth)>();

            for (var i = 0; i < lines.Length - 1; i++)
            {
                if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
                    continue;

                var info = lines[i];
                var nextUrl = lines[i + 1];
                if (nextUrl.StartsWith('#')) continue;

                var height = 0;
                var resMatch = System.Text.RegularExpressions.Regex.Match(info, @"RESOLUTION=\d+x(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (resMatch.Success) int.TryParse(resMatch.Groups[1].Value, out height);

                long bw = 0;
                var bwMatch = System.Text.RegularExpressions.Regex.Match(info, @"BANDWIDTH=(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (bwMatch.Success) long.TryParse(bwMatch.Groups[1].Value, out bw);

                var absUrl = Uri.TryCreate(masterUri, nextUrl, out var resolved) && resolved is not null ? resolved.AbsoluteUri : nextUrl;
                variants.Add((absUrl, height, bw));
            }

            if (variants.Count == 0) return masterUrl;

            var preferred = variants
                .Where(v => v.Height is > 0 and <= 720)
                .OrderByDescending(v => v.Height)
                .ThenByDescending(v => v.Bandwidth)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(preferred.Url))
            {
                Console.WriteLine($"[720p-HLS] Variante seleccionada {preferred.Height}p ({preferred.Bandwidth} bps)");
                return preferred.Url;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[720p-HLS] {ex.Message}");
        }
        return masterUrl;
    }

    private static async Task<(string Path, int Height)> EnsureMax720pAsync(
        string inputPath,
        string tmpDir,
        string safeId,
        Func<string, Task> updateProgressAsync,
        string title,
        CancellationToken ct)
    {
        var height = await ProbeVideoHeightAsync(inputPath, ct);
        if (height <= 0 || height <= 720)
            return (inputPath, height);

        await updateProgressAsync($"⚙️ Optimizando {height}p → 720p: {EscapeMd(title)}");

        var out720 = Path.Combine(tmpDir, $"{safeId}_720p.mp4");
        var ok = await RunFfmpegScale720pAsync(inputPath, out720, copyAudio: true, ct);
        if (!ok)
            ok = await RunFfmpegScale720pAsync(inputPath, out720, copyAudio: false, ct);

        if (ok && File.Exists(out720) && new FileInfo(out720).Length > 1024)
        {
            try { File.Delete(inputPath); } catch { }
            Console.WriteLine($"[720p-Scale] {title}: {height}p -> 720p ({new FileInfo(out720).Length / 1048576.0:F1} MB)");
            return (out720, 720);
        }

        try { if (File.Exists(out720)) File.Delete(out720); } catch { }
        return (inputPath, height);
    }

    private static async Task<int> ProbeVideoHeightAsync(string filePath, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffprobe",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-select_streams");
            psi.ArgumentList.Add("v:0");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("stream=height");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("csv=p=0");
            psi.ArgumentList.Add(filePath);

            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return 0;
            var stdout = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode == 0 && int.TryParse(stdout.Trim(), out var h))
                return h;
        }
        catch { }
        return 0;
    }

    private static async Task<bool> RunFfmpegScale720pAsync(string inputPath, string outputPath, bool copyAudio, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "ffmpeg",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(inputPath);
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=-2:720");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-preset");
            psi.ArgumentList.Add("veryfast");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add("24");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            if (copyAudio)
            {
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("copy");
            }
            else
            {
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
            }
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(outputPath);

            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var err = await errTask;
            if (p.ExitCode != 0)
            {
                Console.WriteLine($"[ffmpeg-720p] exit={p.ExitCode}: {(err.Length > 300 ? err[^300..] : err)}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ffmpeg-720p] {ex.Message}");
            return false;
        }
    }

    private static async Task<(string FinalPath, int Height, string ServerUsed)> DownloadEpisodeWithFallbacksAsync(
        CatalogItem item,
        string tmpDir,
        string safeId,
        Func<string, double, Task> onUiProgress,
        CancellationToken ct)
    {
        var candidateStreams = new List<AnimeFlvService.ResolvedWebStream>();
        var resolutionErrors = new List<string>();

        if (!string.IsNullOrWhiteSpace(item.DirectStreamUrl))
        {
            candidateStreams.Add(new AnimeFlvService.ResolvedWebStream(item.DirectStreamUrl, "Direct", null));
        }

        if (!string.IsNullOrWhiteSpace(item.WebStreamPageUrl))
        {
            try
            {
                var primary = await ResolveAllWebStreamsAsync(item.WebStreamPageUrl, ct);
                candidateStreams.AddRange(primary);
            }
            catch (Exception ex)
            {
                resolutionErrors.Add(ex.Message);
            }
        }

        var crossAttempted = false;
        var idx = 0;

        while (true)
        {
            while (idx < candidateStreams.Count)
            {
                var cand = candidateStreams[idx++];
                var attemptId = $"{safeId}_s{idx}";
                var attemptOut = Path.Combine(tmpDir, $"{attemptId}.mp4");
                string? attemptHlsCache = null;

                try
                {
                    var streamUrl = cand.StreamUrl;
                    var referer = cand.Referer;
                    var isHls = streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                streamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                streamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase);

                    if (isHls)
                    {
                        streamUrl = await Prefer720pHlsVariantAsync(streamUrl, referer, ct);
                        attemptHlsCache = Path.Combine(tmpDir, $"hls_{attemptId}");
                        await using var hls = new HlsSession(attemptId, streamUrl, referer, attemptHlsCache, workerCount: 8);
                        await hls.StartAsync(ct);

                        var waitTask = hls.WaitForCompletionAsync(ct);
                        var lastText = "";
                        while (!waitTask.IsCompleted)
                        {
                            await Task.WhenAny(waitTask, Task.Delay(1500, ct));
                            var prog = hls.GetProgress();
                            var phaseLine = $"⬇️ {EscapeMd(item.Title)} ({EscapeMd(cand.ServerName)}) · ⚡ {FormatSpeed(prog.SpeedBytesPerSecond)} ({prog.CompletedSegments}/{prog.TotalSegments} segs)";
                            if (phaseLine != lastText)
                            {
                                lastText = phaseLine;
                                await onUiProgress(phaseLine, prog.Percent);
                            }
                        }
                        await waitTask;

                        await onUiProgress($"⚙️ Remuxeando a MP4: {EscapeMd(item.Title)}", 95);
                        attemptOut = await hls.FinalizeDownloadAsync(tmpDir, attemptId, ct)
                            ?? throw new InvalidOperationException("No se pudo generar el archivo final HLS.");
                    }
                    else
                    {
                        await DownloadDirectFileAsync(streamUrl, referer, attemptOut, async (pct, doneBytes, totalBytes, bps) =>
                        {
                            var sizeInfo = totalBytes > 0
                                ? $"{doneBytes / 1048576.0:F1} / {totalBytes / 1048576.0:F1} MB"
                                : $"{doneBytes / 1048576.0:F1} MB";
                            var phaseLine = $"⬇️ {EscapeMd(item.Title)} ({EscapeMd(cand.ServerName)}) · ⚡ {FormatSpeed(bps)} · {sizeInfo}";
                            await onUiProgress(phaseLine, pct);
                        }, ct);
                    }

                    var fileLen = File.Exists(attemptOut) ? new FileInfo(attemptOut).Length : 0;
                    if (fileLen < 100 * 1024 || attemptOut.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Archivo descargado inválido o vacío ({fileLen} bytes).");
                    }

                    // Siempre optimizar a máximo 720p en el bot para velocidad y tamaño reducido
                    var (finalPath, actualHeight) = await EnsureMax720pAsync(
                        attemptOut,
                        tmpDir,
                        attemptId,
                        msgText => onUiProgress(msgText, 97),
                        item.Title,
                        ct);

                    return (finalPath, actualHeight, cand.ServerName);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[FallbackStream] Falló servidor {cand.ServerName} en {item.Title}: {ex.Message}");
                    resolutionErrors.Add($"{cand.ServerName}: {ex.Message}");
                    try { if (File.Exists(attemptOut)) File.Delete(attemptOut); } catch { }
                }
                finally
                {
                    if (attemptHlsCache is not null)
                    {
                        try { if (Directory.Exists(attemptHlsCache)) Directory.Delete(attemptHlsCache, recursive: true); } catch { }
                    }
                }
            }

            if (crossAttempted) break;
            crossAttempted = true;

            // Respaldo cruzado entre fuentes (ej. si falló TioAnime busca el mismo episodio en AnimeAV1, y viceversa)
            try
            {
                var crossStreams = await TryResolveCrossSourceEpisodeStreamsAsync(item, ct);
                if (crossStreams.Count > 0)
                {
                    Console.WriteLine($"[CrossSource] Encontrados {crossStreams.Count} servidores alternativos para {item.Title}");
                    candidateStreams.AddRange(crossStreams);
                    continue;
                }
            }
            catch (Exception ex)
            {
                resolutionErrors.Add($"Respaldo cruzado: {ex.Message}");
            }
            break;
        }

        throw new InvalidOperationException(
            resolutionErrors.Count > 0
                ? string.Join(" | ", resolutionErrors.Take(3))
                : "No se encontró ningún servidor funcional para este capítulo.");
    }

    private static async Task<List<AnimeFlvService.ResolvedWebStream>> ResolveAllWebStreamsAsync(string webPageUrl, CancellationToken ct)
    {
        var hasWebUri = Uri.TryCreate(webPageUrl, UriKind.Absolute, out var webUri);
        if (hasWebUri && AnimeAv1Service.IsAnimeAv1Uri(webUri!))
            return await AnimeAv1.ResolveAllEpisodeStreamsAsync(webPageUrl, ct, prefer720p: true);
        if (hasWebUri && TioAnimeService.IsTioAnimeUri(webUri!))
            return await TioAnime.ResolveAllEpisodeStreamsAsync(webPageUrl, ct, prefer720p: true);

        var single = await ResolveWebStreamAsync(webPageUrl, ct);
        return [single];
    }

    private static async Task<List<AnimeFlvService.ResolvedWebStream>> TryResolveCrossSourceEpisodeStreamsAsync(CatalogItem item, CancellationToken ct)
    {
        var rawUrl = item.WebStreamPageUrl ?? "";
        var fromTio = rawUrl.Contains("tioanime.com", StringComparison.OrdinalIgnoreCase);
        var fromAv1 = rawUrl.Contains("animeav1.com", StringComparison.OrdinalIgnoreCase);
        if (!fromTio && !fromAv1) return [];

        var animeName = (!string.IsNullOrWhiteSpace(item.AnimeTitle)
            ? item.AnimeTitle
            : AnimeArtworkService.ExtractCleanAnimeTitle(item.Title)).Trim();
        if (string.IsNullOrWhiteSpace(animeName)) return [];

        var targetEpNum = ExtractEpisodeNumber(item);
        if (targetEpNum == int.MaxValue) targetEpNum = 1;

        var normName = NormalizeSearchKey(animeName);
        var tokens = animeName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeSearchKey).Where(t => t.Length >= 2).ToList();

        if (fromTio)
        {
            // Buscar en AnimeAV1
            var av1Uri = new Uri("https://animeav1.com/");
            var res = await AnimeAv1.FetchCatalogAsync(av1Uri, animeName, ct: ct);
            var bestAnime = res.Items
                .Where(i => MatchesAnimeQueryFuzzy(i.AnimeTitle ?? i.Title, normName, tokens))
                .OrderByDescending(i => NormalizeSearchKey(i.AnimeTitle ?? i.Title) == normName)
                .FirstOrDefault();
            if (bestAnime?.WebStreamPageUrl is null) return [];

            var eps = await Discovery.FetchAnimeEpisodesFastAsync(bestAnime.WebStreamPageUrl, "https://animeav1.com/", animeName, null, ct);
            var matchEp = eps.FirstOrDefault(e => ExtractEpisodeNumber(e) == targetEpNum) ?? (targetEpNum == 1 ? eps.FirstOrDefault() : null);
            if (matchEp?.WebStreamPageUrl is null) return [];

            Console.WriteLine($"[CrossSource] TioAnime -> AnimeAV1: {matchEp.WebStreamPageUrl}");
            return await AnimeAv1.ResolveAllEpisodeStreamsAsync(matchEp.WebStreamPageUrl, ct, prefer720p: true);
        }
        else
        {
            // Buscar en TioAnime
            var tioUri = new Uri("https://tioanime.com/");
            var res = await TioAnime.FetchCatalogAsync(tioUri, animeName, page: 1, ct: ct);
            var bestAnime = res.Items
                .Where(i => MatchesAnimeQueryFuzzy(i.AnimeTitle ?? i.Title, normName, tokens))
                .OrderByDescending(i => NormalizeSearchKey(i.AnimeTitle ?? i.Title) == normName)
                .FirstOrDefault();
            if (bestAnime?.WebStreamPageUrl is null) return [];

            var eps = await Discovery.FetchAnimeEpisodesFastAsync(bestAnime.WebStreamPageUrl, "https://tioanime.com/", animeName, null, ct);
            var matchEp = eps.FirstOrDefault(e => ExtractEpisodeNumber(e) == targetEpNum) ?? (targetEpNum == 1 ? eps.FirstOrDefault() : null);
            if (matchEp?.WebStreamPageUrl is null) return [];

            Console.WriteLine($"[CrossSource] AnimeAV1 -> TioAnime: {matchEp.WebStreamPageUrl}");
            return await TioAnime.ResolveAllEpisodeStreamsAsync(matchEp.WebStreamPageUrl, ct, prefer720p: true);
        }
    }

    private static async Task<AnimeFlvService.ResolvedWebStream> ResolveWebStreamAsync(string webPageUrl, CancellationToken ct)
    {
        var hasWebUri = Uri.TryCreate(webPageUrl, UriKind.Absolute, out var webUri);
        if (hasWebUri && TioAnimeService.IsTioAnimeUri(webUri!))
            return await TioAnime.ResolveEpisodeStreamAsync(webPageUrl, ct);
        if (hasWebUri && JkAnimeService.IsJkAnimeUri(webUri!))
            return await JkAnime.ResolveEpisodeStreamAsync(webPageUrl, ct);
        if (hasWebUri && MonosChinosService.IsMonosChinosUri(webUri!))
            return await MonosChinos.ResolveEpisodeStreamAsync(webPageUrl, ct);
        if (hasWebUri && AnimeAv1Service.IsAnimeAv1Uri(webUri!))
            return await AnimeAv1.ResolveEpisodeStreamAsync(webPageUrl, ct, prefer720p: true);
        if (hasWebUri && (BiblioKudoService.IsBiblioKudoUri(webUri!) || BiblioKudoService.IsDirectEmbedUri(webUri!)))
            return await BiblioKudo.ResolveEpisodeStreamAsync(webPageUrl, ct);
        return await AnimeFlv.ResolveEpisodeStreamAsync(webPageUrl, ct);
    }

    private static async Task RegisterAndPublishPresentationAsync(
        long publicChatId, long storageChatId, CatalogItem item, int storageMessageId, string? fileId, double sizeMb, CancellationToken ct)
    {
        try
        {
            await Artwork.EnrichCatalogItemsAsync([item], ct, onlyMissingCovers: false);
            var cleanTitle = !string.IsNullOrWhiteSpace(item.AnimeTitle)
                ? item.AnimeTitle
                : AnimeArtworkService.ExtractCleanAnimeTitle(item.Title);

            var cover = item.CoverImageUrl ?? item.BannerImageUrl;
            var synopsis = item.Synopsis;
            var genres = item.Genres;
            var year = item.Year;
            var score = item.AverageScore;

            if (string.IsNullOrWhiteSpace(cover) || string.IsNullOrWhiteSpace(synopsis))
            {
                var hits = await Artwork.SuggestAnimeAsync(cleanTitle, ct);
                var hit = hits.FirstOrDefault();
                if (hit is not null)
                {
                    cover ??= hit.CoverUrl ?? hit.BannerUrl;
                    if (string.IsNullOrWhiteSpace(synopsis)) synopsis = hit.Synopsis;
                    if (genres.Count == 0) genres = hit.Genres;
                    year ??= hit.Year;
                    score ??= hit.AverageScore;
                }
            }

            var extraMeta = await FetchAniListExtraMetaAsync(cleanTitle, ct);
            if (extraMeta is not null)
            {
                cover ??= extraMeta.CoverUrl;
                if (string.IsNullOrWhiteSpace(synopsis)) synopsis = extraMeta.Synopsis;
                if (genres.Count == 0 && extraMeta.Genres.Count > 0) genres = extraMeta.Genres;
                year ??= extraMeta.Year;
            }

            if (cover is not null && cover.StartsWith("/api/proxy-image?url=", StringComparison.OrdinalIgnoreCase))
            {
                cover = Uri.UnescapeDataString(cover["/api/proxy-image?url=".Length..]);
            }

            var slug = MakeSlug(cleanTitle);
            if (!State.StoredAnimes.TryGetValue(slug, out var stored))
            {
                stored = new StoredAnime
                {
                    Slug = slug,
                    Title = cleanTitle,
                    CoverUrl = cover,
                    Year = year,
                    Score = score,
                    Genres = genres.Take(4).Select(TranslateGenre).ToList(),
                    Synopsis = CleanSynopsis(synopsis),
                    MediaType = extraMeta?.MediaType,
                    SourceMaterial = extraMeta?.SourceMaterial,
                    Studio = extraMeta?.Studio,
                    AiringStatus = extraMeta?.AiringStatus,
                    TotalEpisodes = extraMeta?.TotalEpisodes
                };
                State.StoredAnimes[slug] = stored;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(cover)) stored.CoverUrl ??= cover;
                if (string.IsNullOrWhiteSpace(stored.Synopsis) && !string.IsNullOrWhiteSpace(synopsis))
                    stored.Synopsis = CleanSynopsis(synopsis);
                if (stored.Genres.Count == 0 && genres.Count > 0)
                    stored.Genres = genres.Take(4).Select(TranslateGenre).ToList();
                stored.Year ??= year;
                stored.MediaType ??= extraMeta?.MediaType;
                stored.SourceMaterial ??= extraMeta?.SourceMaterial;
                stored.Studio ??= extraMeta?.Studio;
                stored.AiringStatus ??= extraMeta?.AiringStatus;
                stored.TotalEpisodes ??= extraMeta?.TotalEpisodes;
            }

            var epLabel = !string.IsNullOrWhiteSpace(item.EpisodeTag) ? item.EpisodeTag! : item.Title;
            stored.Episodes.RemoveAll(e => string.Equals(e.EpisodeLabel, epLabel, StringComparison.OrdinalIgnoreCase));
            stored.Episodes.Add(new StoredEpisode
            {
                Title = item.Title,
                EpisodeLabel = epLabel,
                StorageChatId = storageChatId,
                MessageId = storageMessageId,
                FileId = fileId,
                SizeMb = sizeMb
            });

            var caption = !string.IsNullOrWhiteSpace(stored.ManualCaption)
            ? stored.ManualCaption
            : BuildPresentationCaption(stored);
            var deepLink = $"https://t.me/{BotUsername}?start=a_{slug}";
            var replyMarkup = new
            {
                inline_keyboard = new[]
                {
                    new[] { new { text = $"📥 Descargar capítulos ({stored.Episodes.Count})", url = deepLink } }
                }
            };

            if (stored.PublicMessageId > 0)
            {
                var editEndpoint = !string.IsNullOrWhiteSpace(stored.CoverUrl) ? "editMessageCaption" : "editMessageText";
                object editPayload = !string.IsNullOrWhiteSpace(stored.CoverUrl)
                    ? new { chat_id = publicChatId, message_id = stored.PublicMessageId, caption, parse_mode = "Markdown", reply_markup = replyMarkup }
                    : new { chat_id = publicChatId, message_id = stored.PublicMessageId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup };

                using var editResp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/{editEndpoint}",
                    new StringContent(JsonSerializer.Serialize(editPayload), Encoding.UTF8, "application/json"),
                    ct);
                if (editResp.IsSuccessStatusCode)
                {
                    await SaveStateAsync();
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(stored.CoverUrl) && Uri.TryCreate(stored.CoverUrl, UriKind.Absolute, out _))
            {
                var photoPayload = new { chat_id = publicChatId, photo = stored.CoverUrl, caption, parse_mode = "Markdown", reply_markup = replyMarkup };
                using var resp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendPhoto",
                    new StringContent(JsonSerializer.Serialize(photoPayload), Encoding.UTF8, "application/json"),
                    ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                        stored.PublicMessageId = m.GetInt32();
                    await SaveStateAsync();
                    return;
                }
            }

            var txtPayload = new { chat_id = publicChatId, text = caption, parse_mode = "Markdown", reply_markup = replyMarkup };
            using var txtResp = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(txtPayload), Encoding.UTF8, "application/json"),
                ct);
            var txtBody = await txtResp.Content.ReadAsStringAsync(ct);
            if (txtResp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(txtBody);
                if (doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m))
                    stored.PublicMessageId = m.GetInt32();
            }
            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Presentation] Error: {ex.Message}");
        }
    }

    private static string BuildPresentationCaption(StoredAnime anime, int? overrideEpisodeCount = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"🉑 *Título:* {EscapeMd(anime.Title)}");
        sb.AppendLine($"✔️ *Tipo:* {EscapeMd(anime.MediaType ?? "Serie")}");
        var currentEps = overrideEpisodeCount ?? anime.Episodes.Count;
        var epCountText = anime.TotalEpisodes is > 0 && anime.TotalEpisodes > currentEps
            ? $"{currentEps}/{anime.TotalEpisodes}"
            : $"{currentEps}";
        sb.AppendLine($"👁️ *Episodios:* {epCountText}");
        if (anime.Year is > 0)
            sb.AppendLine($"✔️ *Estreno:* {anime.Year}");
        if (anime.Genres.Count > 0)
            sb.AppendLine($"✔️ *Género:* {EscapeMd(string.Join(", ", anime.Genres.Select(TranslateGenre)))}");
        sb.AppendLine("🎺 *Audio:* Japonés");
        if (!string.IsNullOrWhiteSpace(anime.SourceMaterial))
            sb.AppendLine($"📖 *Fuente:* {EscapeMd(anime.SourceMaterial)}");
        if (!string.IsNullOrWhiteSpace(anime.Studio))
            sb.AppendLine($"⚙️ *Studio:* {EscapeMd(anime.Studio)}");
        sb.AppendLine("📺 *Resolución:* 1920x1080");
        sb.AppendLine($"🈲 *Estado:* {EscapeMd(anime.AiringStatus ?? "En emisión")}");

        if (!string.IsNullOrWhiteSpace(anime.Synopsis))
        {
            sb.AppendLine();
            sb.AppendLine("🀄 *Sinopsis:*");
            sb.Append(EscapeMd(anime.Synopsis));
        }
        var result = sb.ToString();
        return result.Length > 1000 ? result[..997] + "..." : result;
    }

    private sealed record AniListExtraMeta(
        string? MediaType,
        string? SourceMaterial,
        string? Studio,
        string? AiringStatus,
        int? TotalEpisodes,
        int? Year,
        List<string> Genres,
        string? Synopsis,
        string? CoverUrl);

    private static async Task<AniListExtraMeta?> FetchAniListExtraMetaAsync(string title, CancellationToken ct)
    {
        const string gql = """
            query ($s: String) {
              Media(search: $s, type: ANIME, sort: [SEARCH_MATCH, POPULARITY_DESC]) {
                format
                source
                status
                episodes
                seasonYear
                genres
                description(asHtml: false)
                coverImage { extraLarge large }
                studios(isMain: true) { nodes { name } }
              }
            }
            """;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var payload = JsonSerializer.Serialize(new { query = gql, variables = new { s = title } });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await MediaHttp.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("Media", out var m) ||
                m.ValueKind != JsonValueKind.Object)
                return null;

            var format = m.TryGetProperty("format", out var fEl) ? fEl.GetString() : null;
            var source = m.TryGetProperty("source", out var sEl) ? sEl.GetString() : null;
            var status = m.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
            int? eps = m.TryGetProperty("episodes", out var eEl) && eEl.ValueKind == JsonValueKind.Number ? eEl.GetInt32() : null;
            int? yr = m.TryGetProperty("seasonYear", out var yEl) && yEl.ValueKind == JsonValueKind.Number ? yEl.GetInt32() : null;
            var syn = m.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;

            string? cover = null;
            if (m.TryGetProperty("coverImage", out var ci) && ci.ValueKind == JsonValueKind.Object)
            {
                cover = ci.TryGetProperty("extraLarge", out var xl) ? xl.GetString()
                      : (ci.TryGetProperty("large", out var lg) ? lg.GetString() : null);
            }

            var genres = new List<string>();
            if (m.TryGetProperty("genres", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in gArr.EnumerateArray())
                {
                    var gs = g.GetString();
                    if (!string.IsNullOrWhiteSpace(gs)) genres.Add(TranslateGenre(gs));
                }
            }

            string? studio = null;
            if (m.TryGetProperty("studios", out var stObj) &&
                stObj.TryGetProperty("nodes", out var nodes) &&
                nodes.ValueKind == JsonValueKind.Array)
            {
                var names = nodes.EnumerateArray()
                    .Select(n => n.TryGetProperty("name", out var nm) ? nm.GetString() : null)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Take(2)
                    .ToList();
                if (names.Count > 0) studio = string.Join(" & ", names);
            }

            return new AniListExtraMeta(
                TranslateFormat(format),
                TranslateSource(source),
                studio,
                TranslateStatus(status),
                eps,
                yr,
                genres,
                syn,
                cover);
        }
        catch
        {
            return null;
        }
    }

    private static string TranslateFormat(string? fmt) => fmt switch
    {
        "TV" => "Serie",
        "TV_SHORT" => "Corto",
        "MOVIE" => "Película",
        "SPECIAL" => "Especial",
        "OVA" => "OVA",
        "ONA" => "ONA",
        "MUSIC" => "Musical",
        _ => "Serie"
    };

    private static string? TranslateSource(string? src) => src switch
    {
        "MANGA" => "Manga",
        "LIGHT_NOVEL" => "Novela Ligera",
        "ORIGINAL" => "Original",
        "WEB_NOVEL" => "Novela Web",
        "VISUAL_NOVEL" => "Novela Visual",
        "VIDEO_GAME" => "Videojuego",
        "NOVEL" => "Novela",
        "DOUJINSHI" => "Doujinshi",
        "OTHER" => "Otro",
        _ => null
    };

    private static string TranslateStatus(string? st) => st switch
    {
        "FINISHED" => "Finalizado",
        "RELEASING" => "En emisión",
        "NOT_YET_RELEASED" => "Próximamente",
        "CANCELLED" => "Cancelado",
        "HIATUS" => "En pausa",
        _ => "En emisión"
    };

    private static string TranslateGenre(string genre) => genre.Trim() switch
    {
        "Action" => "Acción",
        "Adventure" => "Aventura",
        "Comedy" => "Comedia",
        "Drama" => "Drama",
        "Fantasy" => "Fantasía",
        "Horror" => "Terror",
        "Mystery" => "Misterio",
        "Psychological" => "Psicológico",
        "Romance" => "Romance",
        "Sci-Fi" => "Ciencia Ficción",
        "Slice of Life" => "Recuentos de la vida",
        "Sports" => "Deportes",
        "Supernatural" => "Sobrenatural",
        "Thriller" => "Suspenso",
        "Music" => "Música",
        "Mahou Shoujo" => "Chicas Mágicas",
        _ => genre.Trim()
    };

    private static string? CleanSynopsis(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = System.Text.RegularExpressions.Regex.Replace(raw, "<[^>]+>", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 700 ? s[..697] + "..." : s;
    }

    private static string NormalizeSearchKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        Span<char> buf = stackalloc char[raw.Length];
        var len = 0;
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch))
                buf[len++] = char.ToLowerInvariant(ch);
        }
        return new string(buf[..len]);
    }

    private static bool MatchesAnimeQueryFuzzy(string? candidateTitle, string normQuery, List<string> queryTokens)
    {
        var normTitle = NormalizeSearchKey(candidateTitle);
        if (string.IsNullOrWhiteSpace(normTitle) || string.IsNullOrWhiteSpace(normQuery))
            return false;
        if (normTitle.Contains(normQuery, StringComparison.Ordinal) ||
            normQuery.Contains(normTitle, StringComparison.Ordinal))
            return true;
        if (queryTokens.Count == 0)
            return false;

        if (queryTokens.All(tok => normTitle.Contains(tok, StringComparison.Ordinal)))
            return true;

        var titleWords = (candidateTitle ?? "")
            .Split([' ', '-', ':', ';', ',', '.', '!', '?', '(', ')', '[', ']', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeSearchKey)
            .Where(w => w.Length >= 2)
            .ToList();
        if (titleWords.Count == 0) return false;

        return queryTokens.All(qt =>
        {
            if (normTitle.Contains(qt, StringComparison.Ordinal)) return true;
            var maxDist = qt.Length >= 8 ? 2 : (qt.Length >= 5 ? 1 : 0);
            if (maxDist == 0) return false;
            return titleWords.Any(tw =>
                tw.Length > 0 && qt.Length > 0 && tw[0] == qt[0] &&
                Math.Abs(tw.Length - qt.Length) <= maxDist &&
                LevenshteinDistance(tw, qt) <= maxDist);
        });
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        var d = new int[n + 1, m + 1];
        for (var i = 0; i <= n; i++) d[i, 0] = i;
        for (var j = 0; j <= m; j++) d[0, j] = j;
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
            }
        }
        return d[n, m];
    }

    private static string MakeSlug(string title)
    {
        var chars = title.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var s = System.Text.RegularExpressions.Regex.Replace(new string(chars), "_+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(s)) s = "anime";
        return s.Length > 48 ? s[..48].TrimEnd('_') : s;
    }

    private static async Task SendStoredAnimeMenuAsync(long chatId, string slug, CancellationToken ct)
    {
        if (!State.StoredAnimes.TryGetValue(slug, out var anime) || anime.Episodes.Count == 0)
        {
            await SendMessageAsync(chatId, "No se encontraron capítulos disponibles para este anime.", ct);
            return;
        }

        await SendStoredEpisodesPageAsync(chatId, 0, anime, 0, ct);
    }

    private static async Task SendStoredEpisodesPageAsync(long chatId, int msgId, StoredAnime anime, int page, CancellationToken ct)
    {
        const int pageSize = 12;
        var totalPages = Math.Max(1, (int)Math.Ceiling(anime.Episodes.Count / (double)pageSize));
        page = Math.Clamp(page, 0, totalPages - 1);

        var slice = anime.Episodes.Skip(page * pageSize).Take(pageSize).ToList();
        var buttons = new List<InlineBtn[]>();

        foreach (var (ep, idx) in slice.Select((e, i) => (e, page * pageSize + i)))
        {
            buttons.Add([new InlineBtn($"🎬 {ep.EpisodeLabel} ({ep.SizeMb:F0} MB)", $"dl:{anime.Slug}:{idx}")]);
        }

        if (totalPages > 1)
        {
            var nav = new List<InlineBtn>();
            if (page > 0) nav.Add(new InlineBtn("⬅️ Anterior", $"dlp:{anime.Slug}:{page - 1}"));
            if (page < totalPages - 1) nav.Add(new InlineBtn("Siguiente ➡️", $"dlp:{anime.Slug}:{page + 1}"));
            if (nav.Count > 0) buttons.Add(nav.ToArray());
        }

        if (anime.Episodes.Count > 1)
        {
            buttons.Add([new InlineBtn($"📥 Recibir todos ({anime.Episodes.Count})", $"dlall:{anime.Slug}:0")]);
        }

        var text = $"🎌 *{EscapeMd(anime.Title)}*\nElige el capítulo que quieres recibir en 1080p:";
        if (msgId > 0)
        {
            await EditMessageAsync(chatId, msgId, text, buttons, ct);
        }
        else
        {
            var payload = new
            {
                chat_id = chatId,
                text,
                parse_mode = "Markdown",
                reply_markup = new { inline_keyboard = buttons.Select(row => row.Select(b => new { text = b.Text, callback_data = b.Data })) }
            };
            await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                ct);
        }
    }

    private static async Task HandleUserDownloadCallbackAsync(long chatId, int msgId, string action, string slug, string arg, CancellationToken ct)
    {
        if (!State.StoredAnimes.TryGetValue(slug, out var anime) || anime.Episodes.Count == 0)
        {
            await SendMessageAsync(chatId, "Este anime ya no está disponible en el almacén.", ct);
            return;
        }

        if (action == "dlp" && int.TryParse(arg, out var page))
        {
            await SendStoredEpisodesPageAsync(chatId, msgId, anime, page, ct);
            return;
        }

        if (action == "dl" && int.TryParse(arg, out var idx) && idx >= 0 && idx < anime.Episodes.Count)
        {
            await DeliverEpisodeFromStorageAsync(chatId, anime.Episodes[idx], ct);
            return;
        }

        if (action == "dlall")
        {
            foreach (var ep in anime.Episodes)
            {
                await DeliverEpisodeFromStorageAsync(chatId, ep, ct);
                await Task.Delay(350, ct);
            }
        }
    }

    private static async Task DeliverEpisodeFromStorageAsync(long userChatId, StoredEpisode ep, CancellationToken ct)
    {
        if (ep.StorageChatId != 0 && ep.MessageId > 0)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var copyPayload = new
                {
                    chat_id = userChatId,
                    from_chat_id = ep.StorageChatId,
                    message_id = ep.MessageId
                };
                using var resp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/copyMessage",
                    new StringContent(JsonSerializer.Serialize(copyPayload), Encoding.UTF8, "application/json"),
                    ct);
                if (resp.IsSuccessStatusCode) return;
                if ((int)resp.StatusCode == 429 && attempt < 3)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    await Task.Delay(TimeSpan.FromSeconds(TryParseRetryAfterSeconds(body)), ct);
                    continue;
                }
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(ep.FileId))
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var sendPayload = new
                {
                    chat_id = userChatId,
                    video = ep.FileId,
                    caption = $"🎬 *{EscapeMd(ep.Title)}*\n📺 1080p FHD · {ep.SizeMb:F1} MB",
                    parse_mode = "Markdown",
                    supports_streaming = true
                };
                using var resp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendVideo",
                    new StringContent(JsonSerializer.Serialize(sendPayload), Encoding.UTF8, "application/json"),
                    ct);
                if (resp.IsSuccessStatusCode) return;
                if ((int)resp.StatusCode == 429 && attempt < 3)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    await Task.Delay(TimeSpan.FromSeconds(TryParseRetryAfterSeconds(body)), ct);
                    continue;
                }
                break;
            }
        }
    }

    private static int TryParseRetryAfterSeconds(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("parameters", out var p) &&
                p.TryGetProperty("retry_after", out var ra) &&
                ra.TryGetInt32(out var sec) && sec > 0)
            {
                return Math.Min(sec + 1, 120);
            }
        }
        catch { }
        return 5;
    }

    private static async Task PostAnimeCardIfAvailableAsync(long chatId, CatalogItem item, CancellationToken ct)
    {
        try
        {
            await Artwork.EnrichCatalogItemsAsync([item], ct, onlyMissingCovers: false);
            var cleanTitle = !string.IsNullOrWhiteSpace(item.AnimeTitle)
                ? item.AnimeTitle
                : AnimeArtworkService.ExtractCleanAnimeTitle(item.Title);

            var cover = item.CoverImageUrl ?? item.BannerImageUrl;
            var synopsis = item.Synopsis;
            var genres = item.Genres;
            var year = item.Year;
            var score = item.AverageScore;

            if (string.IsNullOrWhiteSpace(cover) || string.IsNullOrWhiteSpace(synopsis))
            {
                var hits = await Artwork.SuggestAnimeAsync(cleanTitle, ct);
                var hit = hits.FirstOrDefault();
                if (hit is not null)
                {
                    cover ??= hit.CoverUrl ?? hit.BannerUrl;
                    if (string.IsNullOrWhiteSpace(synopsis)) synopsis = hit.Synopsis;
                    if (genres.Count == 0) genres = hit.Genres;
                    year ??= hit.Year;
                    score ??= hit.AverageScore;
                }
            }

            if (string.IsNullOrWhiteSpace(cover) && string.IsNullOrWhiteSpace(synopsis))
                return;

            // Si la URL es relativa (/api/proxy-image?url=...), extraer la URL real
            if (cover is not null && cover.StartsWith("/api/proxy-image?url=", StringComparison.OrdinalIgnoreCase))
            {
                cover = Uri.UnescapeDataString(cover["/api/proxy-image?url=".Length..]);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"🎌 *{EscapeMd(cleanTitle)}*");
            var meta = new List<string>();
            if (year is > 0) meta.Add($"📅 {year}");
            if (score is > 0) meta.Add($"⭐ {score}%");
            if (genres.Count > 0) meta.Add(string.Join(", ", genres.Take(4)));
            if (meta.Count > 0) sb.AppendLine(EscapeMd(string.Join(" · ", meta)));

            if (!string.IsNullOrWhiteSpace(synopsis))
            {
                var cleanSyn = System.Text.RegularExpressions.Regex.Replace(synopsis, "<[^>]+>", " ");
                cleanSyn = System.Text.RegularExpressions.Regex.Replace(cleanSyn, @"\s+", " ").Trim();
                if (cleanSyn.Length > 750) cleanSyn = cleanSyn[..747] + "...";
                sb.AppendLine();
                sb.Append(EscapeMd(cleanSyn));
            }

            var caption = sb.ToString();
            if (!string.IsNullOrWhiteSpace(cover) && Uri.TryCreate(cover, UriKind.Absolute, out _))
            {
                var photoPayload = new { chat_id = chatId, photo = cover, caption, parse_mode = "Markdown" };
                using var resp = await BotHttp.PostAsync(
                    $"{BotApiBase}/bot{BotToken}/sendPhoto",
                    new StringContent(JsonSerializer.Serialize(photoPayload), Encoding.UTF8, "application/json"),
                    ct);
                if (resp.IsSuccessStatusCode) return;
            }

            await SendMessageAsync(chatId, caption, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Card] Error: {ex.Message}");
        }
    }

    private static string BuildDedupKey(CatalogItem item)
        => (item.WebStreamPageUrl ?? item.DirectStreamUrl ?? item.Title).Trim().ToLowerInvariant();

    private static string SanitizeFileName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "episode" : (cleaned.Length > 80 ? cleaned[..80] : cleaned);
    }

    private static string EscapeMd(string s) => s.Replace("*", "\\*").Replace("_", "\\_").Replace("`", "\\`").Replace("[", "\\[");

    private static async Task NotifyAdminsAsync(string text, CancellationToken ct)
    {
        foreach (var id in AdminIds)
        {
            try { await SendMessageAsync(id, text, ct); } catch { }
        }
    }

    private static async Task<int> SendMessageAsync(long chatId, string text, CancellationToken ct)
    {
        var payload = new { chat_id = chatId, text, parse_mode = "Markdown" };
        using var resp = await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"[SendMessage] Error {(int)resp.StatusCode}: {json}");
            var fallback = new { chat_id = chatId, text };
            using var resp2 = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(fallback), Encoding.UTF8, "application/json"),
                ct);
            json = await resp2.Content.ReadAsStringAsync(ct);
        }
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m)
            ? m.GetInt32() : 0;
    }

    private static async Task<int> SendButtonsMessageAsync(long chatId, string text, List<InlineBtn[]> buttons, CancellationToken ct, int? messageThreadId = null)
    {
        var replyMarkup = new { inline_keyboard = buttons.Select(row => row.Select(b => new { text = b.Text, callback_data = b.Data })) };
        object payload = messageThreadId.HasValue
            ? new
            {
                chat_id = chatId,
                message_thread_id = messageThreadId.Value,
                text,
                parse_mode = "Markdown",
                reply_markup = replyMarkup
            }
            : new
            {
                chat_id = chatId,
                text,
                parse_mode = "Markdown",
                reply_markup = replyMarkup
            };
        using var resp = await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"[SendButtonsMessage] Error {(int)resp.StatusCode}: {json}");
            object fallback = messageThreadId.HasValue
                ? new { chat_id = chatId, message_thread_id = messageThreadId.Value, text, reply_markup = replyMarkup }
                : new { chat_id = chatId, text, reply_markup = replyMarkup };
            using var resp2 = await BotHttp.PostAsync(
                $"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(fallback), Encoding.UTF8, "application/json"),
                ct);
            json = await resp2.Content.ReadAsStringAsync(ct);
        }
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("message_id", out var m)
            ? m.GetInt32() : 0;
    }

    private static async Task EditMessageAsync(long chatId, int messageId, string text, List<InlineBtn[]>? buttons, CancellationToken ct)
    {
        if (messageId <= 0)
        {
            await SendMessageAsync(chatId, text, ct);
            return;
        }

        object payload = buttons is not null
            ? new
            {
                chat_id = chatId,
                message_id = messageId,
                text,
                parse_mode = "Markdown",
                reply_markup = new { inline_keyboard = buttons.Select(row => row.Select(b => new { text = b.Text, callback_data = b.Data })) }
            }
            : new { chat_id = chatId, message_id = messageId, text, parse_mode = "Markdown" };

        await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/editMessageText",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
    }

    private static async Task AnswerCallbackAsync(string callbackQueryId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(callbackQueryId)) return;
        var payload = new { callback_query_id = callbackQueryId };
        await BotHttp.PostAsync(
            $"{BotApiBase}/bot{BotToken}/answerCallbackQuery",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            ct);
    }

    private static bool ContainsUnauthorizedExternalLink(JsonElement msg, string text)
    {
        bool IsAllowedUrl(string raw)
        {
            return raw.Contains("t.me/AnimeW93", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("t.me/AnimeWchat", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("t.me/NierxMO_bot", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("github.com/NierPe/AnimeW", StringComparison.OrdinalIgnoreCase);
        }

        if (msg.TryGetProperty("entities", out var ents) && ents.ValueKind == JsonValueKind.Array)
        {
            foreach (var ent in ents.EnumerateArray())
            {
                var et = ent.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (et == "text_link" && ent.TryGetProperty("url", out var uEl))
                {
                    var u = uEl.GetString() ?? "";
                    if (!IsAllowedUrl(u)) return true;
                }
                else if (et == "url" && ent.TryGetProperty("offset", out var offEl) && ent.TryGetProperty("length", out var lenEl))
                {
                    var off = offEl.GetInt32();
                    var len = lenEl.GetInt32();
                    if (off >= 0 && off + len <= text.Length)
                    {
                        var sub = text.Substring(off, len);
                        if (!IsAllowedUrl(sub)) return true;
                    }
                }
            }
        }

        if (msg.TryGetProperty("caption_entities", out var cents) && cents.ValueKind == JsonValueKind.Array)
        {
            foreach (var ent in cents.EnumerateArray())
            {
                var et = ent.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
                if (et == "text_link" && ent.TryGetProperty("url", out var uEl))
                {
                    var u = uEl.GetString() ?? "";
                    if (!IsAllowedUrl(u)) return true;
                }
                else if (et == "url")
                {
                    return true;
                }
            }
        }

        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, @"(?:https?://|t\.me/|www\.)\S+", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (!IsAllowedUrl(m.Value))
                return true;
        }
        return false;
    }

    private static async Task ApplyGroupWarnAsync(long chatId, long userId, string userDisplay, string reason, int? threadId, CancellationToken ct)
    {
        var count = State.UserWarns.TryGetValue(userId, out var cur) ? cur + 1 : 1;
        if (count >= 3)
        {
            State.UserWarns[userId] = 0;
            await SaveStateAsync();

            var untilUnix = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
            var payload = new
            {
                chat_id = chatId,
                user_id = userId,
                until_date = untilUnix,
                permissions = new
                {
                    can_send_messages = false,
                    can_send_audios = false,
                    can_send_documents = false,
                    can_send_photos = false,
                    can_send_videos = false,
                    can_send_video_notes = false,
                    can_send_voice_notes = false,
                    can_send_polls = false,
                    can_send_other_messages = false,
                    can_add_web_page_previews = false
                }
            };
            await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/restrictChatMember",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), ct);

            var msgText = $"🔇 *{EscapeMd(userDisplay)}* fue muteado automáticamente *1 hora* tras acumular 3/3 advertencias.\n📝 Motivo: {EscapeMd(reason)}";
            object sendPayload = threadId.HasValue
                ? new { chat_id = chatId, message_thread_id = threadId.Value, text = msgText, parse_mode = "Markdown" }
                : new { chat_id = chatId, text = msgText, parse_mode = "Markdown" };
            await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/sendMessage",
                new StringContent(JsonSerializer.Serialize(sendPayload), Encoding.UTF8, "application/json"), ct);
            return;
        }

        State.UserWarns[userId] = count;
        await SaveStateAsync();

        var warnText = $"⚠️ *Advertencia ({count}/3)* para {EscapeMd(userDisplay)}.\n📝 Motivo: {EscapeMd(reason)}\n_(A las 3 advertencias se aplicará muteo automático de 1h)._";
        object warnPayload = threadId.HasValue
            ? new { chat_id = chatId, message_thread_id = threadId.Value, text = warnText, parse_mode = "Markdown" }
            : new { chat_id = chatId, text = warnText, parse_mode = "Markdown" };
        await BotHttp.PostAsync($"{BotApiBase}/bot{BotToken}/sendMessage",
            new StringContent(JsonSerializer.Serialize(warnPayload), Encoding.UTF8, "application/json"), ct);
    }

    private static async Task ShowAdminStatsAsync(long chatId, int msgId, CancellationToken ct)
    {
        var totalAnimes = State.StoredAnimes.Count;
        var publishedAnimes = State.StoredAnimes.Values.Count(a => a.PublicMessageId > 0);
        var totalCaps = State.StoredAnimes.Values.Sum(a => a.Episodes.Count);
        var totalDownloads = State.StoredAnimes.Values.Sum(a => a.DownloadCount);

        var topDownloaded = State.StoredAnimes.Values
            .Where(a => a.DownloadCount > 0)
            .OrderByDescending(a => a.DownloadCount)
            .Take(5)
            .ToList();

        var diskInfo = "N/D";
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(DataDir)) ?? "/";
            var di = new DriveInfo(root);
            diskInfo = $"{di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0):F1} GB libres";
        }
        catch { }

        var sb = new StringBuilder();
        sb.AppendLine("📈 *Estadísticas rápidas — AnimeW Bot*\n");
        sb.AppendLine($"• Animes en almacén: `{totalAnimes}` (`{publishedAnimes}` publicados)");
        sb.AppendLine($"• Capítulos indexados: `{totalCaps}`");
        sb.AppendLine($"• Descargas enviadas: `{totalDownloads}`");
        sb.AppendLine($"• Solicitudes atendidas: `{State.TotalRequestsHandled}` (pendientes manuales: `{State.AnimeRequests.Count}`)");
        sb.AppendLine($"• Disco libre en VPS: `{diskInfo}`\n");

        if (topDownloaded.Count > 0)
        {
            sb.AppendLine("🏆 *Top más descargados:*");
            var rank = 0;
            foreach (var item in topDownloaded)
            {
                rank++;
                sb.AppendLine($"{rank}. *{EscapeMd(item.Title)}* — `{item.DownloadCount}` descargas");
            }
        }
        else
        {
            sb.AppendLine("🏆 *Top más descargados:* aún sin descargas registradas.");
        }

        await EditMessageAsync(
            chatId,
            msgId,
            sb.ToString(),
            [[new InlineBtn("🔄 Actualizar", "adm:stats:0"), new InlineBtn("🔙 Volver al menú", "adm:menu:0")]],
            ct);
    }

    private static async Task LoadStateAsync()
    {
        await StateLock.WaitAsync();
        try
        {
            if (File.Exists(StatePath))
            {
                var json = await File.ReadAllTextAsync(StatePath);
                State = JsonSerializer.Deserialize<BotState>(json, JsonOpts) ?? new BotState();
            }
        }
        catch { State = new BotState(); }
        finally { StateLock.Release(); }
    }

    private static async Task SaveStateAsync()
    {
        await StateLock.WaitAsync();
        try
        {
            var tmp = StatePath + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(State, JsonOpts));
            File.Move(tmp, StatePath, overwrite: true);
        }
        finally { StateLock.Release(); }
    }

    private enum BatchKind { Anime, Daily }
    private sealed record InlineBtn(string Text, string Data);
    private sealed record UploadJob(CatalogItem Item, long NotifyChatId, bool IsAuto = false, string? BatchId = null);
    private sealed record UploadedEpisodeInfo(CatalogItem Item, int StorageMessageId, string? FileId, double SizeMb);

    private sealed class ActiveBatch
    {
        private readonly object _sync = new();
        private readonly List<UploadedEpisodeInfo> _uploaded = [];
        private int _completedJobs;
        private int _failedJobs;
        private bool _aborted;
        private bool _headerStarted;

        public required string BatchId { get; init; }
        public required BatchKind Kind { get; init; }
        public required int TotalJobs { get; init; }
        public required long TargetChatId { get; init; }
        public required long StorageChatId { get; init; }
        public required long NotifyChatId { get; init; }
        public string? AnimeName { get; init; }
        public string? DateDisplay { get; init; }
        public string? DailyKey { get; init; }
        public long OrderSeq { get; init; }
        public int StatusMessageId { get; set; }
        public long? RequesterChatId { get; init; }
        public int UserStatusMsgId { get; set; }

        public int GetCompletedCount()
        {
            lock (_sync) return _completedJobs;
        }

        public bool TryMarkHeaderStarted()
        {
            lock (_sync)
            {
                if (_headerStarted) return false;
                _headerStarted = true;
                return true;
            }
        }

        public void AddUploaded(UploadedEpisodeInfo info)
        {
            lock (_sync) _uploaded.Add(info);
        }

        public bool MarkOneCompleted()
        {
            lock (_sync)
            {
                _completedJobs++;
                return _completedJobs >= TotalJobs;
            }
        }

        public int IncrementFailed()
        {
            lock (_sync)
            {
                _failedJobs++;
                return _failedJobs;
            }
        }

        public bool TryMarkAborted()
        {
            lock (_sync)
            {
                if (_aborted) return false;
                _aborted = true;
                return true;
            }
        }

        public List<UploadedEpisodeInfo> GetUploadedSnapshot()
        {
            lock (_sync) return [.. _uploaded];
        }
    }

    private sealed class BotState
    {
        public long? TargetChatId { get; set; }
        public long? StorageChatId { get; set; }
        public List<string> Sources { get; set; } = ["https://animeav1.com/", "https://animeflv.or.at/"];
        public bool AutoPublishEnabled { get; set; }
        public int AutoIntervalMinutes { get; set; } = 10;
        public int AutoPublishHour { get; set; } = 23;
        public int AutoPublishMinute { get; set; } = 58;
        public string? LastAutoRunDate { get; set; }
        public HashSet<string> UploadedKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, StoredAnime> StoredAnimes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DailyBatch> DailyBatches { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, PendingAnimeRequest> AnimeRequests { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> KnownUsers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? ActiveManualStorageSlug { get; set; }
        public long? WelcomeGroupChatId { get; set; }
        public DateTimeOffset? LastGroupPromoAt { get; set; }
        public int LastGroupPromoMessageId { get; set; }
        public int TotalRequestsHandled { get; set; }
        public Dictionary<long, int> UserWarns { get; set; } = new();
        public Dictionary<long, string> UserDailyRequests { get; set; } = new();
    }

    private sealed class PendingAnimeRequest
    {
        public string Id { get; set; } = string.Empty;
        public string Query { get; set; } = string.Empty;
        public long UserId { get; set; }
        public long UserChatId { get; set; }
        public string UserDisplay { get; set; } = string.Empty;
        public int TopicMessageId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class DailyBatch
    {
        public string Key { get; set; } = string.Empty;
        public string DateDisplay { get; set; } = string.Empty;
        public int PublicMessageId { get; set; }
        public List<StoredEpisode> Episodes { get; set; } = [];
    }

    private sealed class StoredAnime
    {
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? CoverUrl { get; set; }
        public string? CoverFileId { get; set; }
        public string? ManualCaption { get; set; }
        public int? Year { get; set; }
        public int? Score { get; set; }
        public List<string> Genres { get; set; } = [];
        public string? Synopsis { get; set; }
        public string? MediaType { get; set; }
        public string? SourceMaterial { get; set; }
        public string? Studio { get; set; }
        public string? AiringStatus { get; set; }
        public int? TotalEpisodes { get; set; }
        public bool StorageCardPosted { get; set; }
        public int PublicMessageId { get; set; }
        public int DownloadCount { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public List<StoredEpisode> Episodes { get; set; } = [];
    }

    private sealed class StoredEpisode
    {
        public string Title { get; set; } = string.Empty;
        public string EpisodeLabel { get; set; } = string.Empty;
        public long StorageChatId { get; set; }
        public int MessageId { get; set; }
        public string? FileId { get; set; }
        public double SizeMb { get; set; }
    }
}
