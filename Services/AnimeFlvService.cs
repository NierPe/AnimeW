using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class AnimeFlvService
{
    private readonly HttpClient _http;

    public AnimeFlvService(HttpClient http)
    {
        _http = http;
    }

    public static bool IsAnimeFlvUri(Uri uri)
        => uri.Host.Contains("animeflv", StringComparison.OrdinalIgnoreCase);

    private static bool IsGenericSiteLogo(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        return url.Contains("cropped-animeflv", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("assets/img/animeflv", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("custom-logo", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractWpEmbeddedFeaturedCover(JsonElement post)
    {
        if (post.TryGetProperty("_embedded", out var emb) &&
            emb.ValueKind == JsonValueKind.Object &&
            emb.TryGetProperty("wp:featuredmedia", out var fmArr) &&
            fmArr.ValueKind == JsonValueKind.Array &&
            fmArr.GetArrayLength() > 0 &&
            fmArr[0].ValueKind == JsonValueKind.Object &&
            fmArr[0].TryGetProperty("source_url", out var srcEl) &&
            srcEl.ValueKind == JsonValueKind.String)
        {
            var url = srcEl.GetString();
            if (!IsGenericSiteLogo(url))
                return url;
        }
        return null;
    }

    public async Task FillMissingCoversAsync(IEnumerable<CatalogItem> items, CancellationToken ct)
    {
        var missing = items
            .Where(i => IsGenericSiteLogo(i.CoverImageUrl) &&
                        !string.IsNullOrWhiteSpace(i.WebStreamPageUrl) &&
                        i.WebStreamPageUrl.Contains("animeflv", StringComparison.OrdinalIgnoreCase))
            .Take(24)
            .ToList();
        if (missing.Count == 0) return;

        using var sem = new SemaphoreSlim(10, 10);
        var tasks = missing.Select(async item =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (!Uri.TryCreate(item.WebStreamPageUrl, UriKind.Absolute, out var uri)) return;
                var origin = $"{uri.Scheme}://{uri.Authority}";
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromMilliseconds(3200));
                var html = await GetHtmlAsync(item.WebStreamPageUrl!, origin, cts.Token);
                var posterMatch = WpAnimePosterRegex().Match(html);
                var poster = posterMatch.Success
                    ? (posterMatch.Groups[1].Success ? posterMatch.Groups[1].Value : posterMatch.Groups[2].Value)
                    : null;
                if (!string.IsNullOrWhiteSpace(poster))
                {
                    item.CoverImageUrl = Uri.TryCreate(uri, poster, out var absPoster)
                        ? absPoster.ToString()
                        : poster;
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

    public async Task<CatalogResponse> FetchCatalogAsync(
        Uri baseUri,
        string? rawQuery,
        string? genre = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var origin = $"{baseUri.Scheme}://{baseUri.Authority}";
        var query = rawQuery?.Trim() ?? string.Empty;
        var cleanGenre = genre?.Trim() ?? string.Empty;
        var safePage = Math.Max(1, page);

        if (!string.IsNullOrWhiteSpace(cleanGenre))
        {
            var genreMatches = await TrySearchWpGenreApiAsync(origin, cleanGenre, safePage, ct);
            var genreItems = genreMatches.Select((e, idx) => new CatalogItem
            {
                Title = e.Title,
                AnimeTitle = e.Title,
                CoverImageUrl = e.CoverUrl,
                WebStreamPageUrl = e.Url,
                ReleaseGroup = "AnimeFLV",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = "Género · AnimeFLV",
                IsRecent = false,
                Category = "AnimeFLV",
                Genres = [cleanGenre],
                PageOrder = idx
            }).ToList();

            return new CatalogResponse
            {
                SourceUrl = origin,
                SourceType = "animeflv",
                FeedTitle = $"AnimeFLV · Género: {cleanGenre}",
                AppliedQuery = cleanGenre,
                Items = genreItems
            };
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            if (safePage > 1)
            {
                var pagedAnimes = await TryFetchWpCatalogPageAsync(origin, safePage, ct);
                var pageItems = pagedAnimes.Select((e, idx) => new CatalogItem
                {
                    Title = e.Title,
                    AnimeTitle = e.Title,
                    CoverImageUrl = e.CoverUrl,
                    WebStreamPageUrl = e.Url,
                    ReleaseGroup = "AnimeFLV",
                    PublishedAt = DateTimeOffset.UtcNow.AddDays(-safePage * 2).AddMinutes(-idx),
                    PublishedDisplay = "Catálogo · AnimeFLV",
                    IsRecent = false,
                    Category = "AnimeFLV",
                    PageOrder = idx
                }).ToList();

                return new CatalogResponse
                {
                    SourceUrl = origin,
                    SourceType = "animeflv",
                    FeedTitle = $"AnimeFLV · Página {safePage}",
                    AppliedQuery = string.Empty,
                    Items = pageItems
                };
            }

            var html = await GetHtmlAsync(origin, origin, ct);
            var items = ParseLatestEpisodes(html, origin);

            return new CatalogResponse
            {
                SourceUrl = origin,
                SourceType = "animeflv",
                FeedTitle = "AnimeFLV · Últimos Episodios",
                AppliedQuery = string.Empty,
                Items = items
            };
        }

        // 1) Intentar búsqueda vía WordPress REST API (/wp-json/wp/v2/categories?search=...)
        var wpApiMatches = await TrySearchWpCategoriesApiAsync(origin, query, ct);

        List<AnimeSearchEntry> animeEntries;
        if (wpApiMatches.Count > 0)
        {
            animeEntries = wpApiMatches;
        }
        else
        {
            // 2) Fallback: enlaces del directorio en la portada
            var homeHtml = await GetHtmlAsync(origin, origin, ct);
            var wpDirectoryMatches = SearchWpDirectoryLinks(homeHtml, origin, query);

            if (wpDirectoryMatches.Count > 0)
            {
                animeEntries = wpDirectoryMatches;
            }
            else
            {
                // 3) Fallback al buscador clásico /browse?q=... (www3.animeflv.net)
                var searchUrl = $"{origin}/browse?q={Uri.EscapeDataString(query)}";
                try
                {
                    var searchHtml = await GetHtmlAsync(searchUrl, origin, ct);
                    animeEntries = ParseSearchAnimes(searchHtml, origin);
                }
                catch
                {
                    animeEntries = [];
                }
            }
        }

        var episodeItems = new List<CatalogItem>();
        var topAnimes = animeEntries.Take(12).ToList();
        var animeTasks = topAnimes.Select(a => SafeFetchAnimeEpisodesAsync(a, origin, ct)).ToArray();
        var episodeLists = await Task.WhenAll(animeTasks);

        foreach (var list in episodeLists)
        {
            episodeItems.AddRange(list);
        }

        if (episodeItems.Count == 0 && animeEntries.Count > 0)
        {
            var idx = 0;
            foreach (var entry in animeEntries)
            {
                episodeItems.Add(new CatalogItem
                {
                    Title = entry.Title,
                    AnimeTitle = entry.Title,
                    CoverImageUrl = entry.CoverUrl,
                    WebStreamPageUrl = entry.Url,
                    PublishedAt = DateTimeOffset.UtcNow,
                    PublishedDisplay = "AnimeFLV",
                    IsRecent = true,
                    Category = "AnimeFLV",
                    PageOrder = idx++
                });
            }
        }

        return new CatalogResponse
        {
            SourceUrl = origin,
            SourceType = "animeflv",
            FeedTitle = $"AnimeFLV · \"{query}\"",
            AppliedQuery = query,
            Items = episodeItems
        };
    }

    public async Task<ResolvedWebStream> ResolveEpisodeStreamAsync(string pageUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio de AnimeFLV inválida.");
        }

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        if (pageUri.AbsolutePath.StartsWith("/anime/", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
            {
                throw new InvalidOperationException("No se encontraron episodios disponibles en AnimeFLV.");
            }
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var candidates = ParseAllVideoCandidates(html);
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("El episodio no tiene servidores de reproducción disponibles.");
        }

        var ordered = candidates
            .OrderBy(c => GetServerOrderIndex(c.Server, c.CodeUrl))
            .Select(c => (c.Server, c.CodeUrl, pageUrl))
            .ToList();

        return await ResolveBestQualityFromCandidatesAsync(ordered, "AnimeFLV", ct);
    }

    private async Task<List<CatalogItem>> SafeFetchAnimeEpisodesAsync(AnimeSearchEntry entry, string origin, CancellationToken ct)
    {
        try
        {
            var html = await GetHtmlAsync(entry.Url, origin, ct);
            return ParseEpisodesFromAnimePage(html, origin, entry.Title, entry.CoverUrl);
        }
        catch
        {
            return [];
        }
    }

    private static List<CatalogItem> ParseLatestEpisodes(string html, string origin)
    {
        var items = new List<CatalogItem>();
        var idx = 0;

        // 1) Formato WordPress (animeflv.or.at): <div class="Episode"><a href="..."><figure class="Image"><img src="..."></figure><h2 class="Title">...</h2><p>Episodio <span>9</span></p></a></div>
        foreach (Match m in WpEpisodeCardRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var rawImg = m.Groups["img"].Value.Trim();
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            var epNum = m.Groups["ep"].Value.Trim();
            if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title)) continue;

            var epTag = !string.IsNullOrWhiteSpace(epNum) ? $"Ep. {epNum}" : ExtractEpisodeNumberTag(title);
            var cleanAnime = StripEpisodeSuffix(title);
            var fullUrl = CombineUrl(origin, href);
            var coverUrl = string.IsNullOrWhiteSpace(rawImg)
                ? null
                : CombineUrl(origin, rawImg).Replace("/uploads/animes/thumbs/", "/uploads/animes/covers/", StringComparison.OrdinalIgnoreCase);

            items.Add(new CatalogItem
            {
                Title = title,
                AnimeTitle = cleanAnime,
                EpisodeTag = epTag,
                CoverImageUrl = coverUrl,
                WebStreamPageUrl = fullUrl,
                ReleaseGroup = "AnimeFLV",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = "Reciente · AnimeFLV",
                IsRecent = true,
                Category = "AnimeFLV",
                PageOrder = idx++
            });
        }

        if (items.Count > 0) return items;

        // 2) Formato clásico (www3.animeflv.net): <ul class="ListEpisodios ...">
        var listMatch = LatestEpisodesBlockRegex().Match(html);
        var scope = listMatch.Success ? listMatch.Value : html;

        foreach (Match m in EpisodeCardRegex().Matches(scope))
        {
            var href = m.Groups["href"].Value.Trim();
            var rawImg = m.Groups["img"].Value.Trim();
            var capi = WebUtility.HtmlDecode(m.Groups["capi"].Value.Trim());
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title)) continue;

            var epTag = ExtractEpisodeNumberTag(capi);
            var fullUrl = CombineUrl(origin, href);
            var coverUrl = string.IsNullOrWhiteSpace(rawImg)
                ? null
                : CombineUrl(origin, rawImg).Replace("/uploads/animes/thumbs/", "/uploads/animes/covers/", StringComparison.OrdinalIgnoreCase);

            items.Add(new CatalogItem
            {
                Title = string.IsNullOrWhiteSpace(epTag) ? title : $"{title} - {epTag}",
                AnimeTitle = title,
                EpisodeTag = epTag,
                CoverImageUrl = coverUrl,
                WebStreamPageUrl = fullUrl,
                ReleaseGroup = "AnimeFLV",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                PublishedDisplay = "Reciente · AnimeFLV",
                IsRecent = true,
                Category = "AnimeFLV",
                PageOrder = idx++
            });
        }

        return items;
    }

    private async Task<List<AnimeSearchEntry>> TryFetchWpCatalogPageAsync(string origin, int page, CancellationToken ct)
    {
        var results = new List<AnimeSearchEntry>();

        // 1) WordPress posts paginados con _embed (trae capítulos recientes reales + póster oficial en 1 sola petición)
        try
        {
            var postsUrl = $"{origin}/wp-json/wp/v2/posts?_embed&per_page=24&page={page}";
            var postsJson = await GetHtmlAsync(postsUrl, origin, ct);
            using var pDoc = JsonDocument.Parse(postsJson);
            if (pDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var post in pDoc.RootElement.EnumerateArray())
                {
                    var titleObj = post.TryGetProperty("title", out var t) ? t : default;
                    var rawTitle = titleObj.ValueKind == JsonValueKind.Object && titleObj.TryGetProperty("rendered", out var r)
                        ? WebUtility.HtmlDecode(r.GetString() ?? "")
                        : "";
                    var link = post.TryGetProperty("link", out var l) ? l.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(link)) continue;

                    var cover = ExtractWpEmbeddedFeaturedCover(post);
                    results.Add(new AnimeSearchEntry(StripEpisodeSuffix(rawTitle), link, cover));
                }
            }
        }
        catch
        {
        }

        // 2) Fallback directorio WordPress categories (sin og_image genérico AF)
        if (results.Count == 0)
        {
            try
            {
                var apiUrl = $"{origin}/wp-json/wp/v2/categories?parent=1&per_page=24&page={page}";
                var json = await GetHtmlAsync(apiUrl, origin, ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in doc.RootElement.EnumerateArray())
                    {
                        var count = item.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
                        var name = item.TryGetProperty("name", out var n) ? WebUtility.HtmlDecode(n.GetString() ?? "") : "";
                        var link = item.TryGetProperty("link", out var l) ? l.GetString() ?? "" : "";
                        if (count <= 0 || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(link)) continue;

                        results.Add(new AnimeSearchEntry(name, link, null));
                    }
                }
            }
            catch
            {
            }
        }

        // 3) Fallback AnimeFLV clásico (/browse?page=...)
        if (results.Count == 0)
        {
            try
            {
                var browseHtml = await GetHtmlAsync($"{origin}/browse?page={page}", origin, ct);
                results = ParseSearchAnimes(browseHtml, origin);
            }
            catch
            {
            }
        }
        return results;
    }

    private async Task<List<AnimeSearchEntry>> TrySearchWpGenreApiAsync(string origin, string genreSlug, int page, CancellationToken ct)
    {
        var results = new List<AnimeSearchEntry>();
        try
        {
            var genreUrl = $"{origin}/wp-json/wp/v2/genre?slug={Uri.EscapeDataString(genreSlug.ToLowerInvariant())}";
            var genreJson = await GetHtmlAsync(genreUrl, origin, ct);
            using var gDoc = JsonDocument.Parse(genreJson);
            if (gDoc.RootElement.ValueKind != JsonValueKind.Array || gDoc.RootElement.GetArrayLength() == 0)
                return results;

            var genreId = gDoc.RootElement[0].GetProperty("id").GetInt32();
            var postsUrl = $"{origin}/wp-json/wp/v2/posts?_embed&genre={genreId}&per_page=24&page={page}";
            var postsJson = await GetHtmlAsync(postsUrl, origin, ct);
            using var pDoc = JsonDocument.Parse(postsJson);
            if (pDoc.RootElement.ValueKind != JsonValueKind.Array) return results;

            foreach (var post in pDoc.RootElement.EnumerateArray())
            {
                var titleObj = post.TryGetProperty("title", out var t) ? t : default;
                var rawTitle = titleObj.ValueKind == JsonValueKind.Object && titleObj.TryGetProperty("rendered", out var r)
                    ? WebUtility.HtmlDecode(r.GetString() ?? "")
                    : "";
                var link = post.TryGetProperty("link", out var l) ? l.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(link)) continue;
                var cover = ExtractWpEmbeddedFeaturedCover(post);
                results.Add(new AnimeSearchEntry(StripEpisodeSuffix(rawTitle), link, cover));
            }
        }
        catch
        {
        }
        return results;
    }

    private async Task<List<AnimeSearchEntry>> TrySearchWpCategoriesApiAsync(string origin, string query, CancellationToken ct)
    {
        var results = new List<AnimeSearchEntry>();
        try
        {
            var apiUrl = $"{origin}/wp-json/wp/v2/categories?search={Uri.EscapeDataString(query)}&per_page=10";
            var json = await GetHtmlAsync(apiUrl, origin, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var count = item.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
                var name = item.TryGetProperty("name", out var n) ? WebUtility.HtmlDecode(n.GetString() ?? "") : "";
                var link = item.TryGetProperty("link", out var l) ? l.GetString() ?? "" : "";
                if (count <= 0 || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(link)) continue;

                results.Add(new AnimeSearchEntry(name, link, null));
            }
        }
        catch
        {
        }
        return results;
    }

    private static List<AnimeSearchEntry> SearchWpDirectoryLinks(string html, string origin, string query)
    {
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return [];

        var matches = new List<(AnimeSearchEntry Entry, int Score)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in WpDirectoryLinkRegex().Matches(html))
        {
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            var href = m.Groups["href"].Value.Trim();
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(href)) continue;

            var fullUrl = CombineUrl(origin, href);
            if (!seen.Add(fullUrl)) continue;

            var allMatch = tokens.All(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
            if (!allMatch) continue;

            var score = title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 100 : 50;
            matches.Add((new AnimeSearchEntry(title, fullUrl, null), score));
        }

        return matches
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Title.Length)
            .Select(x => x.Entry)
            .ToList();
    }

    private static List<AnimeSearchEntry> ParseSearchAnimes(string html, string origin)
    {
        var entries = new List<AnimeSearchEntry>();
        foreach (Match m in SearchAnimeCardRegex().Matches(html))
        {
            var href = m.Groups["href"].Value.Trim();
            var rawImg = m.Groups["img"].Value.Trim();
            var title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
            if (string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(title)) continue;

            entries.Add(new AnimeSearchEntry(
                title,
                CombineUrl(origin, href),
                string.IsNullOrWhiteSpace(rawImg) ? null : CombineUrl(origin, rawImg)));
        }
        return entries;
    }

    private static List<CatalogItem> ParseEpisodesFromAnimePage(string html, string origin, string fallbackTitle, string? fallbackCover)
    {
        var items = new List<CatalogItem>();

        // 1) Formato WordPress (animeflv.or.at): <script type="application/json" class="animeflv-episodes-data">[...]</script>
        var wpDataMatch = WpEpisodesDataRegex().Match(html);
        if (wpDataMatch.Success)
        {
            var posterMatch = WpAnimePosterRegex().Match(html);
            var cover = posterMatch.Success ? CombineUrl(origin, posterMatch.Groups[1].Value) : fallbackCover;
            var animeTitle = string.IsNullOrWhiteSpace(fallbackTitle) ? "Anime" : fallbackTitle;

            try
            {
                using var doc = JsonDocument.Parse(wpDataMatch.Groups[1].Value);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var idx = 0;
                    foreach (var ep in doc.RootElement.EnumerateArray())
                    {
                        var permalink = ep.TryGetProperty("permalink", out var p) ? p.GetString() : null;
                        var num = ep.TryGetProperty("number", out var n) ? n.ToString() : null;
                        if (string.IsNullOrWhiteSpace(permalink)) continue;

                        var epTag = !string.IsNullOrWhiteSpace(num) ? $"Ep. {num}" : null;
                        items.Add(new CatalogItem
                        {
                            Title = string.IsNullOrWhiteSpace(epTag) ? animeTitle : $"{animeTitle} - {epTag}",
                            AnimeTitle = animeTitle,
                            EpisodeTag = epTag,
                            CoverImageUrl = cover,
                            WebStreamPageUrl = permalink,
                            ReleaseGroup = "AnimeFLV",
                            PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                            PublishedDisplay = "AnimeFLV",
                            IsRecent = idx < 3,
                            Category = "AnimeFLV",
                            PageOrder = idx++
                        });
                    }
                    if (items.Count > 0) return items;
                }
            }
            catch
            {
            }
        }

        // 2) Formato clásico (www3.animeflv.net): var anime_info = [...]; var episodes = [[...]];
        var infoMatch = AnimeInfoVarRegex().Match(html);
        var classicTitle = fallbackTitle;
        var slug = string.Empty;

        if (infoMatch.Success)
        {
            try
            {
                using var doc = JsonDocument.Parse(infoMatch.Groups[1].Value);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() >= 3)
                {
                    var t = doc.RootElement[1].GetString();
                    var s = doc.RootElement[2].GetString();
                    if (!string.IsNullOrWhiteSpace(t)) classicTitle = t;
                    if (!string.IsNullOrWhiteSpace(s)) slug = s;
                }
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(slug)) return items;

        var epMatch = EpisodesVarRegex().Match(html);
        if (!epMatch.Success) return items;

        try
        {
            using var doc = JsonDocument.Parse(epMatch.Groups[1].Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return items;

            var idx = 0;
            foreach (var ep in doc.RootElement.EnumerateArray())
            {
                if (ep.ValueKind != JsonValueKind.Array || ep.GetArrayLength() < 1) continue;
                var epNum = ep[0].ToString();
                var epTag = $"Ep. {epNum}";
                var epUrl = $"{origin}/ver/{slug}-{epNum}";

                items.Add(new CatalogItem
                {
                    Title = $"{classicTitle} - {epTag}",
                    AnimeTitle = classicTitle,
                    EpisodeTag = epTag,
                    CoverImageUrl = fallbackCover,
                    WebStreamPageUrl = epUrl,
                    ReleaseGroup = "AnimeFLV",
                    PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-idx),
                    PublishedDisplay = "AnimeFLV",
                    IsRecent = idx < 3,
                    Category = "AnimeFLV",
                    PageOrder = idx++
                });
            }
        }
        catch
        {
        }

        return items;
    }

    private static List<VideoServerCandidate> ParseAllVideoCandidates(string html)
    {
        var list = new List<VideoServerCandidate>();

        // 1) Formato WordPress (animeflv.or.at): botones con data-src en Base64
        foreach (Match m in WpServerButtonRegex().Matches(html))
        {
            var server = WebUtility.HtmlDecode(m.Groups["server"].Value.Trim());
            var b64 = m.Groups["src"].Value.Trim();
            var decoded = TryDecodeBase64(b64);
            if (!string.IsNullOrWhiteSpace(decoded) && decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new VideoServerCandidate("SUB", server, server, decoded));
            }
        }

        if (list.Count > 0) return list;

        // 2) Formato clásico (www3.animeflv.net): var videos = {...};
        var videosMatch = VideosJsonRegex().Match(html);
        if (!videosMatch.Success) return list;

        try
        {
            using var doc = JsonDocument.Parse(videosMatch.Groups[1].Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;

            foreach (var langProp in doc.RootElement.EnumerateObject())
            {
                if (langProp.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in langProp.Value.EnumerateArray())
                {
                    var server = entry.TryGetProperty("server", out var s) ? s.GetString() ?? "" : "";
                    var title = entry.TryGetProperty("title", out var t) ? t.GetString() ?? server : server;
                    var code = entry.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        list.Add(new VideoServerCandidate(langProp.Name, server, title, code));
                    }
                }
            }
        }
        catch
        {
        }
        return list;
    }

    public async Task<ResolvedWebStream?> TryExtractFromEmbedAsync(
        string serverName,
        string embedOrDirectUrl,
        string referer,
        CancellationToken ct)
        => await TryExtractDirectStreamAsync(new VideoServerCandidate("SUB", serverName, serverName, embedOrDirectUrl), referer, ct);

    public static int GetServerOrderIndex(string serverName, string embedUrl)
    {
        var s = $"{serverName} {embedUrl}".ToLowerInvariant();
        // zilla-networks suele venir etiquetado como "HLS" pero capado a 720p; dejarlo al final
        if (s.Contains("zilla")) return 15;
        if (s.Contains("hls")) return 0;
        if (s.Contains("voe")) return 1;
        if (s.Contains("sw") || s.Contains("streamwish")) return 2;
        if (s.Contains("filemoon")) return 3;
        if (s.Contains("byse")) return 4;
        if (s.Contains("mp4upload")) return 5;
        if (s.Contains("okru")) return 6;
        if (s.Contains("yourupload")) return 12;
        if (s.Contains("stape") || s.Contains("streamtape")) return 13;
        return 10;
    }

    public async Task<ResolvedWebStream> ResolveBestQualityFromCandidatesAsync(
        IReadOnlyList<(string ServerName, string EmbedUrl, string Referer)> orderedCandidates,
        string sourceLabel,
        CancellationToken ct,
        bool prefer720p = false)
    {
        var valid = orderedCandidates.Where(c => !string.IsNullOrWhiteSpace(c.EmbedUrl)).ToList();
        if (valid.Count == 0)
        {
            throw new InvalidOperationException($"No se pudo extraer ningún stream compatible de {sourceLabel}.");
        }

        var errors = new List<string>();
        const int batchSize = 4;

        for (var offset = 0; offset < valid.Count; offset += batchSize)
        {
            var batch = valid.Skip(offset).Take(batchSize).ToList();
            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var tasks = batch.Select(async (cand, idx) =>
            {
                try
                {
                    using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(batchCts.Token);
                    itemCts.CancelAfter(TimeSpan.FromSeconds(15));
                    var resolved = await TryExtractFromEmbedAsync(cand.ServerName, cand.EmbedUrl, cand.Referer, itemCts.Token);
                    if (resolved is null)
                    {
                        return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: sin stream");
                    }

                    var height = await ProbeMaxResolutionHeightAsync(resolved.StreamUrl, resolved.Referer, itemCts.Token);
                    if (height < 0)
                    {
                        return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: stream vacío o HTML");
                    }
                    var isZilla = cand.EmbedUrl.Contains("zilla", StringComparison.OrdinalIgnoreCase);
                    return (Ok: true, Index: idx, Stream: (ResolvedWebStream?)resolved, Height: height, IsZilla: isZilla, Error: (string?)null);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: timeout");
                }
                catch (Exception ex)
                {
                    return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: {ex.Message}");
                }
            }).ToList();

            var pending = new List<Task<(bool Ok, int Index, ResolvedWebStream? Stream, int Height, bool IsZilla, string? Error)>>(tasks);
            var successes = new List<(int Index, ResolvedWebStream Stream, int Height, bool IsZilla)>();

            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var res = await finished;
                if (res.Ok && res.Stream is not null)
                {
                    var isHls = res.Stream.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                res.Stream.StreamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                res.Stream.StreamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase);

                    // Corte rápido: en modo 720p (bot) si hay 720p HLS se devuelve; en modo normal si hay >= 1080p HLS
                    if (prefer720p)
                    {
                        if (res.Height is >= 680 and <= 740 && isHls)
                        {
                            batchCts.Cancel();
                            return res.Stream;
                        }
                    }
                    else if (res.Height >= 1080 && isHls)
                    {
                        batchCts.Cancel();
                        return res.Stream;
                    }
                    successes.Add((res.Index, res.Stream, res.Height, res.IsZilla));
                }
                else if (!string.IsNullOrWhiteSpace(res.Error))
                {
                    errors.Add(res.Error);
                }
            }

            if (successes.Count > 0)
            {
                if (prefer720p)
                {
                    return successes
                        .OrderBy(s => s.Height is > 0 and <= 720 ? 0 : (s.Height > 720 ? 1 : 2))
                        .ThenByDescending(s => s.Height <= 720 ? s.Height : 0)
                        .ThenBy(s => s.Height > 720 ? s.Height : int.MaxValue)
                        .ThenByDescending(s => s.Stream.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                                s.Stream.StreamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                                s.Stream.StreamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(s => s.IsZilla ? 1 : 0)
                        .ThenBy(s => s.Index)
                        .First()
                        .Stream;
                }

                // Preferir mayor resolución, luego HLS (.m3u8) sobre MP4 directo, evitando zilla si hay alternativa
                return successes
                    .OrderByDescending(s => s.Height)
                    .ThenByDescending(s => s.Stream.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                            s.Stream.StreamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                            s.Stream.StreamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(s => s.IsZilla ? 1 : 0)
                    .ThenBy(s => s.Index)
                    .First()
                    .Stream;
            }
        }

        throw new InvalidOperationException(
            errors.Count > 0
                ? $"No se pudo extraer un stream directo de {sourceLabel} ({string.Join(" | ", errors.Take(3))})."
                : $"No se pudo extraer ningún stream compatible de {sourceLabel}.");
    }

    public async Task<List<ResolvedWebStream>> ResolveAllCandidatesAsync(
        IReadOnlyList<(string ServerName, string EmbedUrl, string Referer)> orderedCandidates,
        string sourceLabel,
        CancellationToken ct,
        bool prefer720p = false)
    {
        var valid = orderedCandidates.Where(c => !string.IsNullOrWhiteSpace(c.EmbedUrl)).Take(10).ToList();
        if (valid.Count == 0)
            throw new InvalidOperationException($"No se pudo extraer ningún stream compatible de {sourceLabel}.");

        var tasks = valid.Select(async (cand, idx) =>
        {
            try
            {
                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                itemCts.CancelAfter(TimeSpan.FromSeconds(15));
                var resolved = await TryExtractFromEmbedAsync(cand.ServerName, cand.EmbedUrl, cand.Referer, itemCts.Token);
                if (resolved is null)
                    return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: sin stream");

                var height = await ProbeMaxResolutionHeightAsync(resolved.StreamUrl, resolved.Referer, itemCts.Token);
                if (height < 0)
                    return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: stream vacío o HTML");

                var isZilla = cand.EmbedUrl.Contains("zilla", StringComparison.OrdinalIgnoreCase);
                return (Ok: true, Index: idx, Stream: (ResolvedWebStream?)resolved, Height: height, IsZilla: isZilla, Error: (string?)null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return (Ok: false, Index: idx, Stream: (ResolvedWebStream?)null, Height: 0, IsZilla: false, Error: $"{cand.ServerName}: {ex.Message}");
            }
        });

        var results = await Task.WhenAll(tasks);
        var successes = results
            .Where(r => r.Ok && r.Stream is not null)
            .Select(r => (r.Index, Stream: r.Stream!, r.Height, r.IsZilla))
            .ToList();

        if (successes.Count == 0)
        {
            var errors = results.Where(r => !string.IsNullOrWhiteSpace(r.Error)).Select(r => r.Error!).ToList();
            throw new InvalidOperationException(
                errors.Count > 0
                    ? $"No se pudo extraer un stream directo de {sourceLabel} ({string.Join(" | ", errors.Take(3))})."
                    : $"No se pudo extraer ningún stream compatible de {sourceLabel}.");
        }

        if (prefer720p)
        {
            return successes
                .OrderBy(s => s.Height is > 0 and <= 720 ? 0 : (s.Height > 720 ? 1 : 2))
                .ThenByDescending(s => s.Height <= 720 ? s.Height : 0)
                .ThenBy(s => s.Height > 720 ? s.Height : int.MaxValue)
                .ThenByDescending(s => s.Stream.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                        s.Stream.StreamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                        s.Stream.StreamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase))
                .ThenBy(s => s.IsZilla ? 1 : 0)
                .ThenBy(s => s.Index)
                .Select(s => s.Stream)
                .DistinctBy(s => s.StreamUrl, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return successes
            .OrderByDescending(s => s.Height)
            .ThenByDescending(s => s.Stream.StreamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                    s.Stream.StreamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                                    s.Stream.StreamUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase))
            .ThenBy(s => s.IsZilla ? 1 : 0)
            .ThenBy(s => s.Index)
            .Select(s => s.Stream)
            .DistinctBy(s => s.StreamUrl, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<int> ProbeMaxResolutionHeightAsync(string streamUrl, string? referer, CancellationToken ct)
    {
        if (streamUrl.Contains("2160p", StringComparison.OrdinalIgnoreCase) || streamUrl.Contains("4k", StringComparison.OrdinalIgnoreCase))
            return 2160;
        if (streamUrl.Contains("1080p", StringComparison.OrdinalIgnoreCase) || streamUrl.Contains("1080.", StringComparison.OrdinalIgnoreCase))
            return 1080;
        if (streamUrl.Contains("720p", StringComparison.OrdinalIgnoreCase) || streamUrl.Contains("720.", StringComparison.OrdinalIgnoreCase))
            return 720;
        if (streamUrl.Contains("480p", StringComparison.OrdinalIgnoreCase))
            return 480;

        if (!streamUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) &&
            !streamUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase))
        {
            // Para MP4 directos (ej. MP4Upload), estimar resolución por Content-Length vía HEAD
            try
            {
                using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headCts.CancelAfter(TimeSpan.FromSeconds(3));
                using var headReq = new HttpRequestMessage(HttpMethod.Head, streamUrl);
                headReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    headReq.Headers.TryAddWithoutValidation("Referer", referer);
                }
                using var headResp = await _http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
                var ctype = headResp.Content.Headers.ContentType?.MediaType ?? "";
                if (ctype.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                    ctype.Equals("application/json", StringComparison.OrdinalIgnoreCase))
                    return -1;
                var len = headResp.Content.Headers.ContentLength;
                if (len is > 0 and < 500_000) return -1;
                if (len >= 170_000_000) return 1080;
                if (len >= 80_000_000) return 720;
            }
            catch
            {
            }
            return 0;
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            var playlist = await GetHtmlAsync(streamUrl, referer ?? streamUrl, probeCts.Token);
            if (string.IsNullOrWhiteSpace(playlist)) return -1;

            if (!playlist.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(streamUrl, UriKind.Absolute, out var plUri))
            {
                string? firstSeg = null;
                var mapMatch = Regex.Match(playlist, @"#EXT-X-MAP:URI=""([^""]+)""", RegexOptions.IgnoreCase);
                if (mapMatch.Success)
                {
                    firstSeg = mapMatch.Groups[1].Value.Trim();
                }
                else
                {
                    firstSeg = playlist
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault(l => !l.StartsWith('#'));
                }

                if (!string.IsNullOrWhiteSpace(firstSeg) && Uri.TryCreate(plUri, firstSeg, out var segUri))
                {
                    using var segReq = new HttpRequestMessage(HttpMethod.Get, segUri);
                    segReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                    segReq.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
                    if (!string.IsNullOrWhiteSpace(referer ?? streamUrl))
                        segReq.Headers.TryAddWithoutValidation("Referer", referer ?? streamUrl);

                    using var segResp = await _http.SendAsync(segReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                    var segType = segResp.Content.Headers.ContentType?.MediaType ?? "";
                    if (!segResp.IsSuccessStatusCode || segType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                    {
                        return -1;
                    }
                }
            }

            var maxHeight = 0;
            foreach (Match m in HlsResolutionRegex().Matches(playlist))
            {
                if (int.TryParse(m.Groups[1].Value, out var h) && h > maxHeight)
                {
                    maxHeight = h;
                }
            }
            return maxHeight;
        }
        catch
        {
            return 0;
        }
    }

    [GeneratedRegex(@"RESOLUTION=\d+x(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex HlsResolutionRegex();

    private async Task<ResolvedWebStream?> TryExtractDirectStreamAsync(
        VideoServerCandidate candidate,
        string referer,
        CancellationToken ct)
    {
        var resolved = await TryExtractDirectStreamCoreAsync(candidate, referer, ct);
        if (resolved is null) return null;

        if (!await IsStreamReachableAsync(resolved.StreamUrl, resolved.Referer, ct))
        {
            return null;
        }
        return resolved;
    }

    private async Task<ResolvedWebStream?> TryExtractDirectStreamCoreAsync(
        VideoServerCandidate candidate,
        string referer,
        CancellationToken ct)
    {
        var embedUrl = candidate.CodeUrl.StartsWith("//", StringComparison.Ordinal)
            ? "https:" + candidate.CodeUrl
            : candidate.CodeUrl;

        if (embedUrl.Contains("embed-undef", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Si ya es un enlace directo .mp4 / .m3u8 o un endpoint HLS como player.zilla-networks.com/m3u8/...
        if (DirectMediaUrlRegex().IsMatch(embedUrl) ||
            embedUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase))
        {
            if (embedUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                embedUrl.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase))
            {
                if (await IsHlsPlayableAsync(embedUrl, referer, ct))
                {
                    return new ResolvedWebStream(embedUrl, candidate.Title, referer);
                }
                return null;
            }
            return new ResolvedWebStream(embedUrl, candidate.Title, referer);
        }

        var html = await GetHtmlAsync(embedUrl, referer, ct);

        // Si la respuesta ya es una playlist HLS (#EXTM3U)
        if (html.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            if (await IsHlsPlaylistPlayableAsync(html, embedUrl, referer, ct))
            {
                return new ResolvedWebStream(embedUrl, candidate.Title, referer);
            }
            return null;
        }

        // 0) MP4Upload: player.src({ type: "video/mp4", src: "..." }) o enlace directo en HTML (vjs10)
        if (candidate.Server.Contains("mp4upload", StringComparison.OrdinalIgnoreCase) ||
            embedUrl.Contains("mp4upload", StringComparison.OrdinalIgnoreCase))
        {
            var mp4Match = Mp4UploadSrcRegex().Match(html);
            if (mp4Match.Success)
            {
                var mp4Url = mp4Match.Groups[1].Value.Trim();
                return new ResolvedWebStream(mp4Url, "MP4Upload", "https://www.mp4upload.com/");
            }
            var mp4Generic = PickBestGenericStreamUrl(html);
            if (!string.IsNullOrWhiteSpace(mp4Generic))
            {
                return new ResolvedWebStream(mp4Generic, "MP4Upload", "https://www.mp4upload.com/");
            }
        }

        // 1) YourUpload
        if (candidate.Server.Contains("yourupload", StringComparison.OrdinalIgnoreCase) ||
            embedUrl.Contains("yourupload", StringComparison.OrdinalIgnoreCase))
        {
            var ogMatch = OgVideoRegex().Match(html);
            var fileMatch = JsFileUrlRegex().Match(html);
            var mediaUrl = ogMatch.Success ? ogMatch.Groups[1].Value : fileMatch.Success ? fileMatch.Groups[1].Value : null;
            if (!string.IsNullOrWhiteSpace(mediaUrl))
            {
                var decoded = WebUtility.HtmlDecode(mediaUrl).Trim();
                if (decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
                    !decoded.Contains("novideo.mp4", StringComparison.OrdinalIgnoreCase))
                {
                    return new ResolvedWebStream(decoded, "YourUpload", "https://www.yourupload.com/");
                }
            }
        }

        // 1b) Byse / byselapuix (API + AES-256-GCM)
        if (candidate.Server.Contains("byse", StringComparison.OrdinalIgnoreCase) ||
            embedUrl.Contains("byse", StringComparison.OrdinalIgnoreCase))
        {
            var byseResolved = await TryExtractByseAsync(embedUrl, ct);
            if (byseResolved is not null)
            {
                return byseResolved;
            }
        }

        // 2) VOE (seguir redirección JS si existe, formato clásico o JSON ofuscado)
        if (candidate.Server.Contains("voe", StringComparison.OrdinalIgnoreCase) ||
            embedUrl.Contains("voe.", StringComparison.OrdinalIgnoreCase))
        {
            var jsRedir = JsRedirectRegex().Match(html);
            if (jsRedir.Success)
            {
                embedUrl = jsRedir.Groups[1].Value;
                html = await GetHtmlAsync(embedUrl, referer, ct);
            }

            var voeJson = TryExtractVoeJsonStream(html, embedUrl);
            if (voeJson is not null)
            {
                return voeJson;
            }

            var hlsMatch = VoeHlsRegex().Match(html);
            if (hlsMatch.Success)
            {
                var raw = hlsMatch.Groups[1].Value;
                var decoded = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? raw
                    : TryDecodeBase64(raw);
                if (!string.IsNullOrWhiteSpace(decoded) && decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    return new ResolvedWebStream(decoded, "VOE", embedUrl);
                }
            }
        }

        // 3) Extracción genérica de .m3u8 / .mp4 en scripts del embed (incluyendo JS empaquetado p,a,c,k,e,d)
        var genericBest = PickBestGenericStreamUrl(html);
        if (!string.IsNullOrWhiteSpace(genericBest))
        {
            return new ResolvedWebStream(genericBest, candidate.Title, embedUrl);
        }

        var unpacked = TryUnpackDeanEdwards(html);
        if (!string.IsNullOrWhiteSpace(unpacked))
        {
            var unpackedBest = PickBestGenericStreamUrl(unpacked);
            if (!string.IsNullOrWhiteSpace(unpackedBest))
            {
                return new ResolvedWebStream(unpackedBest, candidate.Title, embedUrl);
            }
        }

        // 4) Respaldo con yt-dlp si está disponible
        var ytDlpUrl = await TryResolveWithYtDlpAsync(embedUrl, ct);
        if (!string.IsNullOrWhiteSpace(ytDlpUrl))
        {
            return new ResolvedWebStream(ytDlpUrl, $"{candidate.Title} (yt-dlp)", embedUrl);
        }

        return null;
    }

    private async Task<bool> IsHlsPlayableAsync(string m3u8Url, string referer, CancellationToken ct)
    {
        try
        {
            var playlist = await GetHtmlAsync(m3u8Url, referer, ct);
            return await IsHlsPlaylistPlayableAsync(playlist, m3u8Url, referer, ct);
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> IsHlsPlaylistPlayableAsync(string playlist, string baseM3u8Url, string referer, CancellationToken ct)
    {
        if (!playlist.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal)) return false;

        string? firstSegUrl = null;
        var mapMatch = HlsMapUriRegex().Match(playlist);
        if (mapMatch.Success)
        {
            firstSegUrl = mapMatch.Groups[1].Value.Trim();
        }
        else
        {
            foreach (var rawLine in playlist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('#')) continue;
                firstSegUrl = line;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(firstSegUrl)) return true;
        if (!firstSegUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(baseM3u8Url, UriKind.Absolute, out var baseUri) &&
            Uri.TryCreate(baseUri, firstSegUrl, out var absSeg))
        {
            firstSegUrl = absSeg.ToString();
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, firstSegUrl);
            req.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            req.Headers.TryAddWithoutValidation("Referer", referer);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 63);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string> GetHtmlAsync(string url, string? referer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        if (!string.IsNullOrWhiteSpace(referer))
        {
            req.Headers.TryAddWithoutValidation("Referer", referer);
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<string?> TryResolveWithYtDlpAsync(string embedUrl, CancellationToken ct)
    {
        var ytDlpExe = ResolveYtDlpPath();
        if (ytDlpExe is null) return null;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ytDlpExe,
                    Arguments = $"-g --no-warnings \"{embedUrl}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            proc.Start();
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(firstLine) && firstLine.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    return firstLine;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private async Task<ResolvedWebStream?> TryExtractByseAsync(string embedUrl, CancellationToken ct)
    {
        try
        {
            if (!Uri.TryCreate(embedUrl, UriKind.Absolute, out var uri)) return null;
            var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var code = segs.Length > 0 ? segs[^1] : null;
            if (string.IsNullOrWhiteSpace(code)) return null;

            var apiUrl = $"{uri.Scheme}://{uri.Authority}/api/videos/{code}";
            var jsonStr = await GetHtmlAsync(apiUrl, embedUrl, ct);
            using var doc = JsonDocument.Parse(jsonStr);
            if (!doc.RootElement.TryGetProperty("playback", out var pb)) return null;

            var ivB64 = pb.GetProperty("iv").GetString();
            var payloadB64 = pb.GetProperty("payload").GetString();
            var versionStr = pb.TryGetProperty("version", out var vEl) ? vEl.GetString() : "1";
            if (string.IsNullOrWhiteSpace(ivB64) || string.IsNullOrWhiteSpace(payloadB64)) return null;

            var keyParts = new List<string>();
            if (pb.TryGetProperty("key_parts", out var kpEl) && kpEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in kpEl.EnumerateArray())
                {
                    var s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) keyParts.Add(s);
                }
            }
            if (keyParts.Count == 0) return null;

            var selectedParts = new List<string>();
            if (int.TryParse(versionStr?.Trim(), out var ver) && ver is >= 1 and <= 20)
            {
                var idx1 = ver - 1;
                var idx2 = (31 - ver) - 1;
                if (idx1 >= 0 && idx1 < keyParts.Count && idx2 >= 0 && idx2 < keyParts.Count)
                {
                    selectedParts.Add(keyParts[idx1]);
                    selectedParts.Add(keyParts[idx2]);
                }
            }
            if (selectedParts.Count == 0) selectedParts.AddRange(keyParts);

            using var keyMs = new MemoryStream();
            foreach (var part in selectedParts)
            {
                var b = DecodeBase64Url(part);
                keyMs.Write(b, 0, b.Length);
            }

            var key = keyMs.ToArray();
            var iv = DecodeBase64Url(ivB64);
            var cipherAndTag = DecodeBase64Url(payloadB64);
            if (cipherAndTag.Length <= 16) return null;

            var cipherLen = cipherAndTag.Length - 16;
            var plaintext = new byte[cipherLen];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(iv, cipherAndTag.AsSpan(0, cipherLen), cipherAndTag.AsSpan(cipherLen, 16), plaintext);

            var decryptedJson = Encoding.UTF8.GetString(plaintext);
            using var decDoc = JsonDocument.Parse(decryptedJson);
            if (decDoc.RootElement.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
            {
                string? bestUrl = null;
                var bestScore = int.MinValue;
                foreach (var src in sourcesEl.EnumerateArray())
                {
                    if (src.TryGetProperty("url", out var urlEl))
                    {
                        var u = urlEl.GetString();
                        if (!string.IsNullOrWhiteSpace(u))
                        {
                            var label = src.TryGetProperty("label", out var lEl) ? lEl.GetString()
                                : src.TryGetProperty("quality", out var qEl) ? qEl.ToString()
                                : src.TryGetProperty("height", out var hEl) ? hEl.ToString()
                                : null;
                            var score = ScoreStreamQuality(u, label);
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestUrl = u;
                            }
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(bestUrl))
                {
                    return new ResolvedWebStream(bestUrl, "Byse", $"{uri.Scheme}://{uri.Authority}/");
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static ResolvedWebStream? TryExtractVoeJsonStream(string html, string referer)
    {
        try
        {
            var m = VoeJsonScriptRegex().Match(html);
            if (!m.Success) return null;

            var enc = m.Groups[1].Value;
            var rot = new StringBuilder(enc.Length);
            foreach (var c in enc)
            {
                if (c is >= 'a' and <= 'z') rot.Append((char)(((c - 'a' + 13) % 26) + 'a'));
                else if (c is >= 'A' and <= 'Z') rot.Append((char)(((c - 'A' + 13) % 26) + 'A'));
                else rot.Append(c);
            }

            var s = rot.ToString();
            string[] tokens = ["@$", "^^", "~@", "##", "?%", "!#", "#&", "*~", "!!", "%?"];
            foreach (var tok in tokens) s = s.Replace(tok, "_", StringComparison.Ordinal);
            s = s.Replace("_", string.Empty, StringComparison.Ordinal);

            var step1 = Encoding.UTF8.GetString(DecodeBase64Flexible(s));
            var shifted = new char[step1.Length];
            for (var i = 0; i < step1.Length; i++)
            {
                shifted[i] = (char)(step1[i] - 3);
            }
            Array.Reverse(shifted);
            var rev = new string(shifted);
            var json = Encoding.UTF8.GetString(DecodeBase64Flexible(rev));

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("source", out var srcEl))
            {
                var u = srcEl.GetString();
                if (!string.IsNullOrWhiteSpace(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new ResolvedWebStream(u, "VOE", referer);
            }
            if (doc.RootElement.TryGetProperty("direct_access_url", out var dauEl))
            {
                var u = dauEl.GetString();
                if (!string.IsNullOrWhiteSpace(u) && u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new ResolvedWebStream(u, "VOE", referer);
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? PickBestGenericStreamUrl(string content)
    {
        string? best = null;
        var bestScore = int.MinValue;
        foreach (Match m in GenericStreamSourceRegex().Matches(content))
        {
            var url = m.Groups[1].Value;
            if (string.IsNullOrWhiteSpace(url)) continue;
            var score = ScoreStreamQuality(url);
            if (score > bestScore)
            {
                bestScore = score;
                best = url;
            }
        }
        return best;
    }

    private static int ScoreStreamQuality(string url, string? label = null)
    {
        var text = string.IsNullOrWhiteSpace(label) ? url : $"{label} {url}";
        var score = 0;
        if (text.Contains("2160", StringComparison.OrdinalIgnoreCase) || text.Contains("4k", StringComparison.OrdinalIgnoreCase))
            score += 4000;
        else if (text.Contains("1080", StringComparison.OrdinalIgnoreCase))
            score += 3000;
        else if (text.Contains("720", StringComparison.OrdinalIgnoreCase))
            score += 2000;
        else if (text.Contains("480", StringComparison.OrdinalIgnoreCase))
            score += 1000;
        else if (text.Contains("360", StringComparison.OrdinalIgnoreCase))
            score += 500;
        else if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            score += 2500; // Master HLS suele incluir 1080p sin indicarlo en la URL

        if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
            score += 50;

        return score;
    }

    private static string? TryUnpackDeanEdwards(string html)
    {
        try
        {
            var m = PackedJsRegex().Match(html);
            if (!m.Success) return null;
            var p = m.Groups["p"].Value;
            var a = int.Parse(m.Groups["a"].Value);
            var c = int.Parse(m.Groups["c"].Value);
            var k = m.Groups["k"].Value.Split('|');

            string EncodeBase(int val, int radix)
            {
                const string chars = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
                if (val == 0) return "0";
                var sb = new StringBuilder();
                while (val > 0)
                {
                    sb.Insert(0, chars[val % radix]);
                    val /= radix;
                }
                return sb.ToString();
            }

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < c && i < k.Length; i++)
            {
                var key = EncodeBase(i, a);
                dict[key] = string.IsNullOrEmpty(k[i]) ? key : k[i];
            }

            return WordTokenRegex().Replace(p, match =>
                dict.TryGetValue(match.Value, out var rep) ? rep : match.Value);
        }
        catch
        {
            return null;
        }
    }

    private static byte[] DecodeBase64Url(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        var pad = (4 - (s.Length % 4)) % 4;
        if (pad > 0) s = s.PadRight(s.Length + pad, '=');
        return Convert.FromBase64String(s);
    }

    private static byte[] DecodeBase64Flexible(string input)
    {
        var pad = (4 - (input.Length % 4)) % 4;
        if (pad > 0) input = input.PadRight(input.Length + pad, '=');
        return Convert.FromBase64String(input);
    }

    private static string? ResolveYtDlpPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var local = Path.Combine(baseDir, "tools", "yt-dlp.exe");
        if (File.Exists(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "yt-dlp.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? TryDecodeBase64(string value)
    {
        try
        {
            var bytes = Convert.FromBase64String(value);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static string CombineUrl(string origin, string pathOrUrl)
    {
        if (pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return pathOrUrl;
        }
        if (pathOrUrl.StartsWith("//", StringComparison.Ordinal))
        {
            return "https:" + pathOrUrl;
        }
        return pathOrUrl.StartsWith('/') ? origin + pathOrUrl : $"{origin}/{pathOrUrl}";
    }

    private static string StripEpisodeSuffix(string title)
        => EpisodeSuffixRegex().Replace(title, string.Empty).Trim();

    private static string? ExtractEpisodeNumberTag(string capiText)
    {
        var m = DigitsRegex().Match(capiText);
        return m.Success ? $"Ep. {m.Value}" : null;
    }

    private sealed record AnimeSearchEntry(string Title, string Url, string? CoverUrl);
    private sealed record VideoServerCandidate(string Language, string Server, string Title, string CodeUrl);
    public sealed record ResolvedWebStream(string StreamUrl, string ServerName, string? Referer);

    [GeneratedRegex(@"<div\s+class=""Episode""[^>]*>\s*<a\s+href=""(?<href>[^""]+)""[^>]*>.*?<img[^>]+src=""(?<img>[^""]+)"".*?<h2\s+class=""Title""[^>]*>(?<title>[^<]+)</h2>.*?<p>[^<]*<span>(?<ep>[^<]*)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex WpEpisodeCardRegex();

    [GeneratedRegex(@"<a\s+title=""(?<title>[^""]+)""\s+href=""(?<href>https?://[^""]+/anime/[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex WpDirectoryLinkRegex();

    [GeneratedRegex(@"<script[^>]+class=""animeflv-episodes-data""[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex WpEpisodesDataRegex();

    [GeneratedRegex(@"class=""poster-image""[^>]*src=""([^""]+)""|<img[^>]+src=""([^""]+)""[^>]+class=""poster-image""", RegexOptions.IgnoreCase)]
    private static partial Regex WpAnimePosterRegex();

    [GeneratedRegex(@"<span\s+class=""tooltip-text""[^>]*>(?<server>[^<]+)</span>\s*<button[^>]+data-src=""(?<src>[^""]+)""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex WpServerButtonRegex();

    [GeneratedRegex(@"\s+Episodio\s+\d+(?:\.\d+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeSuffixRegex();

    [GeneratedRegex(@"<ul\s+class=""ListEpisodios[^""]*""[^>]*>.*?</ul>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LatestEpisodesBlockRegex();

    [GeneratedRegex(@"<a\s+href=""(?<href>/ver/[^""]+)""[^>]*>.*?<img[^>]+src=""(?<img>[^""]+)"".*?<span\s+class=""Capi""[^>]*>(?<capi>[^<]*)</span>.*?<strong\s+class=""Title""[^>]*>(?<title>[^<]+)</strong>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeCardRegex();

    [GeneratedRegex(@"<article\s+class=""Anime[^""]*""[^>]*>.*?<a\s+href=""(?<href>/anime/[^""]+)"".*?<img[^>]+src=""(?<img>[^""]+)"".*?<h3\s+class=""Title""[^>]*>(?<title>[^<]+)</h3>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SearchAnimeCardRegex();

    [GeneratedRegex(@"var\s+anime_info\s*=\s*(\[[^\]]+\])\s*;", RegexOptions.Singleline)]
    private static partial Regex AnimeInfoVarRegex();

    [GeneratedRegex(@"var\s+episodes\s*=\s*(\[\[.*?\]\])\s*;", RegexOptions.Singleline)]
    private static partial Regex EpisodesVarRegex();

    [GeneratedRegex(@"var\s+videos\s*=\s*(\{.*?\})\s*;", RegexOptions.Singleline)]
    private static partial Regex VideosJsonRegex();

    [GeneratedRegex(@"\.(m3u8|mp4)(\?|$)", RegexOptions.IgnoreCase)]
    private static partial Regex DirectMediaUrlRegex();

    [GeneratedRegex(@"<meta\s+property=""og:video""\s+content=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex OgVideoRegex();

    [GeneratedRegex(@"file\s*:\s*['""](https?://[^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex JsFileUrlRegex();

    [GeneratedRegex(@"['""]hls['""]\s*:\s*['""]([^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex VoeHlsRegex();

    [GeneratedRegex(@"<script[^>]*type=""application/json""[^>]*>\s*\[\s*""([^""]+)""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex VoeJsonScriptRegex();

    [GeneratedRegex(@"eval\(function\(p,a,c,k,e,[dr]\)\{.*?\}\('(?<p>.*?)',(?<a>\d+),(?<c>\d+),'(?<k>[^']+)'\.split\('\|'\)", RegexOptions.Singleline)]
    private static partial Regex PackedJsRegex();

    [GeneratedRegex(@"\b[0-9a-zA-Z]+\b")]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"(https?://[^/\s""'<>]+/[^\s""'<>]+\.(?:m3u8|mp4)(?:\?[^\s""'<>]*)?(?=[""'\s<>]|$))", RegexOptions.IgnoreCase)]
    private static partial Regex GenericStreamSourceRegex();

    private static readonly HttpClient StreamProbeHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        SslOptions = new System.Net.Security.SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, _, _, _) => true
        }
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static async Task<bool> IsStreamReachableAsync(string url, string? referer, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));

            var isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                        url.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
                        url.Contains(".urlset/", StringComparison.OrdinalIgnoreCase);

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            if (!isHls)
                req.Headers.TryAddWithoutValidation("Range", "bytes=0-1");
            if (!string.IsNullOrWhiteSpace(referer))
                req.Headers.TryAddWithoutValidation("Referer", referer);

            using var resp = await StreamProbeHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                return false;

            if (isHls)
            {
                var text = await resp.Content.ReadAsStringAsync(probeCts.Token);
                if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
                    return false;

                // Si es un master playlist, verificar también que la primera variante exista (no 404/403)
                var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
                foreach (var rawLine in text.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
                    var childUri = Uri.TryCreate(line, UriKind.Absolute, out var abs) ? abs : new Uri(baseUri, line);
                    using var childReq = new HttpRequestMessage(HttpMethod.Get, childUri);
                    childReq.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                    if (!string.IsNullOrWhiteSpace(referer))
                        childReq.Headers.TryAddWithoutValidation("Referer", referer);
                    using var childResp = await StreamProbeHttpClient.SendAsync(childReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                    return childResp.IsSuccessStatusCode;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex(@"player\.src\(\s*\{[^}]*?src\s*:\s*['""](https?://[^'""]+)['""]", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Mp4UploadSrcRegex();

    [GeneratedRegex(@"window\.location\.href\s*=\s*['""](https?://[^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex JsRedirectRegex();

    [GeneratedRegex(@"#EXT-X-MAP:URI=""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HlsMapUriRegex();

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex DigitsRegex();
}
