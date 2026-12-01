using System.Net.Http.Json;
using System.Text.Json;
using AnimeW.Models;
using AnimeW.Server;
using AnimeW.Services;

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
Assert(downloads.TryGetProperty("items", out _), "GET /api/downloads returns items");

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

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed > 0 ? 1 : 0;
