using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using AnimeW.Models;

namespace AnimeW.Services;

public sealed partial class FeedDiscoveryService
{
    private static readonly Dictionary<string, string[]> AnimeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["boku no hero"] = ["boku no hero", "my hero academia"],
        ["my hero academia"] = ["my hero academia", "boku no hero"],
        ["bnha"] = ["boku no hero", "my hero academia"],
        ["mha"] = ["my hero academia", "boku no hero"],
        ["bleach"] = ["bleach"],
        ["shingeki"] = ["shingeki no kyojin", "attack on titan"],
        ["shingeki no kyojin"] = ["shingeki no kyojin", "attack on titan"],
        ["attack on titan"] = ["attack on titan", "shingeki no kyojin"],
        ["kimetsu"] = ["kimetsu no yaiba", "demon slayer"],
        ["kimetsu no yaiba"] = ["kimetsu no yaiba", "demon slayer"],
        ["demon slayer"] = ["demon slayer", "kimetsu no yaiba"],
        ["jujutsu"] = ["jujutsu kaisen"],
        ["jjk"] = ["jujutsu kaisen"],
        ["one piece"] = ["one piece"],
        ["dandadan"] = ["dan da dan", "dandadan"],
        ["dan da dan"] = ["dan da dan", "dandadan"],
        ["frieren"] = ["frieren", "sousou no frieren"],
        ["solo leveling"] = ["solo leveling", "ore dake level up"],
        ["chainsaw"] = ["chainsaw man"],
        ["blue lock"] = ["blue lock"],
        ["kusuriya"] = ["kusuriya no hitorigoto", "apothecary diaries"],
        ["oshi no ko"] = ["oshi no ko"],
        ["oshinoko"] = ["oshi no ko"],
        ["re zero"] = ["re zero", "re:zero"],
        ["rezero"] = ["re zero", "re:zero"],
        ["sakamoto"] = ["sakamoto days"],
        ["naruto"] = ["naruto"],
        ["dragon ball"] = ["dragon ball"]
    };

    private static readonly HashSet<string> LightweightKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "x265", "hevc", "h265", "h.265", "av1", "ligero", "light"
    };

    private readonly HttpClient _http;
    private readonly AnimeFlvService _animeFlv;
    private readonly TioAnimeService _tioAnime;
    private readonly BiblioKudoService _biblioKudo;
    private readonly JkAnimeService _jkAnime;
    private readonly MonosChinosService _monosChinos;
    private readonly AnimeAv1Service _animeAv1;
    private readonly TelegramService? _telegram;
    private readonly ModularScraperService? _modularScrapers;

    public FeedDiscoveryService(HttpClient http, TelegramService? telegram = null, ModularScraperService? modularScrapers = null)
    {
        _http = http;
        _telegram = telegram;
        _modularScrapers = modularScrapers;
        _animeFlv = new AnimeFlvService(http);
        _tioAnime = new TioAnimeService(http, _animeFlv);
        _biblioKudo = new BiblioKudoService(http, _animeFlv);
        _jkAnime = new JkAnimeService(http, _animeFlv);
        _monosChinos = new MonosChinosService(http, _animeFlv);
        _animeAv1 = new AnimeAv1Service(http, _animeFlv);
    }

    public AnimeAv1Service AnimeAv1 => _animeAv1;

    public Task FillMissingCoversAsync(IEnumerable<CatalogItem> items, CancellationToken ct = default)
        => _animeFlv.FillMissingCoversAsync(items, ct);

    public async Task<List<CatalogItem>> FetchAnimeEpisodesFastAsync(
        string? webStreamPageUrl,
        string? sourceUrl,
        string? animeTitle,
        string? coverUrl,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(webStreamPageUrl) &&
            Uri.TryCreate(webStreamPageUrl, UriKind.Absolute, out var pageUri) &&
            pageUri.Host.Contains("animeav1", StringComparison.OrdinalIgnoreCase))
        {
            var direct = await _animeAv1.FetchEpisodesFromUrlAsync(webStreamPageUrl!, animeTitle, coverUrl, ct);
            if (direct.Count > 0) return direct;
        }

        if (string.IsNullOrWhiteSpace(sourceUrl) || string.IsNullOrWhiteSpace(animeTitle))
            return [];

        var resp = await FetchCatalogAsync(sourceUrl, animeTitle, forceLightweight: true, sortMode: "recent", genre: null, page: 1, ct: ct);
        return resp.Items;
    }

    public async Task<CatalogResponse> FetchCatalogAsync(
        string rawSourceUrl,
        string? rawSearchQuery = null,
        bool forceLightweight = false,
        string? sortMode = "recent",
        string? genre = null,
        int page = 1,
        CancellationToken ct = default)
    {
        var input = rawSourceUrl.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("Primero configura la URL de la web o feed RSS en ⚙ Opciones.");
        }

        // 1) Enlace Magnet directo
        if (input.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            var title = ExtractMagnetDisplayName(input) ?? "Enlace Magnet directo";
            var now = DateTimeOffset.UtcNow;
            var (isLight, codecBadge) = DetectCodecMetadata(title);
            return new CatalogResponse
            {
                SourceUrl = input,
                SourceType = "magnet",
                FeedTitle = "Enlace Magnet Directo",
                Items =
                [
                    new CatalogItem
                    {
                        Title = title,
                        MagnetUri = input,
                        InfoHash = ExtractInfoHash(input),
                        PublishedAt = now,
                        PublishedDisplay = "Ahora mismo",
                        IsRecent = true,
                        IsLightweight = isLight,
                        CodecBadge = codecBadge,
                        Category = "Magnet"
                    }
                ]
            };
        }

        // 1b) Fuente de Telegram (ID numérico, tg://, @username o t.me/...)
        if (TelegramService.IsTelegramSource(input))
        {
            if (_telegram is null)
                throw new InvalidOperationException("El servicio de Telegram no está inicializado.");

            return await _telegram.FetchCatalogAsync(input, rawSearchQuery, page, ct);
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out var baseUri) &&
            !Uri.TryCreate("https://" + input, UriKind.Absolute, out baseUri))
        {
            throw new ArgumentException("La dirección configurada en Opciones no tiene un formato de URL válido.");
        }

        if (_modularScrapers?.TryMatch(baseUri) is { } modularDef)
        {
            return await _modularScrapers.FetchCatalogAsync(modularDef, baseUri, rawSearchQuery, genre, page, ct);
        }

        if (AnimeFlvService.IsAnimeFlvUri(baseUri))
        {
            return await _animeFlv.FetchCatalogAsync(baseUri, rawSearchQuery, genre, page, ct);
        }

        if (TioAnimeService.IsTioAnimeUri(baseUri))
        {
            return await _tioAnime.FetchCatalogAsync(baseUri, rawSearchQuery, genre, page, ct);
        }

        if (BiblioKudoService.IsBiblioKudoUri(baseUri))
        {
            return await _biblioKudo.FetchCatalogAsync(baseUri, rawSearchQuery, page, ct);
        }

        if (JkAnimeService.IsJkAnimeUri(baseUri))
        {
            return await _jkAnime.FetchCatalogAsync(baseUri, rawSearchQuery, genre, page, ct);
        }

        if (MonosChinosService.IsMonosChinosUri(baseUri))
        {
            return await _monosChinos.FetchCatalogAsync(baseUri, rawSearchQuery, genre, page, ct);
        }

        if (AnimeAv1Service.IsAnimeAv1Uri(baseUri))
        {
            return await _animeAv1.FetchCatalogAsync(baseUri, rawSearchQuery, genre, page, ct);
        }

        // 2) URL directa a archivo .torrent
        if (baseUri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Uri.UnescapeDataString(System.IO.Path.GetFileNameWithoutExtension(baseUri.AbsolutePath));
            var now = DateTimeOffset.UtcNow;
            var cleanTitle = string.IsNullOrWhiteSpace(fileName) ? "Video Torrent" : fileName;
            var (isLight, codecBadge) = DetectCodecMetadata(cleanTitle);
            return new CatalogResponse
            {
                SourceUrl = baseUri.ToString(),
                SourceType = "torrent",
                FeedTitle = "Archivo Torrent Directo",
                Items =
                [
                    new CatalogItem
                    {
                        Title = cleanTitle,
                        TorrentUrl = baseUri.ToString(),
                        PublishedAt = now,
                        PublishedDisplay = "Ahora mismo",
                        IsRecent = true,
                        IsLightweight = isLight,
                        CodecBadge = codecBadge,
                        Category = "Torrent"
                    }
                ]
            };
        }

        var prioritizeRecent = !string.Equals(sortMode, "seeders", StringComparison.OrdinalIgnoreCase);
        var parsedQuery = ParseSearchIntent(rawSearchQuery, forceLightweight);

        // Sin búsqueda personalizada: cargar fuente base priorizando subidas recientes
        if (string.IsNullOrWhiteSpace(parsedQuery.CoreTitle) && !parsedQuery.LightweightRequested)
        {
            var targetUri = NormalizeSourceSortUri(baseUri, null, prioritizeRecent);
            var baseCatalog = await FetchSingleUrlCatalogAsync(targetUri, ct);
            baseCatalog.Items = SortCatalogItems(baseCatalog.Items, prioritizeRecent, lightweightMode: false);
            return baseCatalog;
        }

        // Búsqueda inteligente: expandir alias (ej. "boku no hero" -> ["boku no hero", "my hero academia"])
        // y si el usuario puso "x265" al final (o activó Modo Ligero), consultar tanto x265 como HEVC en paralelo
        var remoteQueries = BuildRemoteSearchQueries(parsedQuery);
        var targetUris = remoteQueries
            .Select(q => NormalizeSourceSortUri(baseUri, q, prioritizeRecent))
            .DistinctBy(u => u.ToString(), StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        var tasks = targetUris.Select(u => SafeFetchSingleCatalogAsync(u, ct)).ToArray();
        var responses = await Task.WhenAll(tasks);

        var merged = new List<CatalogItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var feedTitle = baseUri.Host;
        var sourceType = "web";

        foreach (var r in responses)
        {
            if (r is null) continue;
            if (!string.IsNullOrWhiteSpace(r.FeedTitle)) feedTitle = r.FeedTitle;
            sourceType = r.SourceType;

            foreach (var item in r.Items)
            {
                var key = item.InfoHash ?? item.TorrentUrl ?? item.MagnetUri ?? item.Title;
                if (seen.Add(key))
                {
                    merged.Add(item);
                }
            }
        }

        // Si la web no soportaba parámetro ?q= y devolvió el listado general, o para depurar coincidencias exactas:
        var filtered = FilterItemsByIntent(merged, parsedQuery);

        // Si pidieron x265 con consultas específicas y la fuente solo tenía etiquetas en general, probar consulta amplia filtrada
        if (filtered.Count == 0 && !string.IsNullOrWhiteSpace(parsedQuery.CoreTitle) && parsedQuery.LightweightRequested)
        {
            var broadUri = NormalizeSourceSortUri(baseUri, parsedQuery.Aliases[0], prioritizeRecent);
            var broadResp = await SafeFetchSingleCatalogAsync(broadUri, ct);
            if (broadResp is not null)
            {
                filtered = FilterItemsByIntent(broadResp.Items, parsedQuery);
            }
        }

        var sorted = SortCatalogItems(filtered, prioritizeRecent, parsedQuery.LightweightRequested);

        var displayHeading = !string.IsNullOrWhiteSpace(parsedQuery.CoreTitle)
            ? parsedQuery.LightweightRequested
                ? $"Resultados para \"{parsedQuery.CoreTitle}\" · Ligero (x265 / HEVC)"
                : $"Resultados para \"{parsedQuery.CoreTitle}\""
            : parsedQuery.LightweightRequested
                ? $"{feedTitle} · Solo versiones ligeras (x265 / HEVC)"
                : feedTitle;

        return new CatalogResponse
        {
            SourceUrl = baseUri.ToString(),
            SourceType = sourceType,
            FeedTitle = displayHeading,
            AppliedQuery = rawSearchQuery?.Trim() ?? string.Empty,
            LightweightMode = parsedQuery.LightweightRequested,
            Items = sorted
        };
    }

    private sealed record SearchIntent(
        string CoreTitle,
        string[] Aliases,
        string? ResolutionToken,
        bool LightweightRequested);

    private static SearchIntent ParseSearchIntent(string? rawQuery, bool forceLightweight)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return new SearchIntent(string.Empty, [], null, forceLightweight);
        }

        var normalized = NormalizeForTokens(rawQuery);
        var rawTokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var lightDetected = forceLightweight;
        string? resolution = null;
        var titleTokens = new List<string>();

        foreach (var tok in rawTokens)
        {
            if (LightweightKeywords.Contains(tok))
            {
                lightDetected = true;
                continue;
            }

            if (tok is "1080p" or "720p" or "2160p" or "4k" or "480p")
            {
                resolution = tok == "4k" ? "2160p" : tok;
                continue;
            }

            titleTokens.Add(tok);
        }

        var coreTitle = string.Join(' ', titleTokens).Trim();
        if (string.IsNullOrWhiteSpace(coreTitle))
        {
            return new SearchIntent(string.Empty, [], resolution, lightDetected);
        }

        // Buscar coincidencias en diccionario de alias de anime (ej. "boku no hero", "bleach", "shingeki")
        string[] aliases = [coreTitle];
        if (AnimeAliases.TryGetValue(coreTitle, out var mappedAliases))
        {
            aliases = mappedAliases;
        }
        else
        {
            foreach (var kv in AnimeAliases)
            {
                if (coreTitle.StartsWith(kv.Key + " ", StringComparison.OrdinalIgnoreCase))
                {
                    var suffix = coreTitle[kv.Key.Length..].Trim();
                    aliases = kv.Value.Select(a => $"{a} {suffix}".Trim()).ToArray();
                    break;
                }
            }
        }

        return new SearchIntent(coreTitle, aliases, resolution, lightDetected);
    }

    private static List<string> BuildRemoteSearchQueries(SearchIntent intent)
    {
        var list = new List<string>();
        var resPart = intent.ResolutionToken is not null ? $" {intent.ResolutionToken}" : string.Empty;

        if (string.IsNullOrWhiteSpace(intent.CoreTitle))
        {
            if (intent.LightweightRequested)
            {
                list.Add($"x265{resPart}".Trim());
                list.Add($"HEVC{resPart}".Trim());
            }
            return list;
        }

        if (intent.LightweightRequested)
        {
            // Consultar tanto x265 como HEVC porque distintos fansubs/encoders usan una u otra etiqueta
            var primary = intent.Aliases[0];
            list.Add($"{primary}{resPart} x265".Trim());
            list.Add($"{primary}{resPart} HEVC".Trim());
            if (intent.Aliases.Length > 1)
            {
                list.Add($"{intent.Aliases[1]}{resPart} x265".Trim());
            }
        }
        else
        {
            foreach (var alias in intent.Aliases.Take(2))
            {
                list.Add($"{alias}{resPart}".Trim());
            }
        }

        return list;
    }

    private static List<CatalogItem> FilterItemsByIntent(List<CatalogItem> items, SearchIntent intent)
    {
        var results = new List<CatalogItem>(items.Count);

        foreach (var item in items)
        {
            var normTitle = NormalizeForTokens(item.Title);

            if (intent.LightweightRequested && !item.IsLightweight)
            {
                continue;
            }

            if (intent.ResolutionToken is not null)
            {
                var matchesRes = intent.ResolutionToken == "2160p"
                    ? normTitle.Contains("2160p") || normTitle.Contains("4k")
                    : normTitle.Contains(intent.ResolutionToken);
                if (!matchesRes) continue;
            }

            if (intent.Aliases.Length > 0)
            {
                var matchesAnyAlias = intent.Aliases.Any(alias => MatchesAllWords(normTitle, alias));
                if (!matchesAnyAlias) continue;
            }

            results.Add(item);
        }

        return results;
    }

    private static bool MatchesAllWords(string normalizedTitle, string aliasPhrase)
    {
        var titleWords = normalizedTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var queryWords = NormalizeForTokens(aliasPhrase).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        foreach (var qw in queryWords)
        {
            if (qw.Length <= 2)
            {
                // Palabras cortas como "no" deben coincidir o estar presentes como token
                if (!titleWords.Any(tw => tw.Equals(qw, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            else
            {
                if (!titleWords.Any(tw => tw.Contains(qw, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
        }

        return true;
    }

    private static Uri NormalizeSourceSortUri(Uri baseUri, string? newSearchQuery, bool prioritizeRecent)
    {
        var ub = new UriBuilder(baseUri);
        var qs = HttpUtility.ParseQueryString(ub.Query);

        if (newSearchQuery is not null)
        {
            // Detectar el nombre del parámetro de búsqueda usado por la web o usar 'q' por defecto
            string searchParam = "q";
            foreach (var candidate in new[] { "q", "query", "search", "term" })
            {
                if (qs[candidate] is not null)
                {
                    searchParam = candidate;
                    break;
                }
            }
            qs[searchParam] = newSearchQuery;
        }

        // Si priorizamos los archivos más recientes, quitamos ordenamientos forzados por seeders históricos
        // para que el índice devuelva primero las subidas nuevas de hoy/esta semana.
        if (prioritizeRecent)
        {
            var sortVal = qs["s"] ?? qs["sort"];
            if (string.Equals(sortVal, "seeders", StringComparison.OrdinalIgnoreCase))
            {
                qs.Remove("s");
                qs.Remove("o");
            }
        }

        ub.Query = qs.ToString() ?? string.Empty;
        return ub.Uri;
    }

    private async Task<CatalogResponse?> SafeFetchSingleCatalogAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            return await FetchSingleUrlCatalogAsync(uri, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<CatalogResponse> FetchSingleUrlCatalogAsync(Uri targetUri, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, targetUri);
        req.Headers.TryAddWithoutValidation("Accept", "application/rss+xml, application/atom+xml, application/xml, text/xml, text/html;q=0.9, */*;q=0.8");
        req.Headers.TryAddWithoutValidation("Accept-Language", "es-ES,es;q=0.9,en;q=0.8");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var body = await resp.Content.ReadAsStringAsync(ct);
        var trimmed = body.TrimStart();

        if (contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("rss", StringComparison.OrdinalIgnoreCase) ||
            contentType.Contains("atom", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<rss", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("<feed", StringComparison.OrdinalIgnoreCase))
        {
            return ParseXmlFeed(body, targetUri);
        }

        return await ParseHtmlPageOrLinkedFeedAsync(body, targetUri, ct);
    }

    private CatalogResponse ParseXmlFeed(string xml, Uri baseUri)
    {
        var doc = XDocument.Parse(xml, LoadOptions.None);
        var root = doc.Root ?? throw new InvalidOperationException("El documento XML está vacío.");

        var feedTitle = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "title")?.Value?.Trim()
                        ?? baseUri.Host;

        var rawEntries = root.Descendants()
            .Where(e => e.Name.LocalName.Equals("item", StringComparison.OrdinalIgnoreCase) ||
                        e.Name.LocalName.Equals("entry", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var items = new List<CatalogItem>(rawEntries.Count);
        var order = 0;

        foreach (var entry in rawEntries)
        {
            var title = GetFirstElementValue(entry, "title") ?? $"Subida #{order + 1}";
            title = CleanText(WebUtility.HtmlDecode(title));

            string? magnetUri = null;
            string? torrentUrl = null;
            string? infoHash = null;
            long? sizeBytes = null;
            string? sizeText = null;
            int? seeders = null;
            int? leechers = null;
            string? category = GetFirstElementValue(entry, "category");

            foreach (var el in entry.Descendants())
            {
                var local = el.Name.LocalName.ToLowerInvariant();
                var val = el.Value.Trim();

                if (local is "enclosure" or "peerlink" or "content")
                {
                    var encUrl = el.Attribute("url")?.Value?.Trim() ?? el.Attribute("href")?.Value?.Trim();
                    var encLen = el.Attribute("length")?.Value?.Trim() ?? el.Attribute("fileSize")?.Value?.Trim();
                    if (long.TryParse(encLen, out var parsedLen) && parsedLen > 0)
                    {
                        sizeBytes ??= parsedLen;
                    }

                    AssignLinkCandidate(encUrl, baseUri, ref magnetUri, ref torrentUrl);
                }
                else if (local is "link" or "guid" or "id")
                {
                    var href = el.Attribute("href")?.Value?.Trim();
                    AssignLinkCandidate(!string.IsNullOrWhiteSpace(href) ? href : val, baseUri, ref magnetUri, ref torrentUrl);
                }
                else if (local is "magneturi" or "magnet")
                {
                    AssignLinkCandidate(val, baseUri, ref magnetUri, ref torrentUrl);
                }
                else if (local is "infohash" or "hash")
                {
                    if (HexHashRegex().IsMatch(val))
                    {
                        infoHash = val.ToLowerInvariant();
                    }
                }
                else if (local is "size" or "contentlength")
                {
                    if (long.TryParse(val, out var b) && b > 0)
                    {
                        sizeBytes = b;
                    }
                    else if (!string.IsNullOrWhiteSpace(val))
                    {
                        sizeText = val;
                    }
                }
                else if (local is "seeders" or "seeds")
                {
                    if (int.TryParse(val, out var s)) seeders = s;
                }
                else if (local is "leechers" or "peers")
                {
                    if (int.TryParse(val, out var l)) leechers ??= l;
                }
                else if (local == "attr")
                {
                    var attrName = el.Attribute("name")?.Value?.ToLowerInvariant();
                    var attrVal = el.Attribute("value")?.Value?.Trim();
                    if (!string.IsNullOrWhiteSpace(attrVal))
                    {
                        switch (attrName)
                        {
                            case "magneturl":
                                AssignLinkCandidate(attrVal, baseUri, ref magnetUri, ref torrentUrl);
                                break;
                            case "infohash":
                                infoHash = attrVal;
                                break;
                            case "seeders":
                                if (int.TryParse(attrVal, out var ts)) seeders = ts;
                                break;
                            case "peers":
                                if (int.TryParse(attrVal, out var tp)) leechers ??= tp;
                                break;
                            case "size":
                                if (long.TryParse(attrVal, out var tsz)) sizeBytes = tsz;
                                break;
                        }
                    }
                }
            }

            var desc = GetFirstElementValue(entry, "description") ?? GetFirstElementValue(entry, "summary") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                var decodedDesc = WebUtility.HtmlDecode(desc);
                if (magnetUri is null)
                {
                    var mMatch = MagnetInTextRegex().Match(decodedDesc);
                    if (mMatch.Success) magnetUri = mMatch.Value;
                }

                if (sizeText is null && sizeBytes is null)
                {
                    var szMatch = HumanSizeRegex().Match(decodedDesc);
                    if (szMatch.Success) sizeText = szMatch.Value;
                }

                if (seeders is null)
                {
                    var sdMatch = SeedersLabelRegex().Match(decodedDesc);
                    if (sdMatch.Success && int.TryParse(sdMatch.Groups[1].Value, out var parsedSd))
                    {
                        seeders = parsedSd;
                    }
                }
            }

            if (magnetUri is null && !string.IsNullOrWhiteSpace(infoHash))
            {
                magnetUri = $"magnet:?xt=urn:btih:{infoHash}&dn={Uri.EscapeDataString(title)}";
            }

            if (magnetUri is null && torrentUrl is null)
            {
                continue;
            }

            infoHash ??= ExtractInfoHash(magnetUri);

            var rawDate = GetFirstElementValue(entry, "pubDate")
                          ?? GetFirstElementValue(entry, "published")
                          ?? GetFirstElementValue(entry, "updated")
                          ?? GetFirstElementValue(entry, "date");

            var publishedAt = ParseFlexibleDate(rawDate);
            if (sizeBytes is null && sizeText is not null)
            {
                sizeBytes = ParseHumanSizeToBytes(sizeText);
            }

            items.Add(BuildCatalogItem(
                title: title,
                torrentUrl: torrentUrl,
                magnetUri: magnetUri,
                infoHash: infoHash,
                publishedAt: publishedAt,
                sizeBytes: sizeBytes,
                sizeText: sizeText,
                seeders: seeders,
                leechers: leechers,
                category: string.IsNullOrWhiteSpace(category) ? "RSS" : CleanText(category),
                pageOrder: order++));
        }

        return new CatalogResponse
        {
            SourceUrl = baseUri.ToString(),
            SourceType = "rss",
            FeedTitle = CleanText(WebUtility.HtmlDecode(feedTitle)),
            Items = items
        };
    }

    private async Task<CatalogResponse> ParseHtmlPageOrLinkedFeedAsync(string html, Uri baseUri, CancellationToken ct)
    {
        var pageTitleMatch = TitleTagRegex().Match(html);
        var pageTitle = pageTitleMatch.Success
            ? CleanText(WebUtility.HtmlDecode(StripHtml(pageTitleMatch.Groups[1].Value)))
            : baseUri.Host;

        var items = ExtractItemsFromHtmlContainers(html, baseUri);

        if (items.Count == 0)
        {
            items = ExtractStandaloneLinksFromHtml(html, baseUri);
        }

        if (items.Count == 0)
        {
            var rssHref = FindAlternateRssLink(html, baseUri);
            if (rssHref is not null)
            {
                using var rssResp = await _http.GetAsync(rssHref, ct);
                if (rssResp.IsSuccessStatusCode)
                {
                    var rssBody = await rssResp.Content.ReadAsStringAsync(ct);
                    if (rssBody.TrimStart().StartsWith('<'))
                    {
                        return ParseXmlFeed(rssBody, rssHref);
                    }
                }
            }
        }

        return new CatalogResponse
        {
            SourceUrl = baseUri.ToString(),
            SourceType = "html",
            FeedTitle = pageTitle,
            Items = items
        };
    }

    private static List<CatalogItem> ExtractItemsFromHtmlContainers(string html, Uri baseUri)
    {
        var results = new List<CatalogItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = 0;

        foreach (Match blockMatch in RowOrCardBlockRegex().Matches(html))
        {
            var block = blockMatch.Value;
            if (!block.Contains("magnet:?", StringComparison.OrdinalIgnoreCase) &&
                !block.Contains(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? magnetUri = null;
            string? torrentUrl = null;
            string? bestTitle = null;

            foreach (Match aMatch in AnchorTagRegex().Matches(block))
            {
                var attrs = aMatch.Groups[1].Value;
                var innerHtml = aMatch.Groups[2].Value;
                var href = ExtractAttribute(attrs, "href");
                if (string.IsNullOrWhiteSpace(href)) continue;

                href = WebUtility.HtmlDecode(href).Trim();

                if (href.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
                {
                    magnetUri ??= href;
                    continue;
                }

                if (IsLikelyTorrentHref(href))
                {
                    if (Uri.TryCreate(baseUri, href, out var resolved))
                    {
                        torrentUrl ??= resolved.ToString();
                    }
                    continue;
                }

                if (href.Contains("#comments", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var candidateText = CleanText(WebUtility.HtmlDecode(StripHtml(innerHtml)));
                var titleAttr = ExtractAttribute(attrs, "title");
                if (!string.IsNullOrWhiteSpace(titleAttr))
                {
                    var decodedAttr = CleanText(WebUtility.HtmlDecode(titleAttr));
                    if (decodedAttr.Length > candidateText.Length &&
                        !decodedAttr.Contains("comment", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateText = decodedAttr;
                    }
                }

                if (candidateText.Length >= 4 && (bestTitle is null || candidateText.Length > bestTitle.Length))
                {
                    bestTitle = candidateText;
                }
            }

            if (magnetUri is null && torrentUrl is null)
            {
                continue;
            }

            bestTitle ??= ExtractMagnetDisplayName(magnetUri)
                          ?? ExtractTorrentFileTitle(torrentUrl)
                          ?? $"Video #{order + 1}";

            var infoHash = ExtractInfoHash(magnetUri);
            var dedupKey = infoHash ?? torrentUrl ?? magnetUri!;
            if (!seenKeys.Add(dedupKey))
            {
                continue;
            }

            var publishedAt = ExtractTimestampFromHtmlBlock(block);
            var plainBlock = CleanText(WebUtility.HtmlDecode(StripHtml(block)));

            string? sizeText = null;
            var szMatch = HumanSizeRegex().Match(plainBlock);
            if (szMatch.Success)
            {
                sizeText = szMatch.Value;
            }

            var (seeders, leechers) = ExtractTrailingPeerCounts(block);

            results.Add(BuildCatalogItem(
                title: bestTitle,
                torrentUrl: torrentUrl,
                magnetUri: magnetUri,
                infoHash: infoHash,
                publishedAt: publishedAt,
                sizeBytes: ParseHumanSizeToBytes(sizeText),
                sizeText: sizeText,
                seeders: seeders,
                leechers: leechers,
                category: "Web",
                pageOrder: order++));
        }

        return results;
    }

    private static List<CatalogItem> ExtractStandaloneLinksFromHtml(string html, Uri baseUri)
    {
        var results = new List<CatalogItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var order = 0;

        foreach (Match aMatch in AnchorTagRegex().Matches(html))
        {
            var attrs = aMatch.Groups[1].Value;
            var inner = CleanText(WebUtility.HtmlDecode(StripHtml(aMatch.Groups[2].Value)));
            var href = ExtractAttribute(attrs, "href");
            if (string.IsNullOrWhiteSpace(href)) continue;
            href = WebUtility.HtmlDecode(href).Trim();

            string? magnetUri = null;
            string? torrentUrl = null;

            if (href.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                magnetUri = href;
            }
            else if (IsLikelyTorrentHref(href) && Uri.TryCreate(baseUri, href, out var abs))
            {
                torrentUrl = abs.ToString();
            }
            else
            {
                continue;
            }

            var infoHash = ExtractInfoHash(magnetUri);
            var key = infoHash ?? torrentUrl ?? magnetUri!;
            if (!seenKeys.Add(key)) continue;

            var title = !string.IsNullOrWhiteSpace(inner) && inner.Length > 4
                ? inner
                : ExtractMagnetDisplayName(magnetUri)
                  ?? ExtractTorrentFileTitle(torrentUrl)
                  ?? $"Video #{order + 1}";

            results.Add(BuildCatalogItem(
                title: title,
                torrentUrl: torrentUrl,
                magnetUri: magnetUri,
                infoHash: infoHash,
                publishedAt: null,
                sizeBytes: null,
                sizeText: null,
                seeders: null,
                leechers: null,
                category: "Web",
                pageOrder: order++));
        }

        return results;
    }

    private static List<CatalogItem> SortCatalogItems(List<CatalogItem> items, bool prioritizeRecent, bool lightweightMode)
    {
        if (!prioritizeRecent)
        {
            return items
                .OrderByDescending(i => i.Seeders ?? -1)
                .ThenByDescending(i => i.PublishedAt ?? DateTimeOffset.MinValue)
                .ToList();
        }

        return items
            .OrderByDescending(i => i.PublishedAt.HasValue)
            .ThenByDescending(i => i.PublishedAt ?? DateTimeOffset.MinValue)
            .ThenBy(i => lightweightMode ? (i.SizeBytes ?? long.MaxValue) : i.PageOrder)
            .ToList();
    }

    private static CatalogItem BuildCatalogItem(
        string title,
        string? torrentUrl,
        string? magnetUri,
        string? infoHash,
        DateTimeOffset? publishedAt,
        long? sizeBytes,
        string? sizeText,
        int? seeders,
        int? leechers,
        string category,
        int pageOrder)
    {
        var now = DateTimeOffset.UtcNow;
        var isRecent = publishedAt.HasValue && (now - publishedAt.Value) <= TimeSpan.FromHours(24);
        var publishedDisplay = FormatRelativeDate(publishedAt, now);
        var formattedSize = !string.IsNullOrWhiteSpace(sizeText)
            ? sizeText
            : sizeBytes.HasValue
                ? FormatBytes(sizeBytes.Value)
                : "—";

        var (isLightweight, codecBadge) = DetectCodecMetadata(title);

        return new CatalogItem
        {
            Title = title,
            TorrentUrl = torrentUrl,
            MagnetUri = magnetUri,
            InfoHash = infoHash,
            PublishedAt = publishedAt,
            PublishedDisplay = publishedDisplay,
            IsRecent = isRecent,
            SizeBytes = sizeBytes,
            SizeDisplay = formattedSize,
            Seeders = seeders,
            Leechers = leechers,
            IsLightweight = isLightweight,
            CodecBadge = codecBadge,
            Category = category,
            PageOrder = pageOrder
        };
    }

    private static (bool IsLightweight, string CodecBadge) DetectCodecMetadata(string title)
    {
        if (X265OrHevcRegex().IsMatch(title))
            return (true, "x265 · LIGERO");
        if (Av1Regex().IsMatch(title))
            return (true, "AV1 · LIGERO");
        if (X264OrAvcRegex().IsMatch(title))
            return (false, "x264");
        return (false, string.Empty);
    }

    private static string NormalizeForTokens(string text)
    {
        var lower = text.ToLowerInvariant()
            .Replace("h.265", "x265")
            .Replace("h.264", "x264");
        var cleaned = NonWordSeparatorRegex().Replace(lower, " ");
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    private static DateTimeOffset? ExtractTimestampFromHtmlBlock(string block)
    {
        var tsMatch = DataTimestampRegex().Match(block);
        if (tsMatch.Success && long.TryParse(tsMatch.Groups[1].Value, out var epoch))
        {
            if (epoch > 1_000_000_000_000L)
                return DateTimeOffset.FromUnixTimeMilliseconds(epoch);
            if (epoch > 900_000_000L)
                return DateTimeOffset.FromUnixTimeSeconds(epoch);
        }

        var dtAttrMatch = DatetimeAttrRegex().Match(block);
        if (dtAttrMatch.Success)
        {
            var parsed = ParseFlexibleDate(dtAttrMatch.Groups[1].Value);
            if (parsed.HasValue) return parsed;
        }

        var isoMatch = IsoDateInTextRegex().Match(block);
        if (isoMatch.Success)
        {
            var parsed = ParseFlexibleDate(isoMatch.Value);
            if (parsed.HasValue) return parsed;
        }

        return null;
    }

    private static (int? Seeders, int? Leechers) ExtractTrailingPeerCounts(string block)
    {
        var cells = TableCellRegex().Matches(block);
        if (cells.Count < 3) return (null, null);

        var numericValues = new List<int>();
        for (var i = Math.Max(0, cells.Count - 4); i < cells.Count; i++)
        {
            var text = CleanText(WebUtility.HtmlDecode(StripHtml(cells[i].Groups[1].Value))).Replace(",", "");
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) && val >= 0)
            {
                numericValues.Add(val);
            }
        }

        if (numericValues.Count >= 2)
        {
            return (numericValues[0], numericValues[1]);
        }
        return (null, null);
    }

    private static Uri? FindAlternateRssLink(string html, Uri baseUri)
    {
        foreach (Match linkMatch in LinkTagRegex().Matches(html))
        {
            var attrs = linkMatch.Groups[1].Value;
            var type = ExtractAttribute(attrs, "type") ?? string.Empty;
            if (!type.Contains("rss", StringComparison.OrdinalIgnoreCase) &&
                !type.Contains("atom", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var href = ExtractAttribute(attrs, "href");
            if (!string.IsNullOrWhiteSpace(href) && Uri.TryCreate(baseUri, WebUtility.HtmlDecode(href), out var resolved))
            {
                return resolved;
            }
        }
        return null;
    }

    private static void AssignLinkCandidate(string? raw, Uri baseUri, ref string? magnetUri, ref string? torrentUrl)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var trimmed = raw.Trim();

        if (trimmed.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
        {
            magnetUri ??= trimmed;
            return;
        }

        if (IsLikelyTorrentHref(trimmed) && Uri.TryCreate(baseUri, trimmed, out var abs))
        {
            torrentUrl ??= abs.ToString();
        }
    }

    private static bool IsLikelyTorrentHref(string href)
    {
        if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
            href.StartsWith('#'))
        {
            return false;
        }

        var withoutQuery = href.Split('?', '#')[0];
        return withoutQuery.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ||
               href.Contains("download/", StringComparison.OrdinalIgnoreCase) && href.Contains("torrent", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetFirstElementValue(XElement parent, string localName)
    {
        return parent.Elements()
            .FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
            ?.Value;
    }

    private static string? ExtractAttribute(string tagAttributes, string attrName)
    {
        var pattern = $@"\b{Regex.Escape(attrName)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))";
        var m = Regex.Match(tagAttributes, pattern, RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return m.Groups[1].Success ? m.Groups[1].Value
             : m.Groups[2].Success ? m.Groups[2].Value
             : m.Groups[3].Value;
    }

    private static string? ExtractMagnetDisplayName(string? magnetUri)
    {
        if (string.IsNullOrWhiteSpace(magnetUri)) return null;
        var idx = magnetUri.IndexOf('?');
        if (idx < 0) return null;

        var qs = HttpUtility.ParseQueryString(magnetUri[(idx + 1)..]);
        var dn = qs["dn"];
        return string.IsNullOrWhiteSpace(dn) ? null : CleanText(dn);
    }

    private static string? ExtractTorrentFileTitle(string? torrentUrl)
    {
        if (string.IsNullOrWhiteSpace(torrentUrl) || !Uri.TryCreate(torrentUrl, UriKind.Absolute, out var uri))
            return null;

        var name = Uri.UnescapeDataString(System.IO.Path.GetFileNameWithoutExtension(uri.AbsolutePath));
        return string.IsNullOrWhiteSpace(name) ? null : CleanText(name);
    }

    public static string? ExtractInfoHash(string? magnetUri)
    {
        if (string.IsNullOrWhiteSpace(magnetUri)) return null;
        var m = BtihRegex().Match(magnetUri);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static DateTimeOffset? ParseFlexibleDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = raw.Trim();

        if (DateTimeOffset.TryParse(cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.ToUniversalTime();
        }

        string[] formats =
        [
            "yyyy-MM-dd HH:mm",
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm 'UTC'",
            "ddd, dd MMM yyyy HH:mm:ss zzz",
            "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
            "ddd, dd MMM yyyy HH:mm:ss '+0000'",
            "ddd, dd MMM yyyy HH:mm:ss '-0000'"
        ];

        if (DateTimeOffset.TryParseExact(cleaned, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
        {
            return dto.ToUniversalTime();
        }

        return null;
    }

    private static string FormatRelativeDate(DateTimeOffset? publishedAt, DateTimeOffset nowUtc)
    {
        if (!publishedAt.HasValue) return "Sin fecha";
        var diff = nowUtc - publishedAt.Value;

        if (diff < TimeSpan.FromMinutes(1)) return "Hace instantes";
        if (diff < TimeSpan.FromHours(1)) return $"Hace {(int)diff.TotalMinutes} min";
        if (diff < TimeSpan.FromHours(24)) return $"Hace {(int)diff.TotalHours} h";
        if (diff < TimeSpan.FromDays(7)) return $"Hace {(int)diff.TotalDays} d";

        return publishedAt.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }

    private static long? ParseHumanSizeToBytes(string? sizeText)
    {
        if (string.IsNullOrWhiteSpace(sizeText)) return null;
        var m = HumanSizeCaptureRegex().Match(sizeText);
        if (!m.Success) return null;

        var rawNum = m.Groups[1].Value.Replace(',', '.');
        if (!double.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return null;

        var unit = m.Groups[2].Value.ToUpperInvariant();
        double mult = unit switch
        {
            "TIB" or "TB" => 1024d * 1024d * 1024d * 1024d,
            "GIB" or "GB" => 1024d * 1024d * 1024d,
            "MIB" or "MB" => 1024d * 1024d,
            "KIB" or "KB" => 1024d,
            _ => 1d
        };

        return (long)(num * mult);
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double val = bytes;
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return $"{val:0.##} {units[idx]}";
    }

    private static string StripHtml(string input) => HtmlTagRegex().Replace(input, " ");

    private static string CleanText(string input) => MultiSpaceRegex().Replace(input, " ").Trim();

    [GeneratedRegex(@"^[a-fA-F0-9]{40}$")]
    private static partial Regex HexHashRegex();

    [GeneratedRegex(@"urn:btih:([a-zA-Z0-9]{32,40})", RegexOptions.IgnoreCase)]
    private static partial Regex BtihRegex();

    [GeneratedRegex(@"magnet:\?xt=urn:btih:[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex MagnetInTextRegex();

    [GeneratedRegex(@"\b\d+(?:[.,]\d+)?\s*(?:TiB|GiB|MiB|KiB|TB|GB|MB|KB)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HumanSizeRegex();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(TiB|GiB|MiB|KiB|TB|GB|MB|KB)", RegexOptions.IgnoreCase)]
    private static partial Regex HumanSizeCaptureRegex();

    [GeneratedRegex(@"(?:seeders?|seeds?)\s*[:\-]?\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SeedersLabelRegex();

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTagRegex();

    [GeneratedRegex(@"<(tr|article|li)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RowOrCardBlockRegex();

    [GeneratedRegex(@"<a\b([^>]*)>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AnchorTagRegex();

    [GeneratedRegex(@"<td\b[^>]*>(.*?)</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableCellRegex();

    [GeneratedRegex(@"<link\b([^>]*)/?>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTagRegex();

    [GeneratedRegex(@"data-timestamp\s*=\s*[""'](\d{9,14})[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DataTimestampRegex();

    [GeneratedRegex(@"datetime\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DatetimeAttrRegex();

    [GeneratedRegex(@"\b20\d{2}-\d{2}-\d{2}(?:[ T]\d{2}:\d{2}(?::\d{2})?)?(?:\s*UTC|Z|[+\-]\d{2}:?\d{2})?\b")]
    private static partial Regex IsoDateInTextRegex();

    [GeneratedRegex(@"\b(?:x265|hevc|h\.?265)\b", RegexOptions.IgnoreCase)]
    private static partial Regex X265OrHevcRegex();

    [GeneratedRegex(@"\bav1\b", RegexOptions.IgnoreCase)]
    private static partial Regex Av1Regex();

    [GeneratedRegex(@"\b(?:x264|avc|h\.?264)\b", RegexOptions.IgnoreCase)]
    private static partial Regex X264OrAvcRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\.]+")]
    private static partial Regex NonWordSeparatorRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
