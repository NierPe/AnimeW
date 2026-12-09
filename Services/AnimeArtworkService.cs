using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class AnimeArtworkService
{
    private const string AniListEndpoint = "https://graphql.anilist.co";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly string _cacheFilePath;
    private readonly string _scheduleCacheFilePath;
    private readonly ConcurrentDictionary<string, AnimeArtworkInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private List<ScheduleEntry>? _scheduleCache;
    private DateTimeOffset _scheduleCachedAt = DateTimeOffset.MinValue;

    public sealed record ScheduleEntry(
        string Title,
        int Episode,
        long AiringAtUnix,
        string? CoverUrl,
        string? BannerUrl,
        int? AverageScore,
        List<string> Genres);

    public AnimeArtworkService(SourceStoreService store, HttpClient http)
    {
        _http = http;
        _cacheFilePath = Path.Combine(store.DataDirectory, "artwork-cache.json");
        _scheduleCacheFilePath = Path.Combine(store.DataDirectory, "schedule-cache.json");
        LoadCacheFromDisk();
    }

    public void ApplyCachedArtwork(List<CatalogItem> items)
    {
        if (items.Count == 0) return;
        foreach (var item in items)
        {
            var clean = !string.IsNullOrWhiteSpace(item.AnimeTitle)
                ? item.AnimeTitle
                : ExtractCleanAnimeTitle(item.Title);
            item.AnimeTitle = clean;
            if (string.IsNullOrWhiteSpace(item.ReleaseGroup))
                item.ReleaseGroup = ExtractReleaseGroup(item.Title);
            if (string.IsNullOrWhiteSpace(item.EpisodeTag))
                item.EpisodeTag = ExtractEpisodeTag(item.Title);

            if (!string.IsNullOrWhiteSpace(clean) &&
                _cache.TryGetValue(clean, out var art) &&
                !string.IsNullOrWhiteSpace(art.CoverUrl))
            {
                ApplyArtworkToItem(item, art);
            }
        }
    }

    public async Task EnrichCatalogItemsAsync(List<CatalogItem> items, CancellationToken ct = default, bool onlyMissingCovers = false)
    {
        if (items.Count == 0) return;

        // 1. Paso rápido en memoria (0ms): aplicar carátulas ya conocidas instantáneamente
        ApplyCachedArtwork(items);

        var uniqueKeys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            if (onlyMissingCovers && !string.IsNullOrWhiteSpace(item.CoverImageUrl))
                continue;

            var clean = item.AnimeTitle;
            if (!string.IsNullOrWhiteSpace(clean) &&
                (!_cache.TryGetValue(clean, out var cached) || string.IsNullOrWhiteSpace(cached.CoverUrl)) &&
                seen.Add(clean))
            {
                uniqueKeys.Add(clean);
            }
        }

        if (uniqueKeys.Count > 0)
        {
            using var enrichCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            enrichCts.CancelAfter(TimeSpan.FromMilliseconds(onlyMissingCovers ? 1500 : 3200));
            try
            {
                await Task.WhenAll(uniqueKeys.Take(48).Chunk(12).Select(chunk => FetchAniListBatchAsync(chunk, enrichCts.Token)));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }

            if (!onlyMissingCovers)
            {
                // Solo usar Jikan en enriquecimiento completo en segundo plano para títulos sin imagen
                var itemsWithoutCover = items
                    .Where(i => string.IsNullOrWhiteSpace(i.CoverImageUrl) && !string.IsNullOrWhiteSpace(i.AnimeTitle))
                    .Select(i => i.AnimeTitle)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(k => !_cache.TryGetValue(k, out var a) || string.IsNullOrWhiteSpace(a.CoverUrl))
                    .Take(12)
                    .ToList();
                if (itemsWithoutCover.Count > 0 && !ct.IsCancellationRequested)
                {
                    await FetchJikanFallbackBatchAsync(itemsWithoutCover, ct);
                }

                // Buscar banners horizontales en Kitsu cuando AniList no tenga bannerImage
                var itemsWithoutBanner = items
                    .Where(i => !string.IsNullOrWhiteSpace(i.AnimeTitle))
                    .Select(i => i.AnimeTitle!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(k => _cache.TryGetValue(k, out var a) &&
                                (string.IsNullOrWhiteSpace(a.BannerUrl) ||
                                 string.Equals(a.BannerUrl, a.CoverUrl, StringComparison.OrdinalIgnoreCase) ||
                                 a.BannerUrl.Contains("wallhaven.cc", StringComparison.OrdinalIgnoreCase)))
                    .Take(10)
                    .ToList();
                if (itemsWithoutBanner.Count > 0 && !ct.IsCancellationRequested)
                {
                    await FetchKitsuBannersBatchAsync(itemsWithoutBanner, ct);
                }
            }

            _ = SaveCacheToDiskAsync();

            // Reaplicar tras la descarga de los nuevos metadatos
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.AnimeTitle) &&
                    _cache.TryGetValue(item.AnimeTitle, out var art) &&
                    !string.IsNullOrWhiteSpace(art.CoverUrl))
                {
                    ApplyArtworkToItem(item, art);
                }
            }
        }
    }

    private static void ApplyArtworkToItem(CatalogItem item, AnimeArtworkInfo art)
    {
        if (!string.IsNullOrWhiteSpace(art.DisplayTitle))
        {
            item.AnimeTitle = art.DisplayTitle;
        }
        item.CoverImageUrl = art.CoverUrl ?? item.CoverImageUrl;
        var cleanBanner = !string.IsNullOrWhiteSpace(art.HeroBannerUrl)
            ? art.HeroBannerUrl
            : (!string.IsNullOrWhiteSpace(art.BannerUrl) &&
               !art.BannerUrl.Contains("wallhaven.cc", StringComparison.OrdinalIgnoreCase)
                ? art.BannerUrl
                : null);
        item.BannerImageUrl = cleanBanner ?? art.CoverUrl ?? item.CoverImageUrl;
        item.AverageScore = art.AverageScore;
        item.Genres = art.Genres;
        item.Synopsis = art.Synopsis;
        item.Year = art.Year;
        item.TotalEpisodes = art.TotalEpisodes;
        if (!string.IsNullOrWhiteSpace(art.AccentColor))
        {
            item.AccentColor = art.AccentColor;
        }
    }

    public async Task<List<AnimeArtworkInfo>> SuggestAnimeAsync(string rawQuery, CancellationToken ct = default)
    {
        var clean = rawQuery.Trim();
        clean = TrailingLightKeywordsRegex().Replace(clean, "").Trim();
        if (clean.Length < 2) return [];

        // 1. Búsqueda instantánea en caché de memoria (0 ms)
        var memMatches = _cache.Values
            .Where(a => !string.IsNullOrWhiteSpace(a.DisplayTitle) &&
                        (a.DisplayTitle.Contains(clean, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrWhiteSpace(a.SearchKey) && a.SearchKey.Contains(clean, StringComparison.OrdinalIgnoreCase))))
            .DistinctBy(a => a.DisplayTitle)
            .Take(6)
            .ToList();

        if (memMatches.Count >= 4)
        {
            return memMatches;
        }

        const string gql = """
            query ($s: String) {
              Page(page: 1, perPage: 6) {
                media(search: $s, type: ANIME, sort: [SEARCH_MATCH, POPULARITY_DESC]) {
                  title { romaji english }
                  seasonYear
                  averageScore
                  episodes
                  genres
                  description(asHtml: false)
                  bannerImage
                  coverImage { extraLarge large color }
                }
              }
            }
            """;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4.5));

            var payload = JsonSerializer.Serialize(new
            {
                query = gql,
                variables = new { s = clean }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, AniListEndpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return [];

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("Page", out var pageEl) ||
                !pageEl.TryGetProperty("media", out var mediaArr))
            {
                return [];
            }

            var list = new List<AnimeArtworkInfo>();
            foreach (var m in mediaArr.EnumerateArray())
            {
                var info = ParseMediaNode(string.Empty, m);
                if (info is not null && !string.IsNullOrWhiteSpace(info.CoverUrl))
                {
                    _cache[info.DisplayTitle] = info;
                    list.Add(info);
                }
            }

            return list;
        }
        catch
        {
            return [];
        }
    }

    private async Task FetchAniListBatchAsync(string[] titles, CancellationToken ct)
    {
        if (titles.Length == 0) return;

        var sb = new StringBuilder("query (");
        var vars = new Dictionary<string, object>();

        for (var i = 0; i < titles.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"$s{i}: String");
            vars[$"s{i}"] = titles[i];
        }

        sb.Append(") {");
        for (var i = 0; i < titles.Length; i++)
        {
            sb.Append($$"""
                 q{{i}}: Page(page: 1, perPage: 1) {
                   media(search: $s{{i}}, type: ANIME, sort: [SEARCH_MATCH, POPULARITY_DESC]) {
                     title { romaji english }
                     seasonYear
                     averageScore
                     episodes
                     genres
                     description(asHtml: false)
                     bannerImage
                     coverImage { extraLarge large color }
                   }
                 }
                """);
        }
        sb.Append('}');

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4.5));

            var payload = JsonSerializer.Serialize(new
            {
                query = sb.ToString(),
                variables = vars
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, AniListEndpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };

            using var resp = await _http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return;

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

            if (!doc.RootElement.TryGetProperty("data", out var dataEl)) return;

            for (var i = 0; i < titles.Length; i++)
            {
                var key = titles[i];
                if (dataEl.TryGetProperty($"q{i}", out var pageEl) &&
                    pageEl.ValueKind == JsonValueKind.Object &&
                    pageEl.TryGetProperty("media", out var mediaArr) &&
                    mediaArr.ValueKind == JsonValueKind.Array &&
                    mediaArr.GetArrayLength() > 0)
                {
                    var parsed = ParseMediaNode(key, mediaArr[0]);
                    if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.CoverUrl))
                    {
                        if (_cache.TryGetValue(key, out var prev) && !string.IsNullOrWhiteSpace(prev.HeroBannerUrl))
                        {
                            parsed.HeroBannerUrl = prev.HeroBannerUrl;
                        }
                        _cache[key] = parsed;
                        continue;
                    }
                }
            }
        }
        catch
        {
        }
    }

    private static AnimeArtworkInfo? ParseMediaNode(string searchKey, JsonElement m)
    {
        string? english = null;
        string? romaji = null;
        if (m.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.Object)
        {
            if (tEl.TryGetProperty("english", out var en) && en.ValueKind == JsonValueKind.String)
                english = en.GetString();
            if (tEl.TryGetProperty("romaji", out var ro) && ro.ValueKind == JsonValueKind.String)
                romaji = ro.GetString();
        }

        var display = !string.IsNullOrWhiteSpace(romaji) ? romaji! : (english ?? searchKey);

        string? banner = null;
        if (m.TryGetProperty("bannerImage", out var bEl) && bEl.ValueKind == JsonValueKind.String)
        {
            banner = bEl.GetString();
        }

        string? cover = null;
        string color = "#6366F1";
        if (m.TryGetProperty("coverImage", out var cEl) && cEl.ValueKind == JsonValueKind.Object)
        {
            if (cEl.TryGetProperty("extraLarge", out var xl) && xl.ValueKind == JsonValueKind.String)
                cover = xl.GetString();
            if (string.IsNullOrWhiteSpace(cover) && cEl.TryGetProperty("large", out var lg) && lg.ValueKind == JsonValueKind.String)
                cover = lg.GetString();
            if (cEl.TryGetProperty("color", out var col) && col.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(col.GetString()))
                color = col.GetString()!;
        }

        int? year = null;
        if (m.TryGetProperty("seasonYear", out var yEl) && yEl.ValueKind == JsonValueKind.Number && yEl.TryGetInt32(out var yr))
        {
            year = yr;
        }

        int? score = null;
        if (m.TryGetProperty("averageScore", out var scEl) && scEl.ValueKind == JsonValueKind.Number && scEl.TryGetInt32(out var sc))
        {
            score = sc;
        }

        int? totalEps = null;
        if (m.TryGetProperty("episodes", out var epEl) && epEl.ValueKind == JsonValueKind.Number && epEl.TryGetInt32(out var eps))
        {
            totalEps = eps;
        }

        var genres = new List<string>();
        if (m.TryGetProperty("genres", out var gEl) && gEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in gEl.EnumerateArray().Take(4))
            {
                if (g.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(g.GetString()))
                {
                    genres.Add(g.GetString()!);
                }
            }
        }

        string? synopsis = null;
        if (m.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String)
        {
            var rawDesc = dEl.GetString();
            if (!string.IsNullOrWhiteSpace(rawDesc))
            {
                synopsis = HtmlTagStripRegex().Replace(rawDesc, " ");
                synopsis = MultiSpaceRegex().Replace(synopsis, " ").Trim();
            }
        }

        return new AnimeArtworkInfo
        {
            SearchKey = string.IsNullOrWhiteSpace(searchKey) ? display : searchKey,
            DisplayTitle = display,
            CoverUrl = cover,
            BannerUrl = banner,
            AccentColor = color,
            Year = year,
            AverageScore = score,
            TotalEpisodes = totalEps,
            Genres = genres,
            Synopsis = synopsis
        };
    }

    public static string ExtractCleanAnimeTitle(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;

        var s = FileExtensionRegex().Replace(rawTitle, "");
        s = BracketBlockRegex().Replace(s, " ");
        s = DotOrUnderscoreRegex().Replace(s, " ");

        var cutMatch = EpisodeOrTechCutoffRegex().Match(s);
        if (cutMatch.Success && cutMatch.Index >= 2)
        {
            s = s[..cutMatch.Index];
        }

        s = TrailingHyphenNumberRegex().Replace(s, "");
        s = MultiSpaceRegex().Replace(s, " ").Trim(' ', '-', '~', ':', '|', '/');

        return s.Length >= 2 ? s : rawTitle.Trim();
    }

    public static string ExtractReleaseGroup(string rawTitle)
    {
        var m = LeadingGroupRegex().Match(rawTitle.Trim());
        if (m.Success) return m.Groups[1].Value.Trim();

        var scene = TrailingSceneGroupRegex().Match(FileExtensionRegex().Replace(rawTitle.Trim(), ""));
        if (scene.Success) return scene.Groups[1].Value.Trim();

        return string.Empty;
    }

    public static string? ExtractEpisodeTag(string rawTitle)
    {
        var se = SeasonEpisodeRegex().Match(rawTitle);
        if (se.Success)
        {
            var sNum = se.Groups[1].Value.PadLeft(2, '0');
            var eNum = se.Groups[2].Value.PadLeft(2, '0');
            return $"T{sNum} · E{eNum}";
        }

        var ep = StandaloneEpisodeRegex().Match(rawTitle);
        if (ep.Success)
        {
            return $"EP {ep.Groups[1].Value.PadLeft(2, '0')}";
        }

        if (BatchPackRegex().IsMatch(rawTitle))
        {
            return "PACK / TEMPORADA";
        }

        return null;
    }

    private void LoadCacheFromDisk()
    {
        if (!File.Exists(_cacheFilePath)) return;
        try
        {
            var json = File.ReadAllText(_cacheFilePath);
            var list = JsonSerializer.Deserialize<List<AnimeArtworkInfo>>(json, JsonOpts);
            if (list is null) return;
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.SearchKey) && !string.IsNullOrWhiteSpace(item.CoverUrl))
                {
                    _cache[item.SearchKey] = item;
                }
            }
        }
        catch
        {
        }
    }

    private async Task SaveCacheToDiskAsync()
    {
        await _saveLock.WaitAsync();
        try
        {
            var valid = _cache.Values.Where(v => !string.IsNullOrWhiteSpace(v.CoverUrl)).ToList();
            var tmp = _cacheFilePath + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, valid, JsonOpts);
                await fs.FlushAsync();
            }
            File.Move(tmp, _cacheFilePath, overwrite: true);
        }
        catch
        {
            try { File.Delete(_cacheFilePath + ".tmp"); } catch { }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    [GeneratedRegex(@"^\[([^\]]{1,28})\]")]
    private static partial Regex LeadingGroupRegex();

    [GeneratedRegex(@"-([A-Za-z0-9]{2,14})$")]
    private static partial Regex TrailingSceneGroupRegex();

    [GeneratedRegex(@"\bS(\d{1,2})E(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisodeRegex();

    [GeneratedRegex(@"(?:-\s*|\bEp\.?\s*|\bE)(\d{1,4})(?:v\d+)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex StandaloneEpisodeRegex();

    [GeneratedRegex(@"\b(?:batch|complete|temporada\s*completa|\d+\s*-\s*\d+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BatchPackRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagStripRegex();

    [GeneratedRegex(@"\.(?:mkv|mp4|webm|avi|m4v|mov|ts)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExtensionRegex();

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*\)|\{[^\}]*\}")]
    private static partial Regex BracketBlockRegex();

    [GeneratedRegex(@"[._]+")]
    private static partial Regex DotOrUnderscoreRegex();

    [GeneratedRegex(@"\b(?:S\d{1,2}(?:E\d{1,3})?|E\d{1,3}|Ep\.?\s*\d+|\d+(?:st|nd|rd|th)\s+Season|Season\s*\d+|Temporada\s*\d+|Part\s*\d+|Cour\s*\d+|2160p|1080p|720p|480p|4K|HEVC|x265|x264|AV1|10bit|WEBRip|WEB[\s\-]?DL|BDRip|BluRay|MULTI|Dual[\s\-]?Audio|Batch|Complete)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeOrTechCutoffRegex();

    [GeneratedRegex(@"\s+-\s+\d+(?:v\d+)?.*$")]
    private static partial Regex TrailingHyphenNumberRegex();

    [GeneratedRegex(@"\b(?:x265|hevc|h\.?265|av1|ligero|1080p|720p|4k)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingLightKeywordsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public async Task<List<ScheduleEntry>> GetWeeklyScheduleAsync(CancellationToken ct = default)
    {
        if (_scheduleCache is not null && _scheduleCache.Count > 0 && DateTimeOffset.UtcNow - _scheduleCachedAt < TimeSpan.FromMinutes(30))
        {
            return _scheduleCache;
        }

        List<ScheduleEntry>? list = null;
        try
        {
            list = await FetchAniListScheduleAsync(ct);
        }
        catch
        {
        }

        if (list is null || list.Count == 0)
        {
            try
            {
                list = await FetchJikanScheduleAsync(ct);
            }
            catch
            {
            }
        }

        if (list is not null && list.Count > 0)
        {
            _scheduleCache = list;
            _scheduleCachedAt = DateTimeOffset.UtcNow;
            try
            {
                var jsonOut = JsonSerializer.Serialize(list, JsonOpts);
                var tmp = _scheduleCacheFilePath + ".tmp";
                await File.WriteAllTextAsync(tmp, jsonOut, ct);
                File.Move(tmp, _scheduleCacheFilePath, overwrite: true);
            }
            catch
            {
            }
            return list;
        }

        if (File.Exists(_scheduleCacheFilePath))
        {
            try
            {
                var raw = await File.ReadAllTextAsync(_scheduleCacheFilePath, ct);
                var diskList = JsonSerializer.Deserialize<List<ScheduleEntry>>(raw, JsonOpts);
                if (diskList is not null && diskList.Count > 0)
                {
                    _scheduleCache = diskList;
                    _scheduleCachedAt = DateTimeOffset.UtcNow;
                    return diskList;
                }
            }
            catch
            {
            }
        }

        return _scheduleCache ?? [];
    }

    private async Task<List<ScheduleEntry>> FetchAniListScheduleAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var startDay = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var startUnix = startDay.ToUnixTimeSeconds();
        var endUnix = startDay.AddDays(7).ToUnixTimeSeconds();

        const string query = """
            query ($start: Int, $end: Int) {
              Page(page: 1, perPage: 50) {
                airingSchedules(airingAt_greater: $start, airingAt_lesser: $end, sort: TIME) {
                  episode
                  airingAt
                  media {
                    isAdult
                    averageScore
                    genres
                    title { romaji english }
                    coverImage { extraLarge large }
                    bannerImage
                  }
                }
              }
            }
            """;

        var payload = JsonSerializer.Serialize(new
        {
            query,
            variables = new { start = startUnix, end = endUnix }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, AniListEndpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        req.Headers.UserAgent.ParseAdd("AnimeW/1.4");

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        var list = new List<ScheduleEntry>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
            dataEl.TryGetProperty("Page", out var pageEl) &&
            pageEl.TryGetProperty("airingSchedules", out var arrEl) &&
            arrEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arrEl.EnumerateArray())
            {
                if (!item.TryGetProperty("media", out var mediaEl)) continue;
                if (mediaEl.TryGetProperty("isAdult", out var adultEl) && adultEl.ValueKind == JsonValueKind.True) continue;

                var ep = item.TryGetProperty("episode", out var epEl) ? epEl.GetInt32() : 1;
                var airingAt = item.TryGetProperty("airingAt", out var airEl) ? airEl.GetInt64() : 0;

                string title = "";
                if (mediaEl.TryGetProperty("title", out var tEl))
                {
                    title = (tEl.TryGetProperty("english", out var enEl) ? enEl.GetString() : null)
                            ?? (tEl.TryGetProperty("romaji", out var roEl) ? roEl.GetString() : null)
                            ?? "";
                }
                if (string.IsNullOrWhiteSpace(title)) continue;

                string? cover = null;
                if (mediaEl.TryGetProperty("coverImage", out var covEl))
                {
                    cover = (covEl.TryGetProperty("extraLarge", out var xlEl) ? xlEl.GetString() : null)
                            ?? (covEl.TryGetProperty("large", out var lgEl) ? lgEl.GetString() : null);
                }
                var banner = mediaEl.TryGetProperty("bannerImage", out var banEl) ? banEl.GetString() : null;
                int? score = mediaEl.TryGetProperty("averageScore", out var scEl) && scEl.ValueKind == JsonValueKind.Number
                    ? scEl.GetInt32()
                    : null;

                var genres = new List<string>();
                if (mediaEl.TryGetProperty("genres", out var genEl) && genEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in genEl.EnumerateArray())
                    {
                        var gs = g.GetString();
                        if (!string.IsNullOrWhiteSpace(gs)) genres.Add(gs);
                    }
                }

                list.Add(new ScheduleEntry(title, ep, airingAt, cover, banner, score, genres));
            }
        }

        return list;
    }

    private async Task<List<ScheduleEntry>> FetchJikanScheduleAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.jikan.moe/v4/schedules?sfw=true&limit=25");
        req.Headers.UserAgent.ParseAdd("AnimeW/1.4");
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        var list = new List<ScheduleEntry>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var arrEl) || arrEl.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var item in arrEl.EnumerateArray())
        {
            var title = (item.TryGetProperty("title_english", out var teEl) && teEl.ValueKind == JsonValueKind.String ? teEl.GetString() : null)
                        ?? (item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null)
                        ?? "";
            if (string.IsNullOrWhiteSpace(title)) continue;

            var ep = item.TryGetProperty("episodes", out var epEl) && epEl.ValueKind == JsonValueKind.Number
                ? Math.Max(1, epEl.GetInt32())
                : 1;

            string? cover = null;
            if (item.TryGetProperty("images", out var imgsEl) &&
                imgsEl.TryGetProperty("jpg", out var jpgEl))
            {
                cover = (jpgEl.TryGetProperty("large_image_url", out var lgEl) ? lgEl.GetString() : null)
                        ?? (jpgEl.TryGetProperty("image_url", out var smEl) ? smEl.GetString() : null);
            }

            int? score = item.TryGetProperty("score", out var scEl) && scEl.ValueKind == JsonValueKind.Number
                ? (int)Math.Round(scEl.GetDouble() * 10)
                : null;

            var dayStr = item.TryGetProperty("broadcast", out var bcEl) && bcEl.TryGetProperty("day", out var dEl)
                ? dEl.GetString() ?? ""
                : "";
            var targetDow = dayStr.ToLowerInvariant() switch
            {
                var s when s.Contains("sunday") => DayOfWeek.Sunday,
                var s when s.Contains("monday") => DayOfWeek.Monday,
                var s when s.Contains("tuesday") => DayOfWeek.Tuesday,
                var s when s.Contains("wednesday") => DayOfWeek.Wednesday,
                var s when s.Contains("thursday") => DayOfWeek.Thursday,
                var s when s.Contains("friday") => DayOfWeek.Friday,
                var s when s.Contains("saturday") => DayOfWeek.Saturday,
                _ => now.DayOfWeek
            };
            var daysAhead = ((int)targetDow - (int)now.DayOfWeek + 7) % 7;
            var airTime = new DateTimeOffset(now.Year, now.Month, now.Day, 12, 0, 0, TimeSpan.Zero).AddDays(daysAhead).ToUnixTimeSeconds();

            list.Add(new ScheduleEntry(title, ep, airTime, cover, cover, score, []));
        }

        return list;
    }

    private readonly ConcurrentDictionary<string, string?> _logoCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<string?> GetAnimeLogoUrlAsync(string? animeTitle, CancellationToken ct = default)
    {
        var clean = ExtractCleanAnimeTitle(animeTitle ?? string.Empty);
        if (string.IsNullOrWhiteSpace(clean)) return null;

        if (_logoCache.TryGetValue(clean, out var cached))
            return cached;

        try
        {
            var url = $"https://v3-cinemeta.strem.io/catalog/series/top/search={Uri.EscapeDataString(clean)}.json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("AnimeW/1.5");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logoCache[clean] = null;
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("metas", out var metas) || metas.ValueKind != JsonValueKind.Array)
            {
                _logoCache[clean] = null;
                return null;
            }

            foreach (var meta in metas.EnumerateArray().Take(3))
            {
                var imdbId = meta.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(imdbId) || !imdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                    continue;

                var logoUrl = $"https://images.metahub.space/logo/medium/{imdbId}/img";
                using var headReq = new HttpRequestMessage(HttpMethod.Head, logoUrl);
                using var headResp = await _http.SendAsync(headReq, ct);
                if (headResp.IsSuccessStatusCode &&
                    headResp.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    _logoCache[clean] = logoUrl;
                    return logoUrl;
                }
            }
        }
        catch
        {
        }

        _logoCache[clean] = null;
        return null;
    }

    private async Task FetchJikanFallbackBatchAsync(List<string> titles, CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(6, 6);
        var tasks = titles.Select(async title =>
        {
            await sem.WaitAsync(ct);
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMilliseconds(2200));
                var url = $"https://api.jikan.moe/v4/anime?q={Uri.EscapeDataString(title)}&limit=1";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("AnimeW/1.5");
                using var resp = await _http.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) return;

                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                    return;

                var item = arr[0];
                string? cover = null;
                if (item.TryGetProperty("images", out var imgs) && imgs.TryGetProperty("jpg", out var jpg))
                {
                    cover = (jpg.TryGetProperty("large_image_url", out var lEl) ? lEl.GetString() : null)
                            ?? (jpg.TryGetProperty("image_url", out var iEl) ? iEl.GetString() : null);
                }
                if (string.IsNullOrWhiteSpace(cover)) return;

                var displayTitle = (item.TryGetProperty("title_english", out var teEl) && teEl.ValueKind == JsonValueKind.String ? teEl.GetString() : null)
                                   ?? (item.TryGetProperty("title", out var tEl) ? tEl.GetString() : null)
                                   ?? title;
                var synopsis = item.TryGetProperty("synopsis", out var synEl) ? synEl.GetString() : null;
                int? score = item.TryGetProperty("score", out var scEl) && scEl.ValueKind == JsonValueKind.Number
                    ? (int)Math.Round(scEl.GetDouble() * 10)
                    : null;
                int? year = item.TryGetProperty("year", out var yrEl) && yrEl.ValueKind == JsonValueKind.Number
                    ? yrEl.GetInt32()
                    : null;

                _cache[title] = new AnimeArtworkInfo
                {
                    SearchKey = title,
                    DisplayTitle = displayTitle,
                    CoverUrl = cover,
                    BannerUrl = null,
                    AccentColor = "#F47521",
                    AverageScore = score,
                    Year = year,
                    Genres = [],
                    Synopsis = synopsis
                };
            }
            catch
            {
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    private async Task FetchKitsuBannersBatchAsync(List<string> titles, CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(4);
        var tasks = titles.Select(async title =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var q = Uri.EscapeDataString(title);
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://kitsu.io/api/edge/anime?filter[text]={q}&page[limit]=2");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.api+json");
                req.Headers.TryAddWithoutValidation("User-Agent", "AnimeW/2.5");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return;

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                    dataEl.ValueKind != JsonValueKind.Array ||
                    dataEl.GetArrayLength() == 0)
                {
                    return;
                }

                string? bannerUrl = null;
                foreach (var entry in dataEl.EnumerateArray())
                {
                    if (!entry.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object)
                        continue;

                    if (attr.TryGetProperty("coverImage", out var covEl) && covEl.ValueKind == JsonValueKind.Object)
                    {
                        if (covEl.TryGetProperty("original", out var orig) && orig.ValueKind == JsonValueKind.String)
                            bannerUrl = orig.GetString();
                        if (string.IsNullOrWhiteSpace(bannerUrl) && covEl.TryGetProperty("large", out var lg) && lg.ValueKind == JsonValueKind.String)
                            bannerUrl = lg.GetString();
                    }

                    if (!string.IsNullOrWhiteSpace(bannerUrl))
                        break;
                }

                if (!string.IsNullOrWhiteSpace(bannerUrl) && _cache.TryGetValue(title, out var existing))
                {
                    existing.BannerUrl = bannerUrl;
                }
            }
            catch
            {
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    public async Task<Dictionary<string, string>> ResolveHeroBannersHdAsync(List<string> titles, CancellationToken ct = default)
    {
        var cleanTitles = titles
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        var needSearch = cleanTitles
            .Where(t => !_cache.TryGetValue(t, out var a) || string.IsNullOrWhiteSpace(a.HeroBannerUrl))
            .ToList();

        if (needSearch.Count > 0)
        {
            using var sem = new SemaphoreSlim(3);
            var tasks = needSearch.Select(async title =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var found = await SearchWebHdBannerForAnimeAsync(title, ct);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        var proxied = $"/api/proxy-image?url={Uri.EscapeDataString(found)}";
                        if (_cache.TryGetValue(title, out var existing))
                        {
                            existing.HeroBannerUrl = proxied;
                        }
                        else
                        {
                            _cache[title] = new AnimeArtworkInfo
                            {
                                SearchKey = title,
                                DisplayTitle = title,
                                HeroBannerUrl = proxied
                            };
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);
            _ = SaveCacheToDiskAsync();
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in cleanTitles)
        {
            if (_cache.TryGetValue(t, out var art) && !string.IsNullOrWhiteSpace(art.HeroBannerUrl))
            {
                result[t] = art.HeroBannerUrl;
            }
        }
        return result;
    }

    private async Task<string?> SearchWebHdBannerForAnimeAsync(string rawTitle, CancellationToken ct)
    {
        var baseTitle = Regex.Replace(rawTitle, @"\s+", " ").Trim();
        var q = Uri.EscapeDataString($"{baseTitle} anime");
        var searchUrl = $"https://www.bing.com/images/search?q={q}&qft=+filterui:imagesize-large+filterui:aspect-wide";

        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        searchCts.CancelAfter(TimeSpan.FromSeconds(5));

        using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9,es;q=0.8");
        using var resp = await _http.SendAsync(req, searchCts.Token);
        if (!resp.IsSuccessStatusCode) return null;

        var html = await resp.Content.ReadAsStringAsync(searchCts.Token);
        var matches = Regex.Matches(html, @"m=""(\{[^""]+\})""");
        if (matches.Count == 0) return null;

        var candidates = new List<(string Url, int Priority)>();
        foreach (Match m in matches)
        {
            if (candidates.Count >= 8) break;
            try
            {
                var decoded = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                using var doc = JsonDocument.Parse(decoded);
                var root = doc.RootElement;
                if (!root.TryGetProperty("murl", out var murlEl) || murlEl.ValueKind != JsonValueKind.String)
                    continue;

                var url = murlEl.GetString() ?? string.Empty;
                if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Regex.IsMatch(url, @"watermark|w_600|/cover/|/banner/|previews/|logo|avatar|tiktok|facebook|instagram", RegexOptions.IgnoreCase))
                    continue;

                var turl = root.TryGetProperty("turl", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? (tEl.GetString() ?? string.Empty)
                    : string.Empty;

                var prio = Regex.IsMatch(turl, @"HaEK|HaE7|HaEo|HaE8", RegexOptions.IgnoreCase) ? 0 : 1;
                candidates.Add((url, prio));
            }
            catch
            {
            }
        }

        foreach (var cand in candidates.OrderBy(c => c.Priority))
        {
            try
            {
                using var imgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                imgCts.CancelAfter(TimeSpan.FromMilliseconds(2600));
                using var imgReq = new HttpRequestMessage(HttpMethod.Get, cand.Url);
                imgReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                using var imgResp = await _http.SendAsync(imgReq, HttpCompletionOption.ResponseHeadersRead, imgCts.Token);
                if (!imgResp.IsSuccessStatusCode) continue;

                var mediaType = imgResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    continue;

                var bytes = await imgResp.Content.ReadAsByteArrayAsync(imgCts.Token);
                if (bytes.Length >= 32_000)
                {
                    return cand.Url;
                }
            }
            catch
            {
            }
        }

        return null;
    }
}
