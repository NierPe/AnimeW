using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class AnimeAv1Service
{
    private readonly HttpClient _http;
    private readonly AnimeFlvService _extractor;
    private readonly SemaphoreSlim _cacheLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, List<CatalogItem> Items)> _letterCache = new(StringComparer.OrdinalIgnoreCase);
    private List<CatalogItem>? _fullCatalogCache;
    private DateTimeOffset _fullCatalogCacheAt = DateTimeOffset.MinValue;
    private bool _fullCatalogBuilding;

    public AnimeAv1Service(HttpClient http, AnimeFlvService extractor)
    {
        _http = http;
        _extractor = extractor;
    }

    public static bool IsAnimeAv1Uri(Uri uri)
        => uri.Host.Contains("animeav1", StringComparison.OrdinalIgnoreCase);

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
        var isCatalogPath = baseUri.AbsolutePath.Contains("/catalogo", StringComparison.OrdinalIgnoreCase);

        if (isCatalogPath || !string.IsNullOrWhiteSpace(cleanGenre) || !string.IsNullOrWhiteSpace(query) || safePage > 1)
        {
            var qs = new List<string>();
            if (!string.IsNullOrWhiteSpace(query)) qs.Add($"search={Uri.EscapeDataString(query)}");
            if (!string.IsNullOrWhiteSpace(cleanGenre)) qs.Add($"genre={Uri.EscapeDataString(cleanGenre)}");
            if (safePage > 1) qs.Add($"page={safePage}");
            var catalogUrl = qs.Count > 0 ? $"{origin}/catalogo?{string.Join("&", qs)}" : $"{origin}/catalogo";

            var html = await GetHtmlAsync(catalogUrl, origin, ct);
            var animeEntries = ParseCatalogAnimes(html, origin);

            if (!string.IsNullOrWhiteSpace(query))
            {
                var topAnimes = animeEntries.Take(12).ToList();
                var episodeLists = await Task.WhenAll(topAnimes.Select(a => SafeFetchAnimeEpisodesAsync((a.Title, a.Url, a.CoverUrl), origin, ct)));
                var episodeItems = new List<CatalogItem>();
                foreach (var list in episodeLists)
                {
                    episodeItems.AddRange(list);
                }

                return new CatalogResponse
                {
                    SourceUrl = catalogUrl,
                    SourceType = "animeav1",
                    FeedTitle = $"AnimeAV1 · \"{query}\"",
                    AppliedQuery = query,
                    Items = episodeItems
                };
            }

            var catalogItems = animeEntries.Select((e, idx) => ToCatalogItem(e, cleanGenre, safePage, idx)).ToList();

            return new CatalogResponse
            {
                SourceUrl = catalogUrl,
                SourceType = "animeav1",
                FeedTitle = !string.IsNullOrWhiteSpace(cleanGenre)
                    ? $"AnimeAV1 · Género: {cleanGenre}"
                    : $"AnimeAV1 · Catálogo (Pág. {safePage})",
                AppliedQuery = cleanGenre,
                Items = catalogItems
            };
        }

        var homeHtml = await GetHtmlAsync(origin, origin, ct);
        var latest = ParseLatestEpisodes(homeHtml, origin);

        return new CatalogResponse
        {
            SourceUrl = origin,
            SourceType = "animeav1",
            FeedTitle = "AnimeAV1 · Últimos Episodios",
            AppliedQuery = string.Empty,
            Items = latest
        };
    }

    public async Task<AnimeFlvService.ResolvedWebStream> ResolveEpisodeStreamAsync(string pageUrl, CancellationToken ct, bool prefer720p = false)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
        {
            throw new ArgumentException("URL de episodio de AnimeAV1 inválida.");
        }

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        var segments = pageUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && segments[0].Equals("media", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, segments[1], string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
            {
                throw new InvalidOperationException("No se encontraron episodios disponibles en AnimeAV1.");
            }
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var embedsBlockMatch = EmbedsBlockRegex().Match(html);
        var searchArea = embedsBlockMatch.Success ? embedsBlockMatch.Value : html;

        var candidates = new List<(string ServerName, string EmbedUrl, bool IsSub)>();
        var subMatch = SubEmbedsArrayRegex().Match(searchArea);
        var dubMatch = DubEmbedsArrayRegex().Match(searchArea);

        void CollectFrom(string block, bool isSub)
        {
            foreach (Match m in EmbedServerRegex().Matches(block))
            {
                var srv = m.Groups["server"].Value.Trim();
                var url = m.Groups["url"].Value.Trim();
                if (string.IsNullOrWhiteSpace(url) ||
                    AdBlockService.IsAdUrl(url) ||
                    url.Contains("embed-undef", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (srv.Contains("mega", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("1fichier", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("transfer", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("mediafire", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidates.Add((srv, url, isSub));
            }
        }

        if (subMatch.Success || dubMatch.Success)
        {
            if (subMatch.Success) CollectFrom(subMatch.Value, isSub: true);
            if (dubMatch.Success) CollectFrom(dubMatch.Value, isSub: false);
        }
        else
        {
            CollectFrom(searchArea, isSub: true);
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("No se encontraron servidores de video en AnimeAV1.");
        }

        var orderedCandidates = candidates
            .OrderByDescending(c => c.IsSub)
            .ThenBy(c => AnimeFlvService.GetServerOrderIndex(c.ServerName, c.EmbedUrl))
            .Select(c =>
            {
                var targetEmbed = c.EmbedUrl;
                var targetRef = pageUrl;
                var zillaMatch = ZillaPlayRegex().Match(c.EmbedUrl);
                if (zillaMatch.Success)
                {
                    targetEmbed = $"https://player.zilla-networks.com/m3u8/{zillaMatch.Groups[1].Value}";
                    targetRef = "https://player.zilla-networks.com/";
                }
                return (c.ServerName, targetEmbed, targetRef);
            })
            .ToList();

        return await _extractor.ResolveBestQualityFromCandidatesAsync(orderedCandidates, "AnimeAV1", ct, prefer720p);
    }

    public async Task<List<AnimeFlvService.ResolvedWebStream>> ResolveAllEpisodeStreamsAsync(string pageUrl, CancellationToken ct, bool prefer720p = false)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
            throw new ArgumentException("URL de episodio de AnimeAV1 inválida.");

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var html = await GetHtmlAsync(pageUrl, origin, ct);

        var segments = pageUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 2 && segments[0].Equals("media", StringComparison.OrdinalIgnoreCase))
        {
            var episodes = ParseEpisodesFromAnimePage(html, origin, segments[1], string.Empty, null);
            if (episodes.Count == 0 || string.IsNullOrWhiteSpace(episodes[0].WebStreamPageUrl))
                throw new InvalidOperationException("No se encontraron episodios disponibles en AnimeAV1.");
            pageUrl = episodes[0].WebStreamPageUrl!;
            html = await GetHtmlAsync(pageUrl, origin, ct);
        }

        var embedsBlockMatch = EmbedsBlockRegex().Match(html);
        var searchArea = embedsBlockMatch.Success ? embedsBlockMatch.Value : html;
        var candidates = new List<(string ServerName, string EmbedUrl, bool IsSub)>();
        var subMatch = SubEmbedsArrayRegex().Match(searchArea);
        var dubMatch = DubEmbedsArrayRegex().Match(searchArea);

        void CollectFrom(string block, bool isSub)
        {
            foreach (Match m in EmbedServerRegex().Matches(block))
            {
                var srv = m.Groups["server"].Value.Trim();
                var url = m.Groups["url"].Value.Trim();
                if (string.IsNullOrWhiteSpace(url) || AdBlockService.IsAdUrl(url) || url.Contains("embed-undef", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (srv.Contains("mega", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("1fichier", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("transfer", StringComparison.OrdinalIgnoreCase) ||
                    srv.Contains("mediafire", StringComparison.OrdinalIgnoreCase))
                    continue;
                candidates.Add((srv, url, isSub));
            }
        }

        if (subMatch.Success || dubMatch.Success)
        {
            if (subMatch.Success) CollectFrom(subMatch.Value, isSub: true);
            if (dubMatch.Success) CollectFrom(dubMatch.Value, isSub: false);
        }
        else
        {
            CollectFrom(searchArea, isSub: true);
        }

        if (candidates.Count == 0)
            throw new InvalidOperationException("No se encontraron servidores de video en AnimeAV1.");

        var orderedCandidates = candidates
            .OrderByDescending(c => c.IsSub)
            .ThenBy(c => AnimeFlvService.GetServerOrderIndex(c.ServerName, c.EmbedUrl))
            .Select(c =>
            {
                var targetEmbed = c.EmbedUrl;
                var targetRef = pageUrl;
                var zillaMatch = ZillaPlayRegex().Match(c.EmbedUrl);
                if (zillaMatch.Success)
                {
                    targetEmbed = $"https://player.zilla-networks.com/m3u8/{zillaMatch.Groups[1].Value}";
                    targetRef = "https://player.zilla-networks.com/";
                }
                return (c.ServerName, targetEmbed, targetRef);
            })
            .ToList();

        return await _extractor.ResolveAllCandidatesAsync(orderedCandidates, "AnimeAV1", ct, prefer720p);
    }

    public async Task<List<CatalogItem>> FetchEpisodesFromUrlAsync(
        string pageUrl,
        string? animeTitle,
        string? coverUrl,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var pageUri))
            return [];

        var origin = $"{pageUri.Scheme}://{pageUri.Authority}";
        var segments = pageUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !segments[0].Equals("media", StringComparison.OrdinalIgnoreCase))
            return [];

        var slug = segments[1];
        var seriesUrl = $"{origin}/media/{slug}";
        var html = await GetHtmlAsync(seriesUrl, origin, ct);
        return ParseEpisodesFromAnimePage(html, origin, slug, animeTitle ?? string.Empty, coverUrl);
    }

    private async Task<List<CatalogItem>> SafeFetchAnimeEpisodesAsync(
        (string Title, string Url, string? CoverUrl) anime,
        string origin,
        CancellationToken ct)
    {
        try
        {
            var html = await GetHtmlAsync(anime.Url, origin, ct);
            var slug = anime.Url.TrimEnd('/').Split('/').LastOrDefault() ?? string.Empty;
            return ParseEpisodesFromAnimePage(html, origin, slug, anime.Title, anime.CoverUrl);
        }
        catch
        {
            return [];
        }
    }

    private static List<CatalogItem> ParseEpisodesFromAnimePage(
        string html,
        string origin,
        string slug,
        string fallbackTitle,
        string? fallbackCover)
    {
        var title = fallbackTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            var h1 = H1TitleRegex().Match(html);
            if (h1.Success)
            {
                title = WebUtility.HtmlDecode(StripTags(h1.Groups[1].Value)).Trim();
            }
        }

        var total = 0;
        var countMatch = EpisodesCountRegex().Match(html);
        if (countMatch.Success)
        {
            int.TryParse(countMatch.Groups[1].Value, out total);
        }

        if (total <= 0)
        {
            var maxEp = 0;
            foreach (Match m in SeriesEpLinkRegex().Matches(html))
            {
                if (int.TryParse(m.Groups["ep"].Value, out var n) && n > maxEp)
                {
                    maxEp = n;
                }
            }
            total = maxEp;
        }

        if (total <= 0 || string.IsNullOrWhiteSpace(slug))
        {
            return [];
        }

        var cap = Math.Min(total, 5000);
        var items = new List<CatalogItem>(cap);
        for (var ep = total; ep >= total - cap + 1; ep--)
        {
            var epTag = $"Ep. {ep}";
            items.Add(new CatalogItem
            {
                Title = string.IsNullOrWhiteSpace(title) ? epTag : $"{title} — {epTag}",
                AnimeTitle = title,
                EpisodeTag = epTag,
                CoverImageUrl = fallbackCover,
                WebStreamPageUrl = $"{origin}/media/{slug}/{ep}",
                ReleaseGroup = "AnimeAV1",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-(total - ep)),
                PublishedDisplay = "AnimeAV1",
                IsRecent = true,
                Category = "AnimeAV1",
                PageOrder = total - ep
            });
        }

        return items;
    }

    private static List<CatalogItem> ParseLatestEpisodes(string html, string origin)
    {
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in HomeEpisodeArticleRegex().Matches(html))
        {
            var href = NormalizeUrl(m.Groups["href"].Value.Trim(), origin);
            if (!seen.Add(href)) continue;

            var cover = m.Groups["cover"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(cover))
            {
                cover = NormalizeUrl(cover, origin)
                    .Replace("/thumbnails/", "/covers/", StringComparison.OrdinalIgnoreCase);
            }
            var title = WebUtility.HtmlDecode(StripTags(m.Groups["title"].Value)).Trim();
            var ep = m.Groups["ep"].Value.Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;

            var epTag = !string.IsNullOrWhiteSpace(ep) ? $"Ep. {ep}" : null;
            items.Add(new CatalogItem
            {
                Title = !string.IsNullOrWhiteSpace(epTag) ? $"{title} — {epTag}" : title,
                AnimeTitle = title,
                EpisodeTag = epTag,
                CoverImageUrl = string.IsNullOrWhiteSpace(cover) ? null : cover,
                WebStreamPageUrl = href,
                ReleaseGroup = "AnimeAV1",
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-items.Count),
                PublishedDisplay = "Reciente · AnimeAV1",
                IsRecent = true,
                Category = "AnimeAV1",
                PageOrder = items.Count
            });
        }

        return items;
    }

    private sealed record CatalogAnimeEntry(string Title, string Url, string? CoverUrl, string? Synopsis, string? MediaType);

    private static CatalogItem ToCatalogItem(CatalogAnimeEntry e, string? cleanGenre, int page, int idx) => new()
    {
        Title = e.Title,
        AnimeTitle = e.Title,
        CoverImageUrl = e.CoverUrl,
        Synopsis = e.Synopsis,
        WebStreamPageUrl = e.Url,
        ReleaseGroup = string.IsNullOrWhiteSpace(e.MediaType) ? "AnimeAV1" : $"AnimeAV1 · {e.MediaType}",
        PublishedAt = DateTimeOffset.UtcNow.AddDays(-page).AddMinutes(-idx),
        PublishedDisplay = !string.IsNullOrWhiteSpace(cleanGenre) ? "Género · AnimeAV1" : "Catálogo · AnimeAV1",
        IsRecent = false,
        Category = "AnimeAV1",
        Genres = string.IsNullOrWhiteSpace(cleanGenre) ? [] : [cleanGenre],
        PageOrder = idx
    };

    public int FullCatalogCachedCount => _fullCatalogCache?.Count ?? 0;

    public async Task<List<CatalogItem>> FetchAlphabeticalAsync(
        Uri baseUri,
        string? letter,
        string? query,
        CancellationToken ct = default)
    {
        var origin = $"{baseUri.Scheme}://{baseUri.Authority}";
        var cleanQuery = query?.Trim() ?? string.Empty;
        var cleanLetter = letter?.Trim() ?? string.Empty;
        var isAll = string.IsNullOrWhiteSpace(cleanLetter) || cleanLetter.Equals("ALL", StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(cleanQuery))
        {
            if (!isAll)
            {
                var mappedLetter = cleanLetter == "#" ? "0-9" : cleanLetter[..1].ToUpperInvariant();
                if (_letterCache.TryGetValue(mappedLetter, out var cachedLetter) &&
                    cachedLetter.Items.Count > 0 &&
                    (DateTimeOffset.UtcNow - cachedLetter.CachedAt) < TimeSpan.FromMinutes(15))
                {
                    return cachedLetter.Items;
                }

                var letterUrl = $"{origin}/catalogo?letter={Uri.EscapeDataString(mappedLetter)}";
                var (letterItems, detectedMaxPage) = await FetchAllPagesWithMetaAsync(letterUrl, origin, maxCap: 500, concurrency: 4, ct);
                if (letterItems.Count > 0 && (detectedMaxPage <= 1 || letterItems.Count > 20))
                {
                    _letterCache[mappedLetter] = (DateTimeOffset.UtcNow, letterItems);
                }
                return letterItems;
            }

            await _cacheLock.WaitAsync(ct);
            try
            {
                if (_fullCatalogCache is { Count: > 0 } && (DateTimeOffset.UtcNow - _fullCatalogCacheAt) < TimeSpan.FromMinutes(15))
                {
                    return _fullCatalogCache;
                }

                var allItems = await FetchAllPagesForUrlAsync($"{origin}/catalogo", origin, maxCap: 60, concurrency: 6, ct);
                if (allItems.Count > 0)
                {
                    _fullCatalogCache = allItems;
                    _fullCatalogCacheAt = DateTimeOffset.UtcNow;

                    if (!_fullCatalogBuilding)
                    {
                        _fullCatalogBuilding = true;
                        // Completar el catálogo entero recorriendo todas las letras (0-9 y A-Z) en segundo plano
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using var bgCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                                var allLetters = new[] { "0-9" }.Concat("ABCDEFGHIJKLMNOPQRSTUVWXYZ".Select(c => c.ToString())).ToArray();
                                var merged = new List<CatalogItem>(allItems.Count * 3);
                                var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                                using var letterGate = new SemaphoreSlim(2, 2);
                                var letterTasks = allLetters.Select(async l =>
                                {
                                    await letterGate.WaitAsync(bgCts.Token);
                                    try
                                    {
                                        if (_letterCache.TryGetValue(l, out var cachedL) &&
                                            cachedL.Items.Count > 0 &&
                                            (DateTimeOffset.UtcNow - cachedL.CachedAt) < TimeSpan.FromMinutes(15))
                                        {
                                            return cachedL.Items;
                                        }
                                        var (itemsForL, maxP) = await FetchAllPagesWithMetaAsync(
                                            $"{origin}/catalogo?letter={Uri.EscapeDataString(l)}",
                                            origin,
                                            maxCap: 500,
                                            concurrency: 3,
                                            bgCts.Token);
                                        if (itemsForL.Count > 0 && (maxP <= 1 || itemsForL.Count > 20))
                                        {
                                            _letterCache[l] = (DateTimeOffset.UtcNow, itemsForL);
                                        }
                                        return itemsForL;
                                    }
                                    catch
                                    {
                                        return new List<CatalogItem>();
                                    }
                                    finally
                                    {
                                        letterGate.Release();
                                    }
                                });

                                var letterResults = await Task.WhenAll(letterTasks);
                                foreach (var list in letterResults)
                                {
                                    foreach (var item in list)
                                    {
                                        var key = item.WebStreamPageUrl ?? item.AnimeTitle ?? item.Title ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(key) && seenUrls.Add(key))
                                        {
                                            merged.Add(item);
                                        }
                                    }
                                }
                                foreach (var item in allItems)
                                {
                                    var key = item.WebStreamPageUrl ?? item.AnimeTitle ?? item.Title ?? string.Empty;
                                    if (!string.IsNullOrWhiteSpace(key) && seenUrls.Add(key))
                                    {
                                        merged.Add(item);
                                    }
                                }

                                if (merged.Count > allItems.Count)
                                {
                                    await _cacheLock.WaitAsync(CancellationToken.None);
                                    try
                                    {
                                        _fullCatalogCache = merged;
                                        _fullCatalogCacheAt = DateTimeOffset.UtcNow;
                                    }
                                    finally
                                    {
                                        _cacheLock.Release();
                                    }
                                }
                            }
                            catch
                            {
                            }
                            finally
                            {
                                _fullCatalogBuilding = false;
                            }
                        });
                    }
                }
                return allItems;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        var qs = new List<string>();
        if (!isAll)
        {
            var mappedLetter = cleanLetter == "#" ? "0-9" : cleanLetter[..1].ToUpperInvariant();
            qs.Add($"letter={Uri.EscapeDataString(mappedLetter)}");
        }
        if (!string.IsNullOrWhiteSpace(cleanQuery))
        {
            qs.Add($"search={Uri.EscapeDataString(cleanQuery)}");
        }

        var baseCatalogUrl = qs.Count > 0 ? $"{origin}/catalogo?{string.Join("&", qs)}" : $"{origin}/catalogo";
        return await FetchAllPagesForUrlAsync(baseCatalogUrl, origin, maxCap: 500, concurrency: 8, ct);
    }

    private async Task<List<CatalogItem>> FetchAllPagesForUrlAsync(
        string baseCatalogUrl,
        string origin,
        int maxCap,
        int concurrency,
        CancellationToken ct)
    {
        var (items, _) = await FetchAllPagesWithMetaAsync(baseCatalogUrl, origin, maxCap, concurrency, ct);
        return items;
    }

    private async Task<(List<CatalogItem> Items, int MaxPage)> FetchAllPagesWithMetaAsync(
        string baseCatalogUrl,
        string origin,
        int maxCap,
        int concurrency,
        CancellationToken ct)
    {
        var firstHtml = await GetHtmlAsync(baseCatalogUrl, origin, ct);
        var firstEntries = ParseCatalogAnimes(firstHtml, origin);

        var maxPage = 1;
        foreach (Match m in PageNumberRegex().Matches(firstHtml))
        {
            if (int.TryParse(m.Groups[1].Value, out var p) && p > maxPage)
            {
                maxPage = p;
            }
        }
        maxPage = Math.Min(maxPage, maxCap);

        var allEntries = new List<CatalogAnimeEntry>(firstEntries);
        if (maxPage > 1)
        {
            var sep = baseCatalogUrl.Contains('?') ? "&" : "?";
            using var gate = new SemaphoreSlim(concurrency, concurrency);
            var tasks = Enumerable.Range(2, maxPage - 1).Select(async p =>
            {
                try
                {
                    await gate.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return [];
                }
                try
                {
                    var pageUrl = $"{baseCatalogUrl}{sep}page={p}";
                    try
                    {
                        var pageHtml = await GetHtmlAsync(pageUrl, origin, ct);
                        return ParseCatalogAnimes(pageHtml, origin);
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(350, ct);
                        var retryHtml = await GetHtmlAsync(pageUrl, origin, ct);
                        return ParseCatalogAnimes(retryHtml, origin);
                    }
                }
                catch
                {
                    return [];
                }
                finally
                {
                    gate.Release();
                }
            });

            var pagesResults = await Task.WhenAll(tasks);
            foreach (var list in pagesResults)
            {
                allEntries.AddRange(list);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CatalogItem>(allEntries.Count);
        var idx = 0;
        foreach (var e in allEntries)
        {
            if (!seen.Add(e.Url)) continue;
            result.Add(ToCatalogItem(e, null, 1, idx++));
        }
        return (result, maxPage);
    }

    private static List<CatalogAnimeEntry> ParseCatalogAnimes(string html, string origin)
    {
        var list = new List<CatalogAnimeEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in CatalogArticleRegex().Matches(html))
        {
            var href = NormalizeUrl(m.Groups["href"].Value.Trim(), origin);
            if (!seen.Add(href)) continue;

            var cover = m.Groups["cover"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(cover))
            {
                cover = NormalizeUrl(cover, origin)
                    .Replace("/thumbnails/", "/covers/", StringComparison.OrdinalIgnoreCase);
            }

            var title = WebUtility.HtmlDecode(m.Groups["alt"].Value).Trim();
            title = Regex.Replace(title, @"^Portada de\s+", "", RegexOptions.IgnoreCase).Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;

            var block = m.Value;
            string? synopsis = null;
            var synMatch = CatalogSynopsisRegex().Match(block);
            if (synMatch.Success)
            {
                var rawSyn = WebUtility.HtmlDecode(StripTags(synMatch.Groups[1].Value)).Trim();
                if (!string.IsNullOrWhiteSpace(rawSyn)) synopsis = rawSyn;
            }

            string? mediaType = null;
            var typeMatch = CatalogMediaTypeRegex().Match(block);
            if (typeMatch.Success)
            {
                var rawType = WebUtility.HtmlDecode(StripTags(typeMatch.Groups[1].Value)).Trim();
                if (!string.IsNullOrWhiteSpace(rawType)) mediaType = rawType;
            }

            list.Add(new CatalogAnimeEntry(title, href, string.IsNullOrWhiteSpace(cover) ? null : cover, synopsis, mediaType));
        }

        return list;
    }

    private async Task<string> GetHtmlAsync(string url, string referer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        req.Headers.TryAddWithoutValidation("Referer", referer);

        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string NormalizeUrl(string raw, string origin)
    {
        if (raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return raw;
        if (raw.StartsWith('/')) return $"{origin}{raw}";
        return $"{origin}/{raw}";
    }

    private static string StripTags(string html)
        => Regex.Replace(html, "<[^>]+>", " ");

    [GeneratedRegex(@"embeds\s*:\s*\{.*?\}(?=,\s*downloads\s*:|\s*\})", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex EmbedsBlockRegex();

    [GeneratedRegex(@"SUB\s*:\s*\[.*?\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SubEmbedsArrayRegex();

    [GeneratedRegex(@"DUB\s*:\s*\[.*?\]", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DubEmbedsArrayRegex();

    [GeneratedRegex(@"\{server:""(?<server>[^""]+)"",url:""(?<url>https?://[^""]+)""\}", RegexOptions.IgnoreCase)]
    private static partial Regex EmbedServerRegex();

    [GeneratedRegex(@"player\.zilla-networks\.com/play/([a-zA-Z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ZillaPlayRegex();

    [GeneratedRegex(@"episodesCount\s*:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodesCountRegex();

    [GeneratedRegex(@"href=[""']/media/[^""']+/(?<ep>\d+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesEpLinkRegex();

    [GeneratedRegex(@"<h1[^>]*>(.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex H1TitleRegex();

    [GeneratedRegex(@"<article[^>]*>.*?<img[^>]+src=""(?<cover>[^""]+)""[^>]*>.*?Episodio\s*<span[^>]*>(?<ep>\d+)</span>.*?<header[^>]*>.*?<div[^>]*>(?<title>.*?)</div>.*?</header>.*?href=""(?<href>/media/[^""]+/\d+)""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HomeEpisodeArticleRegex();

    [GeneratedRegex(@"<article[^>]*>.*?<img[^>]+src=""(?<cover>[^""]+)""[^>]*alt=""(?<alt>[^""]+)"".*?href=""(?<href>/media/[^""/]+)"".*?</article>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CatalogArticleRegex();

    [GeneratedRegex(@"[?&]page=(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex PageNumberRegex();

    [GeneratedRegex(@"<p[^>]*class=""[^""]*line-clamp-6[^""]*""[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CatalogSynopsisRegex();

    [GeneratedRegex(@"<div[^>]*class=""[^""]*text-subs[^""]*""[^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex CatalogMediaTypeRegex();
}
