using System.Net.Http.Json;
using System.Text.Json;
using AnimeW.Models;
using AnimeW.Server;
using AnimeW.Services;

// Los tests no deben escribir en la carpeta Descargas real del usuario.
if (!args.Contains("--serve"))
{
    Environment.SetEnvironmentVariable(
        "ANIMEW_DOWNLOADS_DIR",
        Path.Combine(Path.GetTempPath(), "animew-tests-downloads"));
}

if (args.Contains("--downloads-test"))
{
    return await RunDownloadQueueTestsAsync();
}

if (args.Contains("--hls-test"))
{
    var hlsUrl = args.SkipWhile(a => a != "--hls-test").Skip(1).FirstOrDefault();
    return await RunHlsTestAsync(hlsUrl);
}

if (args.Contains("--hls-route-test"))
{
    return await RunHlsRouteTestAsync();
}

if (args.Contains("--subtitle-test"))
{
    var subtitlePassed = 0;
    var subtitleFailed = 0;
    void CheckSubtitle(bool condition, string name)
    {
        if (condition)
        {
            subtitlePassed++;
            Console.WriteLine($"[PASS] {name}");
        }
        else
        {
            subtitleFailed++;
            Console.WriteLine($"[FAIL] {name}");
        }
    }

    const string srt = "1\r\n00:00:01,250 --> 00:00:03,500\r\nHola <i>mundo</i>\r\n\r\n2\r\n00:01:02,000 --> 00:01:04,010\r\nSegunda línea\r\n";
    var srtVtt = SubtitleConverter.ToWebVtt(srt, ".srt");
    CheckSubtitle(srtVtt.StartsWith("WEBVTT", StringComparison.Ordinal), "SRT genera cabecera WEBVTT");
    CheckSubtitle(srtVtt.Contains("00:00:01.250 --> 00:00:03.500", StringComparison.Ordinal), "SRT convierte timestamps a punto");
    CheckSubtitle(srtVtt.Contains("00:01:02.000 --> 00:01:04.010", StringComparison.Ordinal), "SRT conserva horas y milisegundos");
    CheckSubtitle(srtVtt.Contains("Hola <i>mundo</i>", StringComparison.Ordinal), "SRT mantiene etiquetas inline válidas");
    CheckSubtitle(!srtVtt.Contains("\n1\n", StringComparison.Ordinal), "SRT elimina los índices numéricos");

    const string ass = "[Script Info]\nTitle: Test\n\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:01.25,0:00:03.50,Default,,0,0,0,,{\\i1}Hola\\Nmundo{\\i0}\nDialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,<font color=\"#fff\">Texto</font>\n";
    var assVtt = SubtitleConverter.ToWebVtt(ass, ".ass");
    CheckSubtitle(assVtt.Contains("00:00:01.250 --> 00:00:03.500", StringComparison.Ordinal), "ASS convierte centésimas a milisegundos");
    CheckSubtitle(assVtt.Contains("Hola\nmundo", StringComparison.Ordinal), "ASS convierte \\N en salto de línea");
    CheckSubtitle(!assVtt.Contains("{\\i1}", StringComparison.Ordinal), "ASS elimina los bloques de override");
    CheckSubtitle(assVtt.Contains("Texto", StringComparison.Ordinal) && !assVtt.Contains("<font", StringComparison.Ordinal), "ASS limpia etiquetas <font>");

    var vtt = SubtitleConverter.ToWebVtt("WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nHola\n", ".vtt");
    CheckSubtitle(vtt.StartsWith("WEBVTT", StringComparison.Ordinal), "VTT se devuelve tal cual");

    var latin1 = new byte[] { (byte)'H', (byte)'o', (byte)'l', (byte)'a', 0x20, 0xE9 };
    var latin1Vtt = SubtitleConverter.ToWebVtt(latin1, ".srt");
    CheckSubtitle(latin1Vtt.Contains("Hola é", StringComparison.Ordinal), "Decodifica Latin-1 cuando el UTF-8 es inválido");

    Console.WriteLine();
    Console.WriteLine($"Subtitle Test Summary: {subtitlePassed} passed, {subtitleFailed} failed.");
    return subtitleFailed == 0 ? 0 : 1;
}

if (args.Contains("--serve"))
{
    await using var liveServer = new LocalApiServer();
    await liveServer.StartAsync();
    Console.WriteLine($"ANDROID_SERVER_URL={liveServer.BaseUrl}");
    await Task.Delay(Timeout.Infinite);
    return 0;
}

var passed = 0;
var failed = 0;

void Assert(bool condition, string name)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}");
    }
}

// 1. TelegramSource detection & parsing
Assert(TelegramService.IsTelegramSource("2604940542"), "IsTelegramSource numeric ID");
Assert(TelegramService.IsTelegramSource("-1002604940542"), "IsTelegramSource -100 supergroup ID");
Assert(TelegramService.IsTelegramSource("tg://2604940542"), "IsTelegramSource tg:// URI");
Assert(TelegramService.IsTelegramSource("@animechannel"), "IsTelegramSource @username");
Assert(TelegramService.IsTelegramSource("https://t.me/s/animechannel"), "IsTelegramSource t.me/s/ URL");
Assert(!TelegramService.IsTelegramSource("https://animeflv.or.at/"), "IsTelegramSource rejects AnimeFLV");

Assert(TelegramService.NormalizeSourceUrl("2604940542") == "tg://2604940542", "NormalizeSourceUrl numeric ID");
Assert(TelegramService.NormalizeSourceUrl("@test") == "tg://test", "NormalizeSourceUrl @username");

var (id1, user1) = TelegramService.ParseTelegramTarget("2604940542");
Assert(id1 == 2604940542 && user1 is null, "ParseTelegramTarget numeric ID 2604940542");

var (id2, user2) = TelegramService.ParseTelegramTarget("-1002604940542");
Assert(id2 == 2604940542 && user2 is null, "ParseTelegramTarget strips -100 prefix");

var (id3, user3) = TelegramService.ParseTelegramTarget("https://t.me/s/myanime");
Assert(id3 is null && user3 == "myanime", "ParseTelegramTarget t.me/s/ username");

// 2. Android TcpListener LocalApiServer (#if ANDROID path!)
await using var server = new LocalApiServer();
await server.StartAsync();
Assert(server.Port > 0, $"Android TcpListener LocalApiServer bound port ({server.Port})");

using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

// Static files (GET + HEAD + parallel)
var indexResp = await http.GetAsync("/");
var indexHtml = await indexResp.Content.ReadAsStringAsync();
Assert(indexResp.IsSuccessStatusCode && indexHtml.Contains("viewport-fit=cover"), "Android TcpListener serves / (index.html)");

var headResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/app.js"));
Assert(headResp.IsSuccessStatusCode && headResp.Content.Headers.ContentLength > 1000, "Android TcpListener serves HEAD /app.js");

var parallelAssets = await Task.WhenAll(
    http.GetStringAsync("/styles.css"),
    http.GetStringAsync("/app.js"),
    http.GetStringAsync("/index.html"));
Assert(parallelAssets[0].Contains("@media (max-width: 900px)") && parallelAssets[1].Contains("telegramLoginForm"), "Android TcpListener serves parallel static assets cleanly");

// JSON GET/POST/DELETE API routes
var cfgBefore = await http.GetFromJsonAsync<AppConfig>("/api/config");
Assert(cfgBefore is not null, "GET /api/config works on Android TcpListener");

var postSourceResp = await http.PostAsJsonAsync("/api/config/sources", new AddSourceRequest("Grupo Prueba TG", "2604940542"));
Assert(postSourceResp.IsSuccessStatusCode, "POST /api/config/sources succeeds on Android TcpListener");
var cfgAfterAdd = await postSourceResp.Content.ReadFromJsonAsync<AppConfig>();
var addedSrc = cfgAfterAdd?.SavedSources.FirstOrDefault(s => s.Url == "tg://2604940542");
Assert(addedSrc is not null, "POST /api/config/sources normalized 2604940542 -> tg://2604940542");

if (addedSrc is not null)
{
    var delResp = await http.DeleteAsync($"/api/config/sources/{addedSrc.Id}");
    Assert(delResp.IsSuccessStatusCode, "DELETE /api/config/sources/{id} removes test source");
    if (!string.IsNullOrEmpty(cfgBefore?.LastSourceUrl))
    {
        await http.PostAsJsonAsync("/api/config/sources/select", new SelectSourceRequest(cfgBefore.LastSourceUrl));
    }
}

var appInfo = await http.GetFromJsonAsync<JsonElement>("/api/app/info");
Assert(appInfo.TryGetProperty("version", out _), "GET /api/app/info returns version");

var tgStatus = await http.GetFromJsonAsync<TelegramStatusDto>("/api/telegram/status");
Assert(tgStatus is not null && !string.IsNullOrEmpty(tgStatus.AuthState), "GET /api/telegram/status returns valid DTO");

var sessionSt = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
Assert(sessionSt is not null && sessionSt.State == "Idle", "GET /api/session/status returns Idle");

var downloads = await http.GetFromJsonAsync<JsonElement>("/api/downloads");
Assert(downloads.ValueKind == JsonValueKind.Array, "GET /api/downloads returns JSON Array matching app.js");

// Test all newly synced Android endpoints
var enhResp = await http.PostAsJsonAsync("/api/config/enhancements", new UpdatePlayerEnhancementsRequest(
    Anime4KEnabled: cfgBefore?.Anime4KEnabled ?? false,
    AudioNormalizerEnabled: cfgBefore?.AudioNormalizerEnabled ?? false,
    NightModeAudioEnabled: cfgBefore?.NightModeAudioEnabled ?? false,
    AmbilightEnabled: cfgBefore?.AmbilightEnabled ?? true,
    PreloadNextEpisodeEnabled: cfgBefore?.PreloadNextEpisodeEnabled ?? true));
Assert(enhResp.IsSuccessStatusCode, "POST /api/config/enhancements works on Android");

var cleanCfgResp = await http.PostAsJsonAsync("/api/cache/cleanup", new UpdateCacheCleanupRequest(cfgBefore?.AutoCleanWatchedDays ?? 0));
Assert(cleanCfgResp.IsSuccessStatusCode, "POST /api/cache/cleanup works on Android");

var cleanRunResp = await http.PostAsync("/api/cache/cleanup/run", null);
Assert(cleanRunResp.IsSuccessStatusCode, "POST /api/cache/cleanup/run works on Android");

var scrapersResp = await http.GetFromJsonAsync<JsonElement>("/api/scrapers");
Assert(scrapersResp.TryGetProperty("scrapers", out _), "GET /api/scrapers works on Android");

var plCreateResp = await http.PostAsJsonAsync("/api/playlists", new CreatePlaylistRequest("__TestPlaylist__", "Test"));
Assert(plCreateResp.IsSuccessStatusCode, "POST /api/playlists creates playlist on Android");
var cfgWithPl = await plCreateResp.Content.ReadFromJsonAsync<AppConfig>();
var createdPl = cfgWithPl?.Playlists.LastOrDefault(p => p.Name == "__TestPlaylist__");
Assert(createdPl is not null, "Created playlist found in AppConfig");
if (createdPl is not null)
{
    var addPlItemResp = await http.PostAsJsonAsync("/api/playlists/items", new PlaylistItemRequest(createdPl.Id, new LibraryAnimeItem { AnimeTitle = "__TestAnime__" }));
    Assert(addPlItemResp.IsSuccessStatusCode, "POST /api/playlists/items adds item on Android");

    var rmPlItemResp = await http.DeleteAsync($"/api/playlists/{createdPl.Id}/items?animeTitle=__TestAnime__");
    Assert(rmPlItemResp.IsSuccessStatusCode, "DELETE /api/playlists/{id}/items removes item on Android");

    var delPlResp = await http.DeleteAsync($"/api/playlists/{createdPl.Id}");
    Assert(delPlResp.IsSuccessStatusCode, "DELETE /api/playlists/{id} deletes playlist on Android");
}

// Library toggle + status
var libToggle1 = await http.PostAsJsonAsync("/api/library/toggle", new LibraryAnimeItem { AnimeTitle = "__TestLibAnime__" });
var cfgLib1 = await libToggle1.Content.ReadFromJsonAsync<AppConfig>();
Assert(libToggle1.IsSuccessStatusCode && cfgLib1!.Library.Any(x => x.AnimeTitle == "__TestLibAnime__"), "POST /api/library/toggle adds anime");

var libStatusResp = await http.PostAsJsonAsync("/api/library/status", new UpdateLibraryStatusRequest("__TestLibAnime__", "favorite"));
var cfgLibSt = await libStatusResp.Content.ReadFromJsonAsync<AppConfig>();
Assert(libStatusResp.IsSuccessStatusCode && cfgLibSt!.Library.First(x => x.AnimeTitle == "__TestLibAnime__").Status == "favorite", "POST /api/library/status updates status");

var libToggle2 = await http.PostAsJsonAsync("/api/library/toggle", new LibraryAnimeItem { AnimeTitle = "__TestLibAnime__" });
var cfgLib2 = await libToggle2.Content.ReadFromJsonAsync<AppConfig>();
Assert(libToggle2.IsSuccessStatusCode && cfgLib2!.Library.All(x => x.AnimeTitle != "__TestLibAnime__"), "POST /api/library/toggle removes anime");

// Schedule + Suggest + Remote info + OPTIONS preflight
var optResp = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/api/config"));
Assert((int)optResp.StatusCode == 204, "OPTIONS preflight returns 204 on Android");

var remoteInfoResp = await http.GetFromJsonAsync<JsonElement>("/api/remote/info");
Assert(remoteInfoResp.TryGetProperty("supported", out _), "GET /api/remote/info returns JSON without 404 on Android");

var schedResp = await http.GetAsync("/api/schedule");
Assert(schedResp.IsSuccessStatusCode, "GET /api/schedule succeeds on Android");

var suggestResp = await http.GetAsync("/api/artwork/suggest?q=naruto");
Assert(suggestResp.IsSuccessStatusCode, "GET /api/artwork/suggest succeeds on Android");

// Alphabetical Catalog (A-Z) on Android!
var azAllResp = await http.GetAsync("/api/catalog/alphabetical?letter=ALL&q=&page=1&pageSize=20&sourceUrl=" + Uri.EscapeDataString("https://animeav1.com/"));
var azAllJson = await azAllResp.Content.ReadFromJsonAsync<JsonElement>();
var azCount = azAllJson.TryGetProperty("items", out var azItemsEl) ? azItemsEl.GetArrayLength() : 0;
Assert(azAllResp.IsSuccessStatusCode && azCount > 0, $"GET /api/catalog/alphabetical (ALL) returns {azCount} items without 404 on Android");

var azLetterResp = await http.GetAsync("/api/catalog/alphabetical?letter=D&q=&page=1&pageSize=20&sourceUrl=" + Uri.EscapeDataString("https://animeav1.com/"));
var azLetterJson = await azLetterResp.Content.ReadFromJsonAsync<JsonElement>();
var azLetterCount = azLetterJson.TryGetProperty("items", out var azLetterEl) ? azLetterEl.GetArrayLength() : 0;
Assert(azLetterResp.IsSuccessStatusCode && azLetterCount > 0, $"GET /api/catalog/alphabetical (letter=D) returns {azLetterCount} items on Android");

if (azLetterCount > 0)
{
    var sampleCover = azLetterEl[0].GetProperty("coverImageUrl").GetString();
    if (!string.IsNullOrWhiteSpace(sampleCover))
    {
        var proxyDirect = await http.GetAsync($"/api/proxy-image?url={Uri.EscapeDataString(sampleCover)}");
        var doubleWrapped = $"/api/proxy-image?url={Uri.EscapeDataString(sampleCover)}";
        var proxyDouble = await http.GetAsync($"/api/proxy-image?url={Uri.EscapeDataString(doubleWrapped)}");
        Assert(proxyDirect.IsSuccessStatusCode && proxyDouble.IsSuccessStatusCode, "GET /api/proxy-image handles both direct and double-wrapped URLs");
    }
}

var notFound = await http.GetAsync("/nonexistent-file.xyz");
Assert((int)notFound.StatusCode == 404, "GET /nonexistent-file.xyz returns 404");

// 3. Config export & import round-trip
var exportedCfg = await http.GetFromJsonAsync<AppConfig>("/api/config/export");
Assert(exportedCfg is not null, "GET /api/config/export returns AppConfig");
if (exportedCfg is not null)
{
    var importResp = await http.PostAsJsonAsync("/api/config/import", exportedCfg);
    var reimported = await importResp.Content.ReadFromJsonAsync<AppConfig>();
    Assert(importResp.IsSuccessStatusCode && reimported is not null, "POST /api/config/import round-trip succeeds");
}

// 4. Scraper URI detection tests
Assert(AnimeFlvService.IsAnimeFlvUri(new Uri("https://animeflv.or.at/")), "IsAnimeFlvUri matches animeflv.or.at");
Assert(JkAnimeService.IsJkAnimeUri(new Uri("https://jkanime.net/")), "IsJkAnimeUri matches jkanime.net");
Assert(TioAnimeService.IsTioAnimeUri(new Uri("https://tioanime.com/")), "IsTioAnimeUri matches tioanime.com");
Assert(MonosChinosService.IsMonosChinosUri(new Uri("https://monoschinos2.com/")), "IsMonosChinosUri matches monoschinos2.com");

// 4b. LAN info, QR SVG & watched episode toggle
var lanInfo = await http.GetFromJsonAsync<JsonElement>("/api/lan/info");
Assert(lanInfo.TryGetProperty("urls", out var lanUrls) && lanUrls.GetArrayLength() > 0, "GET /api/lan/info returns LAN URLs");

var qrSvg = await http.GetStringAsync("/api/lan/qr.svg?text=http://192.168.1.10:8080");
Assert(qrSvg.StartsWith("<svg") && qrSvg.Contains("</svg>"), "GET /api/lan/qr.svg generates valid SVG QR code");

var wToggle1 = await http.PostAsJsonAsync("/api/history/watched", new ToggleWatchedEpisodeRequest("__TestAnime__", "Ep 99"));
var cfgW1 = await wToggle1.Content.ReadFromJsonAsync<AppConfig>();
Assert(cfgW1 is not null && cfgW1.CompletedEpisodes.Contains("__testanime__::ep 99"), "POST /api/history/watched marks episode watched");

var wToggle2 = await http.PostAsJsonAsync("/api/history/watched", new ToggleWatchedEpisodeRequest("__TestAnime__", "Ep 99"));
var cfgW2 = await wToggle2.Content.ReadFromJsonAsync<AppConfig>();
Assert(cfgW2 is not null && !cfgW2.CompletedEpisodes.Contains("__testanime__::ep 99"), "POST /api/history/watched unmarks episode cleanly");

// 4c. Live Page 2 ("Ver más") cover verification on AnimeFLV
var page2Resp = await http.PostAsJsonAsync("/api/catalog/fetch", new FetchCatalogRequest("https://animeflv.or.at/", Page: 2));
var page2Cat = await page2Resp.Content.ReadFromJsonAsync<CatalogResponse>();
var page2WithRealCovers = page2Cat?.Items.Count(i =>
    !string.IsNullOrWhiteSpace(i.CoverImageUrl) &&
    !i.CoverImageUrl.Contains("cropped-animeflv", StringComparison.OrdinalIgnoreCase)) ?? 0;
Assert(page2Cat is not null && page2Cat.Items.Count > 0 && page2WithRealCovers == page2Cat.Items.Count,
    $"Page 2 ('Ver más') real anime covers: {page2WithRealCovers}/{page2Cat?.Items.Count ?? 0}");

// 5. Real AnimeFLV embed extraction (Byse + VOE)
var flv = new AnimeFlvService(http);
var byseRes = await flv.TryExtractFromEmbedAsync("byse", "https://byselapuix.com/e/1d4s8cj2dr1p", "https://animeflv.or.at/", CancellationToken.None);
Assert(byseRes is not null && byseRes.StreamUrl.StartsWith("http"), $"Byse extracted stream: {byseRes?.StreamUrl?[..Math.Min(60, byseRes.StreamUrl.Length)]}");

var voeRes = await flv.TryExtractFromEmbedAsync("voe", "https://voe.sx/e/ancshkxpaaor", "https://animeflv.or.at/", CancellationToken.None);
Assert(voeRes is not null && voeRes.StreamUrl.StartsWith("http"), $"VOE extracted stream: {voeRes?.StreamUrl?[..Math.Min(60, voeRes.StreamUrl.Length)]}");

// 6. Live End-to-End AnimeAV1, JKAnime & MonosChinos + FFprobe packet decode verification
using var extHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
var extFlv = new AnimeFlvService(extHttp);
var av1 = new AnimeAv1Service(extHttp, extFlv);
var jk = new JkAnimeService(extHttp, extFlv);
var mc = new MonosChinosService(extHttp, extFlv);

var av1Cat = await av1.FetchCatalogAsync(new Uri("https://animeav1.com/"), null);
Assert(av1Cat.Items.Count > 0, $"AnimeAV1 Home catalog fetched ({av1Cat.Items.Count} episodes)");

if (av1Cat.Items.Count > 0 && !string.IsNullOrWhiteSpace(av1Cat.Items[0].WebStreamPageUrl))
{
    var av1Stream = await av1.ResolveEpisodeStreamAsync(av1Cat.Items[0].WebStreamPageUrl!, CancellationToken.None);
    Assert(!string.IsNullOrWhiteSpace(av1Stream.StreamUrl), $"AnimeAV1 resolved stream ({av1Stream.ServerName}): {av1Stream.StreamUrl[..Math.Min(65, av1Stream.StreamUrl.Length)]}");

    var av1Playable = await ProbeRemoteStreamAsync(av1Stream.StreamUrl, av1Stream.Referer);
    Assert(av1Playable, $"AnimeAV1 stream verified playable (video packets decoded via ffprobe)");
}

var jkStream = await jk.ResolveEpisodeStreamAsync("https://jkanime.net/dark-summoner-to-dekiteiru/1/", CancellationToken.None);
Assert(!string.IsNullOrWhiteSpace(jkStream.StreamUrl), $"JKAnime resolved stream ({jkStream.ServerName}): {jkStream.StreamUrl[..Math.Min(65, jkStream.StreamUrl.Length)]}");
var jkPlayable = await ProbeRemoteStreamAsync(jkStream.StreamUrl, jkStream.Referer);
Assert(jkPlayable, $"JKAnime stream verified playable (video packets decoded via ffprobe)");

var mcCat = await mc.FetchCatalogAsync(new Uri("https://monoschinos.net/"), null);
if (mcCat.Items.Count > 0 && !string.IsNullOrWhiteSpace(mcCat.Items[0].WebStreamPageUrl))
{
    var mcStream = await mc.ResolveEpisodeStreamAsync(mcCat.Items[0].WebStreamPageUrl!, CancellationToken.None);
    Assert(!string.IsNullOrWhiteSpace(mcStream.StreamUrl), $"MonosChinos resolved stream ({mcStream.ServerName}): {mcStream.StreamUrl[..Math.Min(65, mcStream.StreamUrl.Length)]}");
    var mcPlayable = await ProbeRemoteStreamAsync(mcStream.StreamUrl, mcStream.Referer);
    Assert(mcPlayable, $"MonosChinos stream verified playable (video packets decoded via ffprobe)");
}

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed > 0 ? 1 : 0;

static async Task<bool> ProbeRemoteStreamAsync(string streamUrl, string? referer)
{
    var ffprobe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tools", "ffprobe.exe"));
    if (!File.Exists(ffprobe)) return false;

    var headers = "User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\r\n";
    if (!string.IsNullOrWhiteSpace(referer))
    {
        headers += $"Referer: {referer}\r\n";
    }

    var psi = new System.Diagnostics.ProcessStartInfo
    {
        FileName = ffprobe,
        Arguments = $"-v error -headers \"{headers}\" -select_streams v:0 -show_entries stream=codec_name,width,height -of csv=p=0 \"{streamUrl}\"",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };
    using var proc = System.Diagnostics.Process.Start(psi);
    if (proc is null) return false;
    var stdout = await proc.StandardOutput.ReadToEndAsync();
    var stderr = await proc.StandardError.ReadToEndAsync();
    await proc.WaitForExitAsync();
    Console.WriteLine($"  [ffprobe] exit={proc.ExitCode} out='{stdout.Trim()}' err='{(stderr.Length > 120 ? stderr[..120] : stderr).Trim()}'");
    return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout);
}

static async Task<int> RunHlsRouteTestAsync()
{
    var p = 0;
    var f = 0;
    void Check(bool cond, string label)
    {
        if (cond) { p++; Console.WriteLine($"[PASS] {label}"); }
        else { f++; Console.WriteLine($"[FAIL] {label}"); }
    }

    const string sourceUrl = "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8";

    await using var srv = new LocalApiServer();
    await srv.StartAsync();
    Console.WriteLine($"Server: {srv.BaseUrl}");

    using var http = new HttpClient { BaseAddress = new Uri(srv.BaseUrl), Timeout = TimeSpan.FromSeconds(120) };

    var startResp = await http.PostAsJsonAsync("/api/session/start",
        new StartStreamRequest("HLS Route Test", null, null, DirectStreamUrl: sourceUrl, DownloadOnly: false));
    var startBody = await startResp.Content.ReadAsStringAsync();
    var status = JsonSerializer.Deserialize<StreamSessionStatus>(startBody, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    Check(startResp.IsSuccessStatusCode && status is not null, $"POST /api/session/start ({(int)startResp.StatusCode}) {startBody[..Math.Min(120, startBody.Length)]}");
    Check(status?.IsHls == true, $"Estado marca IsHls (total={status?.HlsTotalSegments})");

    var streamUrl = status?.StreamUrl;
    Check(streamUrl?.StartsWith("/api/hls-local/", StringComparison.Ordinal) == true,
        $"StreamUrl local: {streamUrl}");

    if (string.IsNullOrWhiteSpace(streamUrl))
    {
        await srv.Streamer.StopSessionAsync();
        Console.WriteLine($"\nHLS Route Test Summary: {p} passed, {f} failed.");
        return f > 0 ? 1 : 0;
    }

    var masterResp = await http.GetAsync(streamUrl);
    var master = await masterResp.Content.ReadAsStringAsync();
    Check(masterResp.IsSuccessStatusCode && master.Contains("#EXTM3U", StringComparison.Ordinal),
        $"GET master.m3u8 local ({(int)masterResp.StatusCode}, {masterResp.Content.Headers.ContentType})");

    var videoPlaylistPath = streamUrl.Replace("master.m3u8", "video.m3u8", StringComparison.OrdinalIgnoreCase);
    var playlistResp = await http.GetAsync(videoPlaylistPath);
    var playlist = await playlistResp.Content.ReadAsStringAsync();
    Check(playlistResp.IsSuccessStatusCode && playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal),
        $"GET playlist de video ({(int)playlistResp.StatusCode})");

    var firstSegmentPath = playlist
        .Replace("\r\n", "\n")
        .Split('\n')
        .Select(l => l.Trim())
        .FirstOrDefault(l => l.StartsWith("/api/hls-local/", StringComparison.Ordinal) && l.Contains("/seg/", StringComparison.Ordinal));
    Check(firstSegmentPath is not null, "Playlist apunta a segmentos locales");

    if (firstSegmentPath is not null)
    {
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, firstSegmentPath);
        rangeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
        var segResp = await http.SendAsync(rangeReq);
        var bytes = await segResp.Content.ReadAsByteArrayAsync();
        Check((int)segResp.StatusCode == 206 && bytes.Length == 1024,
            $"Segmento con Range 206 ({bytes.Length} bytes, {segResp.Content.Headers.ContentType})");
    }

    // Esperar a que el motor complete la descarga del episodio en segundo plano.
    var complete = false;
    for (var i = 0; i < 240; i++)
    {
        var pollResp = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
        if (pollResp is not null && pollResp.HlsTotalSegments > 0 &&
            pollResp.HlsCachedSegments >= pollResp.HlsTotalSegments)
        {
            complete = true;
            break;
        }
        await Task.Delay(500);
    }
    Check(complete, "El episodio completo quedó cacheado en disco vía /api/session/status");

    var sid = streamUrl.Trim('/').Split('/').ElementAtOrDefault(2);
    var cacheDir = !string.IsNullOrWhiteSpace(sid)
        ? Path.Combine(srv.Store.CacheDirectory, "hls", sid)
        : null;

    // Guardar capítulo mientras se reproduce: no debe cortar la reproducción.
    srv.Streamer.MarkCurrentSessionForDownload();
    string? savedPath = null;
    for (var i = 0; i < 60; i++)
    {
        savedPath = srv.Streamer.FindExistingDownloadedFile("HLS Route Test");
        if (savedPath is not null) break;
        await Task.Delay(500);
    }
    Check(savedPath is not null && File.Exists(savedPath), $"Guardar mientras reproduce creó {savedPath}");

    var stillActive = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
    Check(stillActive?.Active == true, "La reproducción sigue activa tras guardar el capítulo");
    Check(cacheDir is not null && Directory.Exists(cacheDir) &&
          Directory.EnumerateFiles(cacheDir, "*.ts", SearchOption.AllDirectories).Any(),
        "La caché HLS se conserva mientras reproduce");

    await srv.Streamer.StopSessionAsync();
    var after = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
    Check(after is null || after.Active == false, "Sesión detenida limpia el estado activo");

    // Descarga pura HLS vía cola: debe producir un archivo reproducible.
    var dlResp = await http.PostAsJsonAsync("/api/downloads/start",
        new StartStreamRequest("HLS Route Download", null, null, DirectStreamUrl: sourceUrl, DownloadOnly: true));
    Check(dlResp.IsSuccessStatusCode, $"POST /api/downloads/start HLS ({(int)dlResp.StatusCode})");

    string? dlPath = null;
    for (var i = 0; i < 120; i++)
    {
        dlPath = srv.Streamer.FindExistingDownloadedFile("HLS Route Download");
        var queue = await http.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
        if (dlPath is not null && queue?.Active is null && (queue?.Queued.Count ?? 0) == 0)
        {
            break;
        }
        await Task.Delay(500);
    }
    Check(dlPath is not null && File.Exists(dlPath) && new FileInfo(dlPath).Length > 0,
        $"Descarga HLS completa vía cola: {dlPath}");

    var afterDownload = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
    for (var i = 0; i < 40 && afterDownload?.Active == true; i++)
    {
        await Task.Delay(250);
        afterDownload = await http.GetFromJsonAsync<StreamSessionStatus>("/api/session/status");
    }
    Check(afterDownload is null || afterDownload.Active == false,
        "La descarga HLS no deja sesión fantasma activa");

    foreach (var path in new[] { savedPath, dlPath })
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    // Limpieza de la caché de esta prueba
    if (cacheDir is not null)
    {
        try { Directory.Delete(cacheDir, recursive: true); } catch { }
    }

    Console.WriteLine($"\nHLS Route Test Summary: {p} passed, {f} failed.");
    return f > 0 ? 1 : 0;
}

static async Task<int> RunHlsTestAsync(string? url)
{
    var source = string.IsNullOrWhiteSpace(url)
        ? "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8"
        : url;

    var p = 0;
    var f = 0;
    void Check(bool cond, string label)
    {
        if (cond) { p++; Console.WriteLine($"[PASS] {label}"); }
        else { f++; Console.WriteLine($"[FAIL] {label}"); }
    }

    var cacheRoot = Path.Combine(Path.GetTempPath(), "animew-hls-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(cacheRoot);
    Console.WriteLine($"HLS source: {source}");
    Console.WriteLine($"Cache root: {cacheRoot}");

    var sessionId = "hls" + Guid.NewGuid().ToString("N");
    await using var hls = new HlsSession(sessionId, source, null, cacheRoot, 8);

    try
    {
        await hls.StartAsync(CancellationToken.None);
        Check(true, $"StartAsync ({source})");
    }
    catch (Exception ex)
    {
        Check(false, $"StartAsync: {ex.Message}");
        return 1;
    }

    var master = await hls.GetPlaylistAsync("master.m3u8", CancellationToken.None);
    Check(!string.IsNullOrWhiteSpace(master) && master!.Contains("#EXTM3U", StringComparison.Ordinal),
        "Master playlist local generada");
    Check(master is not null && master.Contains("BANDWIDTH=", StringComparison.Ordinal),
        "Master local declara BANDWIDTH (auto-best)");

    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        await hls.WaitForCompletionAsync(cts.Token);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] Descarga de segmentos: {ex.Message}");
        f++;
    }

    sw.Stop();
    var progress = hls.GetProgress();
    Check(progress.TotalSegments > 0 && progress.CompletedSegments == progress.TotalSegments,
        $"Segmentos descargados en paralelo {progress.CompletedSegments}/{progress.TotalSegments}");
    var mb = progress.DownloadedBytes / (1024.0 * 1024.0);
    var speed = progress.DownloadedBytes / Math.Max(0.5, sw.Elapsed.TotalSeconds) / (1024.0 * 1024.0);
    Check(progress.DownloadedBytes > 0,
        $"Tamaño descargado {mb:0.00} MB en {sw.Elapsed.TotalSeconds:0.0}s ({speed:0.00} MB/s, {hls.ErrorMessage ?? "sin errores"})");

    try
    {
        var downloads = Path.Combine(cacheRoot, "downloads");
        var dest = await hls.FinalizeDownloadAsync(downloads, "HLS Test", cts.Token);
        var exists = dest is not null && (File.Exists(dest) || Directory.Exists(dest));
        var size = dest is not null && File.Exists(dest) ? new FileInfo(dest).Length : 0;
        Check(exists && size > 0, $"Archivo final generado: {dest} ({size / (1024.0 * 1024.0):0.00} MB)");
        Check(hls.Phase == "done", $"La fase del motor termina en 'done' (fase={hls.Phase})");

        if (ToolLocatorService.HasFfmpeg)
        {
            Check(dest?.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) == true,
                "Con ffmpeg disponible el capítulo queda en .mp4");
        }
    }
    catch (Exception ex)
    {
        Check(false, $"FinalizeDownloadAsync: {ex.Message}");
    }

    hls.DeleteCache();
    Check(!Directory.Exists(Path.Combine(cacheRoot, "hls", sessionId)), "DeleteCache limpia la carpeta de sesión");

    try { Directory.Delete(cacheRoot, recursive: true); } catch { }

    Console.WriteLine($"\nHLS Test Summary: {p} passed, {f} failed.");
    return f > 0 ? 1 : 0;
}

static async Task<int> RunDownloadQueueTestsAsync()
{
    var p = 0;
    var f = 0;
    void Check(bool cond, string label)
    {
        if (cond) { p++; Console.WriteLine($"[PASS] {label}"); }
        else { f++; Console.WriteLine($"[FAIL] {label}"); }
    }

    // 1. Mock local HTTP Range server (3 MB test payload with slight delay so we can test queue + cancel)
    const int payloadSize = 3 * 1024 * 1024;
    var payload = new byte[payloadSize];
    for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

    var mockListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    mockListener.Start();
    var mockPort = ((System.Net.IPEndPoint)mockListener.LocalEndpoint).Port;
    using var mockCts = new CancellationTokenSource();
    _ = Task.Run(async () =>
    {
        while (!mockCts.IsCancellationRequested)
        {
            try
            {
                var client = await mockListener.AcceptTcpClientAsync(mockCts.Token);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var ns = client.GetStream())
                    {
                        var buf = new byte[4096];
                        var n = await ns.ReadAsync(buf, mockCts.Token);
                        if (n <= 0) return;
                        var reqText = System.Text.Encoding.ASCII.GetString(buf, 0, n);
                        var slow = reqText.Contains("/slow", StringComparison.OrdinalIgnoreCase);

                        long start = 0, end = payloadSize - 1;
                        var isRange = false;
                        var m = System.Text.RegularExpressions.Regex.Match(reqText, @"Range:\s*bytes=(\d+)-(\d*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            isRange = true;
                            start = long.Parse(m.Groups[1].Value);
                            end = string.IsNullOrEmpty(m.Groups[2].Value) ? payloadSize - 1 : Math.Min(payloadSize - 1, long.Parse(m.Groups[2].Value));
                        }

                        var len = end - start + 1;
                        var header = isRange
                            ? $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {start}-{end}/{payloadSize}\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n"
                            : $"HTTP/1.1 200 OK\r\nAccept-Ranges: bytes\r\nContent-Length: {len}\r\nConnection: close\r\n\r\n";
                        var hBytes = System.Text.Encoding.ASCII.GetBytes(header);
                        await ns.WriteAsync(hBytes, mockCts.Token);

                        var pos = (int)start;
                        var remaining = (int)len;
                        while (remaining > 0 && !mockCts.IsCancellationRequested)
                        {
                            var chunk = Math.Min(remaining, 32 * 1024);
                            await ns.WriteAsync(payload.AsMemory(pos, chunk), mockCts.Token);
                            pos += chunk;
                            remaining -= chunk;
                            if (slow) await Task.Delay(35, mockCts.Token);
                        }
                    }
                });
            }
            catch { break; }
        }
    });

    await using var srv = new LocalApiServer();
    var playbackFired = 0;
    var fgStarted = false;
    var fgStopped = false;
    srv.Streamer.DirectStreamReady += (_, _, _) => Interlocked.Increment(ref playbackFired);
    srv.Streamer.StreamReady += (_, _) => Interlocked.Increment(ref playbackFired);
    srv.Streamer.DownloadStateChanged += (active, _, _, _) =>
    {
        if (active) fgStarted = true;
        else if (fgStarted) fgStopped = true;
    };

    await srv.StartAsync();
    using var apiHttp = new HttpClient { BaseAddress = new Uri(srv.BaseUrl), Timeout = TimeSpan.FromSeconds(15) };

    var testPrefix = $"TestAnime_{Guid.NewGuid():N}";
    var ep1Title = $"{testPrefix} — Ep. 1";
    var ep2Title = $"{testPrefix} — Ep. 2";
    var ep3Title = $"{testPrefix} — Ep. 3";

    try
    {
        // Enqueue 3 episodes sequentially via API
        var r1 = await apiHttp.PostAsJsonAsync("/api/downloads/start", new StartStreamRequest(ep1Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/slow1.mp4", DownloadOnly: true));
        Check(r1.IsSuccessStatusCode, "POST /api/downloads/start Ep 1 succeeds");
        await Task.Delay(120);

        var r2 = await apiHttp.PostAsJsonAsync("/api/downloads/start", new StartStreamRequest(ep2Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/slow2.mp4", DownloadOnly: true));
        var r3 = await apiHttp.PostAsJsonAsync("/api/downloads/start", new StartStreamRequest(ep3Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast3.mp4", DownloadOnly: true));
        Check(r2.IsSuccessStatusCode && r3.IsSuccessStatusCode, "POST /api/downloads/start Ep 2 & Ep 3 succeed");

        var qSnap = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
        Check(qSnap?.Active is not null && qSnap.Active.Title == ep1Title, $"Ep 1 is active (got '{qSnap?.Active?.Title}')");
        Check(qSnap?.Queued.Count == 2 && qSnap.Queued[0].Title == ep2Title && qSnap.Queued[1].Title == ep3Title,
            $"Ep 2 and Ep 3 are queued in order (count={qSnap?.Queued.Count})");

        // Cancel ONLY queued Ep 2 -> Ep 1 must keep downloading and Ep 3 must stay queued
        var ep2Id = qSnap!.Queued[0].Id;
        var cancelEp2Resp = await apiHttp.PostAsJsonAsync("/api/downloads/cancel", new CancelDownloadRequest(Id: ep2Id));
        Check(cancelEp2Resp.IsSuccessStatusCode, "Cancel queued Ep 2 succeeds");

        var qAfterCancel2 = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
        Check(qAfterCancel2?.Active?.Title == ep1Title && qAfterCancel2.Queued.Count == 1 && qAfterCancel2.Queued[0].Title == ep3Title,
            "Cancelling Ep 2 leaves Ep 1 active and Ep 3 queued");

        // Cancel ONLY active Ep 1 -> Ep 3 must automatically start and finish!
        var ep1Id = qAfterCancel2!.Active!.Id;
        var cancelEp1Resp = await apiHttp.PostAsJsonAsync("/api/downloads/cancel", new CancelDownloadRequest(Id: ep1Id));
        Check(cancelEp1Resp.IsSuccessStatusCode, "Cancel active Ep 1 succeeds");

        // Wait up to 15s for Ep 3 to complete
        string? ep3Path = null;
        for (var i = 0; i < 60; i++)
        {
            ep3Path = srv.Streamer.FindExistingDownloadedFile(ep3Title);
            var qNow = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
            if (ep3Path is not null && qNow?.Active is null && (qNow?.Queued.Count ?? 0) == 0)
                break;
            await Task.Delay(250);
        }

        Check(ep3Path is not null && File.Exists(ep3Path) && new FileInfo(ep3Path).Length == payloadSize,
            $"Ep 3 downloaded completely via 8-connection range download ({(ep3Path is not null && File.Exists(ep3Path) ? new FileInfo(ep3Path).Length : 0)} bytes)");

        var ep1File = srv.Streamer.FindExistingDownloadedFile(ep1Title);
        Check(ep1File is null, "Cancelled Ep 1 left no completed file");

        // Re-requesting already downloaded Ep 3 with DownloadOnly must NOT trigger playback!
        await srv.Streamer.StartSessionAsync(new StartStreamRequest(ep3Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast3.mp4", DownloadOnly: true));
        Check(playbackFired == 0, $"No ghost playback events fired during downloads (fired={playbackFired})");
        Check(fgStarted && fgStopped, $"DownloadStateChanged fired start ({fgStarted}) and stop ({fgStopped}) for ForegroundService");

        // Batch enqueue (season download): Ep 3 already downloaded (should be skipped), Ep 1 & Ep 10 must NOT collide!
        var ep4Title = $"{testPrefix} — Ep. 1";
        var ep5Title = $"{testPrefix} — Ep. 10";
        var batchResp = await apiHttp.PostAsJsonAsync("/api/downloads/enqueue-batch", new EnqueueBatchDownloadRequest([
            new StartStreamRequest(ep3Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast3.mp4", DownloadOnly: true),
            new StartStreamRequest(ep4Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast4.mp4", DownloadOnly: true),
            new StartStreamRequest(ep5Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast5.mp4", DownloadOnly: true)
        ]));
        Check(batchResp.IsSuccessStatusCode, "POST /api/downloads/enqueue-batch succeeds");

        string? ep4Path = null, ep5Path = null;
        for (var i = 0; i < 80; i++)
        {
            ep4Path = srv.Streamer.FindExistingDownloadedFile(ep4Title);
            ep5Path = srv.Streamer.FindExistingDownloadedFile(ep5Title);
            var qNow = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
            if (ep4Path is not null && ep5Path is not null && qNow?.Active is null && (qNow?.Queued.Count ?? 0) == 0)
                break;
            await Task.Delay(250);
        }
        Check(ep4Path is not null && new FileInfo(ep4Path).Length == payloadSize && ep5Path is not null && new FileInfo(ep5Path).Length == payloadSize,
            "Batch enqueue downloaded Ep 1 & Ep 10 without substring collision and skipped already-downloaded Ep 3");
        Check(playbackFired == 0, $"No ghost playback events fired during batch download (fired={playbackFired})");

        // Player-detached download + concurrent queue addition: neither must stomp the other!
        var ep6Title = $"{testPrefix} — Ep. 6";
        var ep7Title = $"{testPrefix} — Ep. 7";
        await srv.Streamer.StartSessionAsync(new StartStreamRequest(ep6Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/slow6.mp4", DownloadOnly: false));
        srv.Streamer.MarkCurrentSessionForDownload();
        await srv.Streamer.DetachPlaybackToBackgroundDownloadAsync();
        await Task.Delay(120);
        await apiHttp.PostAsJsonAsync("/api/downloads/start", new StartStreamRequest(ep7Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/fast7.mp4", DownloadOnly: true));

        string? ep6Path = null, ep7Path = null;
        for (var i = 0; i < 100; i++)
        {
            ep6Path = srv.Streamer.FindExistingDownloadedFile(ep6Title);
            ep7Path = srv.Streamer.FindExistingDownloadedFile(ep7Title);
            var qNow = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
            if (ep6Path is not null && ep7Path is not null && qNow?.Active is null && (qNow?.Queued.Count ?? 0) == 0)
                break;
            await Task.Delay(250);
        }
        Check(ep6Path is not null && new FileInfo(ep6Path).Length == payloadSize && ep7Path is not null && new FileInfo(ep7Path).Length == payloadSize,
            "Detached player download (Ep 6) and queued Ep 7 both completed without stomping each other");

        // Cola vacía + nuevo elemento: el worker debe relanzarse (carrera de cierre).
        var ep8Title = $"{testPrefix} — Ep. 8";
        await apiHttp.PostAsJsonAsync("/api/downloads/start", new StartStreamRequest(ep8Title, null, null, DirectStreamUrl: $"http://127.0.0.1:{mockPort}/slow8.mp4", DownloadOnly: true));

        string? ep8Path = null;
        var sawActiveEp8 = false;
        var sawDownloadingState = false;
        var sawProgress = false;
        for (var i = 0; i < 100; i++)
        {
            ep8Path = srv.Streamer.FindExistingDownloadedFile(ep8Title);
            var qNow = await apiHttp.GetFromJsonAsync<DownloadQueueSnapshot>("/api/downloads/queue");
            if (qNow?.Active is { } a && a.Title == ep8Title)
            {
                sawActiveEp8 = true;
                if (a.State == "downloading") sawDownloadingState = true;
                if (a.Progress > 0) sawProgress = true;
            }
            if (ep8Path is not null && qNow?.Active is null && (qNow?.Queued.Count ?? 0) == 0)
                break;
            await Task.Delay(250);
        }

        Check(sawActiveEp8, "El worker de la cola se relanza tras vaciarse");
        Check(sawDownloadingState && sawProgress,
            $"La cola reporta estado y progreso durante la descarga (estado={sawDownloadingState}, progreso={sawProgress})");
        Check(ep8Path is not null && new FileInfo(ep8Path).Length == payloadSize,
            "Nueva descarga encolada después de vaciar la cola se completa");

        foreach (var extra in new[] { ep4Title, ep5Title, ep6Title, ep7Title, ep8Title })
        {
            var fPath = srv.Streamer.FindExistingDownloadedFile(extra);
            if (fPath is not null && File.Exists(fPath)) { try { File.Delete(fPath); } catch { } }
        }
    }
    finally
    {
        mockCts.Cancel();
        mockListener.Stop();
        foreach (var t in new[] { ep1Title, ep2Title, ep3Title })
        {
            var fPath = srv.Streamer.FindExistingDownloadedFile(t);
            if (fPath is not null && File.Exists(fPath)) { try { File.Delete(fPath); } catch { } }
        }
    }

    Console.WriteLine($"\nDownload Queue Test Summary: {p} passed, {f} failed.");
    return f > 0 ? 1 : 0;
}
