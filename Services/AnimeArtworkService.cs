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
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, ChronologicalCatalogPage Data)> _chronoCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _av1ChronoLock = new(1, 1);
    private Dictionary<string, CatalogItem>? _av1Index;
    private DateTimeOffset _av1IndexAt = DateTimeOffset.MinValue;
    private int _av1LastFullCount;
    private readonly List<ChronologicalAnimeItem> _av1MatchedItems = [];
    private readonly HashSet<string> _av1MatchedUrls = new(StringComparer.OrdinalIgnoreCase);
    private int _av1NextAniListPage = 1;
    private bool _av1AniListHasMore = true;

    public sealed record ChronologicalAnimeItem(
        int Id,
        string Title,
        string? CoverUrl,
        string? WebStreamPageUrl,
        int? Year,
        string StartDateDisplay,
        int StartDateSortKey,
        string? ShortDescription,
        string? Format,
        int? Episodes,
        int? AverageScore,
        List<string> Genres);

    public sealed record ChronologicalCatalogPage(
        int Page,
        int PerPage,
        bool HasNextPage,
        int Total,
        List<ChronologicalAnimeItem> Items);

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

    public async Task<ChronologicalCatalogPage> GetChronologicalCatalogAsync(
        int page = 1,
        int perPage = 24,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePerPage = Math.Clamp(perPage, 1, 50);
        var cacheKey = $"p{safePage}_s{safePerPage}";

        if (_chronoCache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromMinutes(10))
        {
            return cached.Data;
        }

        // Incluir hasta mañana en UTC para cubrir zonas horarias adelantadas sin mostrar futuros estrenos sin emitir
        var maxStartDate = int.Parse(DateTimeOffset.UtcNow.AddDays(1).ToString("yyyyMMdd"));

        const string gql = """
            query ($page: Int, $perPage: Int, $maxStartDate: FuzzyDateInt) {
              Page(page: $page, perPage: $perPage) {
                pageInfo {
                  hasNextPage
                  total
                  currentPage
                }
                media(
                  type: ANIME,
                  isAdult: false,
                  status_in: [FINISHED, RELEASING],
                  startDate_greater: 19000101,
                  startDate_lesser: $maxStartDate,
                  sort: [START_DATE_DESC, TITLE_ROMAJI]
                ) {
                  id
                  title { romaji english }
                  startDate { year month day }
                  seasonYear
                  format
                  episodes
                  averageScore
                  genres
                  description(asHtml: false)
                  coverImage { extraLarge large }
                }
              }
            }
            """;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        var payload = JsonSerializer.Serialize(new
        {
            query = gql,
            variables = new { page = safePage, perPage = safePerPage, maxStartDate }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, AniListEndpoint)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        using var resp = await _http.SendAsync(req, cts.Token);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

        var items = new List<ChronologicalAnimeItem>();
        var hasNextPage = false;
        var total = 0;

        if (doc.RootElement.TryGetProperty("data", out var dataEl) &&
            dataEl.TryGetProperty("Page", out var pageEl))
        {
            if (pageEl.TryGetProperty("pageInfo", out var pi))
            {
                hasNextPage = pi.TryGetProperty("hasNextPage", out var hn) && hn.GetBoolean();
                total = pi.TryGetProperty("total", out var tot) && tot.ValueKind == JsonValueKind.Number ? tot.GetInt32() : 0;
            }

            if (pageEl.TryGetProperty("media", out var mediaArr) && mediaArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mediaArr.EnumerateArray())
                {
                    var id = m.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
                    var title = ExtractChronoTitle(m);
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    int? startYear = null;
                    int? startMonth = null;
                    int? startDay = null;
                    if (m.TryGetProperty("startDate", out var sd) && sd.ValueKind == JsonValueKind.Object)
                    {
                        if (sd.TryGetProperty("year", out var sy) && sy.ValueKind == JsonValueKind.Number) startYear = sy.GetInt32();
                        if (sd.TryGetProperty("month", out var sm) && sm.ValueKind == JsonValueKind.Number) startMonth = sm.GetInt32();
                        if (sd.TryGetProperty("day", out var sdy) && sdy.ValueKind == JsonValueKind.Number) startDay = sdy.GetInt32();
                    }

                    int? seasonYear = m.TryGetProperty("seasonYear", out var sey) && sey.ValueKind == JsonValueKind.Number ? sey.GetInt32() : null;
                    var year = startYear ?? seasonYear;
                    var sortKey = (year ?? 0) * 10000 + (startMonth ?? 0) * 100 + (startDay ?? 0);
                    var dateDisplay = FormatChronoStartDate(year, startMonth, startDay);

                    string? coverUrl = null;
                    if (m.TryGetProperty("coverImage", out var ci) && ci.ValueKind == JsonValueKind.Object)
                    {
                        coverUrl = GetJsonString(ci, "extraLarge") ?? GetJsonString(ci, "large");
                    }

                    var format = GetJsonString(m, "format");
                    int? episodes = m.TryGetProperty("episodes", out var epEl) && epEl.ValueKind == JsonValueKind.Number ? epEl.GetInt32() : null;
                    int? avgScore = m.TryGetProperty("averageScore", out var scEl) && scEl.ValueKind == JsonValueKind.Number ? scEl.GetInt32() : null;

                    var genres = new List<string>();
                    if (m.TryGetProperty("genres", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var g in gArr.EnumerateArray())
                        {
                            var gs = g.GetString();
                            if (!string.IsNullOrWhiteSpace(gs)) genres.Add(gs);
                        }
                    }

                    var rawDesc = GetJsonString(m, "description");
                    var shortDesc = CleanShortDescription(rawDesc);

                    items.Add(new ChronologicalAnimeItem(
                        id,
                        title,
                        coverUrl,
                        null,
                        year,
                        dateDisplay,
                        sortKey,
                        shortDesc,
                        format,
                        episodes,
                        avgScore,
                        genres));
                }
            }
        }

        var ordered = items
            .OrderByDescending(i => i.StartDateSortKey)
            .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new ChronologicalCatalogPage(safePage, safePerPage, hasNextPage, total, ordered);
        _chronoCache[cacheKey] = (DateTimeOffset.UtcNow, result);
        return result;
    }

    public async Task<ChronologicalCatalogPage> GetChronologicalAnimeAv1Async(
        AnimeAv1Service animeAv1,
        int page = 1,
        int perPage = 24,
        CancellationToken ct = default)
    {
        var safePage = Math.Max(1, page);
        var safePerPage = Math.Clamp(perPage, 1, 50);

        await _av1ChronoLock.WaitAsync(ct);
        try
        {
            var baseUri = new Uri("https://animeav1.com/");
            var fullCountNow = animeAv1.FullCatalogCachedCount;
            var needRebuildIndex = _av1Index is null ||
                                   DateTimeOffset.UtcNow - _av1IndexAt > TimeSpan.FromMinutes(15) ||
                                   fullCountNow > _av1LastFullCount + 100;

            if (needRebuildIndex)
            {
                var catItems = await animeAv1.FetchAlphabeticalAsync(baseUri, "ALL", null, ct);
                List<CatalogItem> homeItems = [];
                try
                {
                    var home = await animeAv1.FetchCatalogAsync(baseUri, null, ct: ct);
                    homeItems = home.Items;
                }
                catch { }

                var index = new Dictionary<string, CatalogItem>(StringComparer.Ordinal);
                foreach (var it in homeItems.Concat(catItems))
                {
                    if (string.IsNullOrWhiteSpace(it.WebStreamPageUrl)) continue;
                    var t1 = NormalizeChronoMatchKey(it.AnimeTitle);
                    var t2 = NormalizeChronoMatchKey(it.Title);
                    if (!string.IsNullOrEmpty(t1) && !index.ContainsKey(t1)) index[t1] = it;
                    if (!string.IsNullOrEmpty(t2) && !index.ContainsKey(t2)) index[t2] = it;

                    if (Uri.TryCreate(it.WebStreamPageUrl, UriKind.Absolute, out var u))
                    {
                        var segs = u.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                        if (segs.Length >= 2 && segs[0].Equals("media", StringComparison.OrdinalIgnoreCase))
                        {
                            var slugKey = NormalizeChronoMatchKey(segs[1]);
                            if (!string.IsNullOrEmpty(slugKey) && !index.ContainsKey(slugKey))
                                index[slugKey] = it;
                        }
                    }
                }

                _av1Index = index;
                _av1IndexAt = DateTimeOffset.UtcNow;
                _av1LastFullCount = animeAv1.FullCatalogCachedCount;
                _av1MatchedItems.Clear();
                _av1MatchedUrls.Clear();
                _av1NextAniListPage = 1;
                _av1AniListHasMore = true;
            }

            var targetCount = safePage * safePerPage;
            var maxStartDate = int.Parse(DateTimeOffset.UtcNow.AddDays(1).ToString("yyyyMMdd"));
            var scans = 0;

            while (_av1MatchedItems.Count < targetCount && _av1AniListHasMore && scans < 10)
            {
                scans++;
                const string gql = """
                    query ($page: Int, $perPage: Int, $maxStartDate: FuzzyDateInt) {
                      Page(page: $page, perPage: $perPage) {
                        pageInfo { hasNextPage }
                        media(
                          type: ANIME,
                          isAdult: false,
                          status_in: [FINISHED, RELEASING],
                          startDate_greater: 19000101,
                          startDate_lesser: $maxStartDate,
                          sort: [START_DATE_DESC, TITLE_ROMAJI]
                        ) {
                          id
                          title { romaji english }
                          synonyms
                          startDate { year month day }
                          seasonYear
                          format
                          episodes
                          averageScore
                          genres
                          description(asHtml: false)
                          coverImage { extraLarge large }
                        }
                      }
                    }
                    """;

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));

                var payload = JsonSerializer.Serialize(new
                {
                    query = gql,
                    variables = new { page = _av1NextAniListPage, perPage = 50, maxStartDate }
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, AniListEndpoint)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) break;

                await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token);

                if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                    !dataEl.TryGetProperty("Page", out var pageEl))
                {
                    _av1AniListHasMore = false;
                    break;
                }

                _av1AniListHasMore = pageEl.TryGetProperty("pageInfo", out var pi) &&
                                     pi.TryGetProperty("hasNextPage", out var hn) &&
                                     hn.GetBoolean();
                _av1NextAniListPage++;

                if (!pageEl.TryGetProperty("media", out var mediaArr) || mediaArr.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var m in mediaArr.EnumerateArray())
                {
                    CatalogItem? av1Match = null;
                    if (m.TryGetProperty("title", out var tObj) && tObj.ValueKind == JsonValueKind.Object)
                    {
                        var rKey = NormalizeChronoMatchKey(GetJsonString(tObj, "romaji"));
                        var eKey = NormalizeChronoMatchKey(GetJsonString(tObj, "english"));
                        if (!string.IsNullOrEmpty(rKey) && _av1Index!.TryGetValue(rKey, out var m1)) av1Match = m1;
                        else if (!string.IsNullOrEmpty(eKey) && _av1Index!.TryGetValue(eKey, out var m2)) av1Match = m2;
                    }
                    if (av1Match is null && m.TryGetProperty("synonyms", out var synArr) && synArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var syn in synArr.EnumerateArray())
                        {
                            var sKey = NormalizeChronoMatchKey(syn.GetString());
                            if (!string.IsNullOrEmpty(sKey) && _av1Index!.TryGetValue(sKey, out var m3))
                            {
                                av1Match = m3;
                                break;
                            }
                        }
                    }

                    if (av1Match is null || string.IsNullOrWhiteSpace(av1Match.WebStreamPageUrl))
                        continue;

                    // Normalizar URL de episodio (/media/slug/ep) a URL de serie (/media/slug) para deduplicar
                    var seriesUrl = av1Match.WebStreamPageUrl;
                    if (Uri.TryCreate(seriesUrl, UriKind.Absolute, out var u))
                    {
                        var segs = u.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                        if (segs.Length >= 2 && segs[0].Equals("media", StringComparison.OrdinalIgnoreCase))
                            seriesUrl = $"{u.Scheme}://{u.Authority}/media/{segs[1]}";
                    }

                    if (!_av1MatchedUrls.Add(seriesUrl))
                        continue;

                    var id = m.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
                    var displayTitle = !string.IsNullOrWhiteSpace(av1Match.AnimeTitle)
                        ? av1Match.AnimeTitle
                        : ExtractChronoTitle(m);

                    int? startYear = null, startMonth = null, startDay = null;
                    if (m.TryGetProperty("startDate", out var sd) && sd.ValueKind == JsonValueKind.Object)
                    {
                        if (sd.TryGetProperty("year", out var sy) && sy.ValueKind == JsonValueKind.Number) startYear = sy.GetInt32();
                        if (sd.TryGetProperty("month", out var sm) && sm.ValueKind == JsonValueKind.Number) startMonth = sm.GetInt32();
                        if (sd.TryGetProperty("day", out var sdy) && sdy.ValueKind == JsonValueKind.Number) startDay = sdy.GetInt32();
                    }
                    int? seasonYear = m.TryGetProperty("seasonYear", out var sey) && sey.ValueKind == JsonValueKind.Number ? sey.GetInt32() : null;
                    var year = startYear ?? seasonYear;
                    var sortKey = (year ?? 0) * 10000 + (startMonth ?? 0) * 100 + (startDay ?? 0);
                    var dateDisplay = FormatChronoStartDate(year, startMonth, startDay);

                    string? aniCover = null;
                    if (m.TryGetProperty("coverImage", out var ci) && ci.ValueKind == JsonValueKind.Object)
                        aniCover = GetJsonString(ci, "extraLarge") ?? GetJsonString(ci, "large");

                    var format = GetJsonString(m, "format");
                    int? episodes = m.TryGetProperty("episodes", out var epEl) && epEl.ValueKind == JsonValueKind.Number ? epEl.GetInt32() : null;
                    int? avgScore = m.TryGetProperty("averageScore", out var scEl) && scEl.ValueKind == JsonValueKind.Number ? scEl.GetInt32() : null;
                    var genres = new List<string>();
                    if (m.TryGetProperty("genres", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var g in gArr.EnumerateArray())
                        {
                            var gs = g.GetString();
                            if (!string.IsNullOrWhiteSpace(gs)) genres.Add(gs);
                        }
                    }

                    var shortDesc = CleanShortDescription(av1Match.Synopsis) ?? CleanShortDescription(GetJsonString(m, "description"));

                    _av1MatchedItems.Add(new ChronologicalAnimeItem(
                        id,
                        displayTitle,
                        av1Match.CoverImageUrl ?? aniCover,
                        seriesUrl,
                        year,
                        dateDisplay,
                        sortKey,
                        shortDesc,
                        format,
                        episodes,
                        avgScore,
                        genres));
                }
            }

            var sortedAll = _av1MatchedItems
                .OrderByDescending(i => i.StartDateSortKey)
                .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var slice = sortedAll
                .Skip((safePage - 1) * safePerPage)
                .Take(safePerPage)
                .ToList();

            var hasMore = _av1AniListHasMore || sortedAll.Count > safePage * safePerPage;
            var estTotal = _av1AniListHasMore ? Math.Max(sortedAll.Count, _av1Index?.Count ?? 0) : sortedAll.Count;
            return new ChronologicalCatalogPage(safePage, safePerPage, hasMore, estTotal, slice);
        }
        finally
        {
            _av1ChronoLock.Release();
        }
    }

    private static string NormalizeChronoMatchKey(string? raw)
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

    private static string? GetJsonString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string ExtractChronoTitle(JsonElement m)
    {
        if (!m.TryGetProperty("title", out var t) || t.ValueKind != JsonValueKind.Object)
            return string.Empty;
        return GetJsonString(t, "romaji") ?? GetJsonString(t, "english") ?? string.Empty;
    }

    private static string FormatChronoStartDate(int? year, int? month, int? day)
    {
        if (year is null or <= 0) return "Fecha desconocida";
        string[] months = ["", "ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic"];
        if (month is >= 1 and <= 12)
        {
            if (day is >= 1 and <= 31)
                return $"{day:00} {months[month.Value]} {year}";
            return $"{months[month.Value]} {year}";
        }
        return year.Value.ToString();
    }

    private static string? CleanShortDescription(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = Regex.Replace(raw, "<[^>]+>", " ");
        clean = System.Net.WebUtility.HtmlDecode(clean);
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        return clean.Length > 155 ? clean[..152].TrimEnd() + "..." : clean;
    }
}
