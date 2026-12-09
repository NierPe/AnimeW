using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using AnimeW.Models;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.Streaming;

namespace AnimeW.Services;

public sealed class TorrentStreamService : IAsyncDisposable
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".m4v", ".mov", ".avi", ".ts", ".ogv"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vtt", ".srt", ".ass", ".ssa"
    };

    private static readonly string[] PublicTrackers =
    [
        "udp://tracker.opentrackr.org:1337/announce",
        "udp://open.demonii.com:1337/announce",
        "udp://open.stealth.si:80/announce",
        "udp://exodus.desync.com:6969/announce",
        "udp://tracker.torrent.eu.org:451/announce",
        "udp://tracker.openbittorrent.com:6969/announce",
        "udp://explodie.org:6969/announce",
        "udp://tracker.dler.org:6969/announce",
        "udp://tracker.bittor.pw:1337/announce",
        "udp://opentracker.i2p.rocks:6969/announce",
        "udp://tracker.moeking.me:6969/announce",
        "udp://p4p.arenabg.com:1337/announce",
        "udp://movies.zsw.ca:6969/announce",
        "http://tracker.opentrackr.org:1337/announce"
    ];

    private readonly SourceStoreService _store;
    private readonly HttpClient _http;
    private static readonly HttpClient DownloadHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(12),
        MaxConnectionsPerServer = 32,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly AnimeFlvService _animeFlv;
    private readonly TioAnimeService _tioAnime;
    private readonly BiblioKudoService _biblioKudo;
    private readonly JkAnimeService _jkAnime;
    private readonly MonosChinosService _monosChinos;
    private readonly AnimeAv1Service _animeAv1;
    private readonly ModularScraperService? _modularScrapers;
    private readonly SemaphoreSlim _preloadLock = new(1, 1);
    private string? _preloadedWebUrl;
    private AnimeFlvService.ResolvedWebStream? _preloadedWebStream;
    private readonly ClientEngine _engine;
    private readonly ConcurrentDictionary<string, byte[]> _torrentFileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly SemaphoreSlim _streamLock = new(1, 1);

    private TorrentManager? _manager;
    private CancellableTorrentStream? _activeStream;
    private int _activeFileIndex = -1;
    private string _sessionId = string.Empty;
    private string _sessionTitle = string.Empty;

    /// <summary>Sesión de streaming activa (id de carpeta en cache/streams), o null si está inactiva.</summary>
    public string? ActiveSessionId => string.IsNullOrWhiteSpace(_sessionId) ? null : _sessionId;
    private string? _currentSaveDir;
    private string? _activeFileFullPath;
    private bool _keepAsDownload;
    private string? _errorMessage;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _directDownloadCts;
    private int _localServerPort;
    private string? _directStreamUrl;
    private string? _directStreamReferer;
    private double _directDownloadPercent;
    private long _directDownloadSpeedBytes;
    private long _directDownloadSpeedAtMs;
    private double _maxActiveFileProgress;
    private bool _isDownloadOnlySession;
    private int _directDownloadStarted;
    private int _torrentFinalizedToDownloads;
    private Task? _directDownloadTask;
    private HlsSession? _hlsSession;

    private sealed class QueuedDownloadEntry
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
        public string Title { get; init; } = string.Empty;
        public StartStreamRequest Request { get; init; } = null!;
    }

    private readonly object _queueLock = new();
    private readonly List<QueuedDownloadEntry> _downloadQueue = [];
    private QueuedDownloadEntry? _activeQueuedEntry;
    private CancellationTokenSource? _activeQueuedItemCts;
    private double _lastActiveQueuedProgress;
    private Task? _downloadQueueWorker;

    public event Action<bool, string?, double, int>? DownloadStateChanged;

    public (string? Url, string? Referer) GetDirectStreamTarget() => (_directStreamUrl, _directStreamReferer);

    public HlsSession? GetHlsSession(string sessionId)
    {
        var session = _hlsSession;
        return session is not null &&
               string.Equals(session.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)
            ? session
            : null;
    }

    public bool IsSavingAsDownload => _keepAsDownload;
    public string? ActiveFileFullPath => _activeFileFullPath;

    public event Action<SessionVisualMetadata>? SessionStarting;
    public event Action<CancellableTorrentStream, string>? StreamReady;
    public event Action<string, string, string?>? DirectStreamReady;
    public event Action<string>? SessionFailed;

    public TorrentStreamService(SourceStoreService store, HttpClient http, ModularScraperService? modularScrapers = null)
    {
        _store = store;
        _http = http;
        _modularScrapers = modularScrapers;
        _animeFlv = new AnimeFlvService(http);
        _tioAnime = new TioAnimeService(http, _animeFlv);
        _biblioKudo = new BiblioKudoService(http, _animeFlv);
        _jkAnime = new JkAnimeService(http, _animeFlv);
        _monosChinos = new MonosChinosService(http, _animeFlv);
        _animeAv1 = new AnimeAv1Service(http, _animeFlv);

        // Parámetros inspirados en server-settings.json (btProfile: "ultra-fast" de Stremio):
        // StaleRequestTimeout reducido de 40s a 9s (inspirado en btRequestTimeout de Stremio) para evitar
        // que un peer lento bloquee las primeras piezas del capítulo.
        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = _store.CacheDirectory,
            AllowPortForwarding = true,
            AllowLocalPeerDiscovery = true,
            AutoSaveLoadDhtCache = true,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            MaximumHalfOpenConnections = 120,
            MaximumConnections = 360,
            ConnectionTimeout = TimeSpan.FromSeconds(3),
            WebSeedConnectionTimeout = TimeSpan.FromSeconds(3),
            StaleRequestTimeout = TimeSpan.FromSeconds(8),
            DiskCacheBytes = 64 * 1024 * 1024,
            WebSeedDelay = TimeSpan.Zero,
            AllowedEncryption =
            [
                EncryptionType.PlainText,
                EncryptionType.RC4Header,
                EncryptionType.RC4Full
            ]
        }.ToSettings();

        _engine = new ClientEngine(settings);
    }

    public void WarmUpEngineInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.StartAllAsync();
            }
            catch
            {
            }
        });
    }

    public async Task PrefetchTorrentAsync(string? torrentUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(torrentUrl) || _torrentFileCache.ContainsKey(torrentUrl))
        {
            return;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, torrentUrl);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode)
            {
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length > 0 && bytes[0] == (byte)'d')
                {
                    _torrentFileCache[torrentUrl] = bytes;
                }
            }
        }
        catch
        {
        }
    }

    public void SetServerPort(int port) => _localServerPort = port;

    public async Task<StreamSessionStatus> StartSessionAsync(
        StartStreamRequest request,
        CancellationToken ct = default)
    {
        var torrentUrl = request.TorrentUrl;
        var magnetUri = request.MagnetUri;
        var webPageUrl = request.WebStreamPageUrl;
        var directUrl = request.DirectStreamUrl;

        _lastActiveQueuedProgress = 0;

        var isWebStream = !string.IsNullOrWhiteSpace(directUrl) || !string.IsNullOrWhiteSpace(webPageUrl);
        if (!isWebStream && string.IsNullOrWhiteSpace(torrentUrl) && string.IsNullOrWhiteSpace(magnetUri))
        {
            throw new ArgumentException("Se requiere un enlace .torrent, Magnet o página de stream para iniciar la reproducción.");
        }

        var displayTitle = string.IsNullOrWhiteSpace(request.Title) ? "Reproducción en curso" : request.Title.Trim();
        var cleanAnime = !string.IsNullOrWhiteSpace(request.AnimeTitle)
            ? request.AnimeTitle.Trim()
            : AnimeArtworkService.ExtractCleanAnimeTitle(displayTitle);

        // Carpeta determinista estilo stremio-cache: permite reanudar instantáneamente sin redescargar piezas
        var stableKey = ComputeStableKey(torrentUrl ?? webPageUrl ?? directUrl, magnetUri);

        var nextQueue = request.NextEpisodes ?? [];
        var firstNext = nextQueue.FirstOrDefault();

        if (!request.DownloadOnly)
        {
            SessionStarting?.Invoke(new SessionVisualMetadata
            {
                HistoryKey = stableKey,
                EpisodeTitle = displayTitle,
                AnimeTitle = cleanAnime,
                EpisodeTag = request.EpisodeTag ?? AnimeArtworkService.ExtractEpisodeTag(displayTitle),
                CoverImageUrl = request.CoverImageUrl,
                BannerImageUrl = request.BannerImageUrl,
                AccentColor = string.IsNullOrWhiteSpace(request.AccentColor) ? "#6366F1" : request.AccentColor!,
                TorrentUrl = torrentUrl,
                MagnetUri = magnetUri,
                WebStreamPageUrl = webPageUrl,
                DirectStreamUrl = directUrl,
                ResumePositionMs = request.ResumePositionMs,
                NextEpisodeTorrentUrl = request.NextEpisodeTorrentUrl ?? firstNext?.TorrentUrl,
                NextEpisodeMagnetUri = request.NextEpisodeMagnetUri ?? firstNext?.MagnetUri,
                NextEpisodeWebStreamPageUrl = request.NextEpisodeWebStreamPageUrl ?? firstNext?.WebStreamPageUrl,
                NextEpisodeDirectStreamUrl = request.NextEpisodeDirectStreamUrl ?? firstNext?.DirectStreamUrl,
                NextEpisodeTitle = request.NextEpisodeTitle ?? firstNext?.Title,
                NextEpisodeTag = request.NextEpisodeTag ?? firstNext?.EpisodeTag,
                NextEpisodes = nextQueue
            });
        }

        if (isWebStream)
        {
            await _sessionLock.WaitAsync(ct);
            try
            {
                await StopCurrentUnlockedAsync();
                _sessionCts = new CancellationTokenSource();
                _sessionId = stableKey;
                _sessionTitle = displayTitle;
                _errorMessage = null;

                var existingLocal = FindExistingDownloadedFile(displayTitle);
                if (!string.IsNullOrWhiteSpace(existingLocal))
                {
                    _directStreamUrl = existingLocal;
                    _directStreamReferer = null;
                    _activeFileFullPath = existingLocal;
                    _keepAsDownload = true;
                    _directDownloadPercent = 100;
                    if (!request.DownloadOnly)
                    {
                        DirectStreamReady?.Invoke(new Uri(existingLocal).AbsoluteUri, $"{displayTitle} · Offline", null);
                    }
                    else
                    {
                        _directStreamUrl = null;
                        _keepAsDownload = false;
                        _isDownloadOnlySession = false;
                    }
                    return BuildStatusSnapshot();
                }

                string resolvedUrl;
                string serverName;
                string? referer = null;

                if (!string.IsNullOrWhiteSpace(directUrl))
                {
                    resolvedUrl = directUrl;
                    serverName = "Stream Directo";
                }
                else
                {
                    AnimeFlvService.ResolvedWebStream resolved;
                    if (string.Equals(_preloadedWebUrl, webPageUrl, StringComparison.OrdinalIgnoreCase) &&
                        _preloadedWebStream is not null)
                    {
                        resolved = _preloadedWebStream;
                        _preloadedWebUrl = null;
                        _preloadedWebStream = null;
                    }
                    else
                    {
                        resolved = await ResolveWebPageInternalAsync(webPageUrl!, ct);
                    }
                    resolvedUrl = resolved.StreamUrl;
                    serverName = resolved.ServerName;
                    referer = resolved.Referer;
                    // La URL viene de una página de terceros: no puede apuntar a
                    // red privada ni loopback (SSRF desde un scraper comprometido).
                    await EnsureScrapedStreamUrlAllowedAsync(resolvedUrl, ct);
                }

                _directStreamUrl = resolvedUrl;
                _directStreamReferer = referer;
                _activeFileFullPath = null;
                _isDownloadOnlySession = request.DownloadOnly;
                _maxActiveFileProgress = 0;
                var isHlsStream = resolvedUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                  resolvedUrl.Contains("/hls", StringComparison.OrdinalIgnoreCase) ||
                                  resolvedUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase);

                HlsSession? hlsSession = null;
                if (isHlsStream && _localServerPort > 0)
                {
                    var cfg = await _store.GetConfigAsync();
                    var hls = new HlsSession(
                        _sessionId,
                        resolvedUrl,
                        referer,
                        _store.CacheDirectory,
                        Math.Clamp(cfg.HlsDownloadThreads, 2, 16));

                    try
                    {
                        await hls.StartAsync(ct);
                        hlsSession = hls;
                    }
                    catch (NotSupportedException)
                    {
                        // Stream en vivo: se usa el proxy en tiempo real de siempre.
                        await hls.DisposeAsync();
                    }
                    catch (Exception ex)
                    {
                        await hls.DisposeAsync();
                        _errorMessage = ex.Message;
                    }
                }

                if (hlsSession is not null)
                {
                    _hlsSession = hlsSession;
                    _store.EnforceCacheQuotaInBackground(excludeSessionId: _sessionId);

                    if (request.DownloadOnly)
                    {
                        _keepAsDownload = true;
                        if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
                        {
                            _directDownloadTask = Task.Run(() => RunHlsDownloadAsync(hlsSession, _sessionTitle));
                        }
                    }
                    else
                    {
                        var playbackUrl = $"http://127.0.0.1:{_localServerPort}{hlsSession.RelativePlaybackPath}";
                        DirectStreamReady?.Invoke(playbackUrl, $"{displayTitle} · {serverName}", referer);
                    }
                    return BuildStatusSnapshot();
                }

                if (request.DownloadOnly && isHlsStream)
                {
                    throw new InvalidOperationException(
                        _errorMessage ?? "No se pudo preparar la descarga HLS de este episodio.");
                }

                // Fallback para HLS en vivo o cuando el motor local no pudo preparar la playlist.
                _errorMessage = null;
                var fallbackPlaybackUrl = (!isHlsStream && _localServerPort > 0)
                    ? $"http://127.0.0.1:{_localServerPort}/api/proxy-stream/{_sessionId}"
                    : resolvedUrl;
                if (request.DownloadOnly)
                {
                    _keepAsDownload = true;
                    if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
                    {
                        _directDownloadTask = DownloadDirectStreamToDiskAsync(_directStreamUrl, _directStreamReferer, _sessionTitle);
                    }
                }
                else
                {
                    DirectStreamReady?.Invoke(fallbackPlaybackUrl, $"{displayTitle} · {serverName}", referer);
                }
                return BuildStatusSnapshot();
            }
            catch (Exception ex)
            {
                _errorMessage = ex.Message;
                SessionFailed?.Invoke(ex.Message);
                throw;
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        await _sessionLock.WaitAsync(ct);
        try
        {
            await StopCurrentUnlockedAsync();

            _sessionCts = new CancellationTokenSource();
            _sessionId = stableKey;
            _sessionTitle = displayTitle;
            _errorMessage = null;
            _activeFileIndex = -1;
            _keepAsDownload = request.DownloadOnly;
            _isDownloadOnlySession = request.DownloadOnly;
            _maxActiveFileProgress = 0;
            _activeFileFullPath = null;
            Interlocked.Exchange(ref _torrentFinalizedToDownloads, 0);

            // En modo streaming principal usamos caché temporal en cache\streams;
            // solo se guarda en downloads\ si el usuario pulsa "Descargar".
            var saveDir = Path.Combine(_store.CacheDirectory, "streams", _sessionId);
            _currentSaveDir = saveDir;
            Directory.CreateDirectory(saveDir);
            Directory.SetLastWriteTimeUtc(saveDir, DateTime.UtcNow);

            // Limpiar sesiones antiguas si se supera la cuota en GB (igual que stremio-cache)
            _store.EnforceCacheQuotaInBackground(excludeSessionId: _sessionId);

            var cfg = await _store.GetConfigAsync();
            var maxTorrentConns = cfg.TorrentProfile switch
            {
                "default" => 90,
                "fast" => 160,
                _ => 320 // ultra-fast
            };

            var torrentSettings = new TorrentSettingsBuilder
            {
                MaximumConnections = maxTorrentConns,
                UploadSlots = 12,
                AllowDht = true,
                AllowPeerExchange = true
            }.ToSettings();

            TorrentManager? createdManager = null;

            if (!string.IsNullOrWhiteSpace(torrentUrl))
            {
                try
                {
                    if (!_torrentFileCache.TryGetValue(torrentUrl, out var bytes))
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, torrentUrl);
                        using var resp = await DownloadHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (resp.IsSuccessStatusCode)
                        {
                            bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                            if (bytes.Length > 0 && bytes[0] == (byte)'d')
                            {
                                _torrentFileCache[torrentUrl] = bytes;
                            }
                        }
                    }

                    if (bytes is not null && bytes.Length > 0 && bytes[0] == (byte)'d')
                    {
                        var torrent = await Torrent.LoadAsync(bytes);
                        createdManager = request.DownloadOnly
                            ? await _engine.AddAsync(torrent, saveDir, torrentSettings)
                            : await _engine.AddStreamingAsync(torrent, saveDir, torrentSettings);
                    }
                }
                catch (Exception ex)
                {
                    if (string.IsNullOrWhiteSpace(magnetUri))
                    {
                        _errorMessage = ex.Message;
                        SessionFailed?.Invoke(ex.Message);
                        throw;
                    }
                }
            }

            if (createdManager is null)
            {
                if (string.IsNullOrWhiteSpace(magnetUri))
                {
                    const string msg = "No se pudo descargar el archivo .torrent y no hay enlace Magnet de respaldo.";
                    _errorMessage = msg;
                    SessionFailed?.Invoke(msg);
                    throw new InvalidOperationException(msg);
                }

                var enrichedMagnet = AppendPublicTrackers(magnetUri);
                var magnet = MagnetLink.Parse(enrichedMagnet);
                createdManager = request.DownloadOnly
                    ? await _engine.AddAsync(magnet, saveDir, torrentSettings)
                    : await _engine.AddStreamingAsync(magnet, saveDir, torrentSettings);
            }

            _manager = createdManager;

            await _manager.StartAsync();
            _ = _manager.DhtAnnounceAsync();
            _ = _manager.TrackerManager.AnnounceAsync(CancellationToken.None);

            var bgToken = _sessionCts.Token;
            _ = InjectFastTrackersInParallelAsync(_manager, magnetUri, bgToken);

            if (_manager.HasMetadata && _manager.Files.Count > 0)
            {
                var bestIndex = ChoosePrimaryVideoIndex(_manager);
                _ = Task.Run(() => PrepareSelectedFileAsync(bestIndex, bgToken), bgToken);
            }
            else
            {
                _ = Task.Run(() => PrepareMetadataAndDefaultFileAsync(bgToken), bgToken);
            }

            return BuildStatusSnapshot();
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
            SessionFailed?.Invoke(ex.Message);
            throw;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task PreloadNextEpisodeAsync(string? torrentUrl, string? magnetUri, string? webPageUrl)
    {
        if (!string.IsNullOrWhiteSpace(torrentUrl))
        {
            _ = PrefetchTorrentAsync(torrentUrl, CancellationToken.None);
            return;
        }

        if (string.IsNullOrWhiteSpace(webPageUrl)) return;
        if (string.Equals(_preloadedWebUrl, webPageUrl, StringComparison.OrdinalIgnoreCase) && _preloadedWebStream is not null)
        {
            return;
        }

        if (!await _preloadLock.WaitAsync(0)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var resolved = await ResolveWebPageInternalAsync(webPageUrl, cts.Token);
            _preloadedWebUrl = webPageUrl;
            _preloadedWebStream = resolved;
        }
        catch
        {
        }
        finally
        {
            _preloadLock.Release();
        }
    }

    private async Task<AnimeFlvService.ResolvedWebStream> ResolveWebPageInternalAsync(string webPageUrl, CancellationToken ct)
    {
        var hasWebUri = Uri.TryCreate(webPageUrl, UriKind.Absolute, out var webUri);
        if (hasWebUri && _modularScrapers?.TryMatch(webUri!) is { } modularDef)
        {
            return await _modularScrapers.ResolveEpisodeStreamAsync(modularDef, webPageUrl, ct);
        }

        return hasWebUri && TioAnimeService.IsTioAnimeUri(webUri!)
            ? await _tioAnime.ResolveEpisodeStreamAsync(webPageUrl, ct)
            : hasWebUri && JkAnimeService.IsJkAnimeUri(webUri!)
                ? await _jkAnime.ResolveEpisodeStreamAsync(webPageUrl, ct)
                : hasWebUri && MonosChinosService.IsMonosChinosUri(webUri!)
                    ? await _monosChinos.ResolveEpisodeStreamAsync(webPageUrl, ct)
                    : hasWebUri && AnimeAv1Service.IsAnimeAv1Uri(webUri!)
                        ? await _animeAv1.ResolveEpisodeStreamAsync(webPageUrl, ct)
                        : hasWebUri && (BiblioKudoService.IsBiblioKudoUri(webUri!) || BiblioKudoService.IsDirectEmbedUri(webUri!))
                        ? await _biblioKudo.ResolveEpisodeStreamAsync(webPageUrl, ct)
                        : await _animeFlv.ResolveEpisodeStreamAsync(webPageUrl, ct);
    }

    private static string ComputeStableKey(string? torrentUrl, string? magnetUri)
    {
        var infoHash = FeedDiscoveryService.ExtractInfoHash(magnetUri);
        var raw = !string.IsNullOrWhiteSpace(infoHash) ? infoHash : (torrentUrl ?? magnetUri ?? Guid.NewGuid().ToString("N"));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static async Task InjectFastTrackersInParallelAsync(TorrentManager manager, string? magnetUri, CancellationToken ct)
    {
        if (manager.TrackerManager.Private)
        {
            return;
        }

        var existing = manager.TrackerManager.Tiers
            .SelectMany(t => t.Trackers)
            .Select(tr => tr.Uri.ToString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidates = new List<string>(PublicTrackers);
        if (!string.IsNullOrWhiteSpace(magnetUri))
        {
            var qIdx = magnetUri.IndexOf('?');
            if (qIdx >= 0)
            {
                var qs = HttpUtility.ParseQueryString(magnetUri[(qIdx + 1)..]);
                var trValues = qs.GetValues("tr");
                if (trValues is not null)
                {
                    candidates.AddRange(trValues);
                }
            }
        }

        var addTasks = candidates
            .Where(raw => !string.IsNullOrWhiteSpace(raw) && !existing.Contains(raw))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(async rawTr =>
            {
                if (ct.IsCancellationRequested || !Uri.TryCreate(rawTr, UriKind.Absolute, out var uri))
                    return;

                try
                {
                    await manager.TrackerManager.AddTrackerAsync(uri);
                }
                catch
                {
                }
            });

        await Task.WhenAll(addTasks);
        if (!ct.IsCancellationRequested)
        {
            _ = manager.TrackerManager.AnnounceAsync(ct);
        }
    }

    private async Task PrepareSelectedFileAsync(int fileIndex, CancellationToken ct)
    {
        try
        {
            await SelectFileInternalAsync(fileIndex, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorMessage = $"Error preparando el stream: {ex.Message}";
            SessionFailed?.Invoke(_errorMessage);
        }
    }

    private async Task PrepareMetadataAndDefaultFileAsync(CancellationToken ct)
    {
        try
        {
            var manager = _manager;
            if (manager is null) return;

            if (!manager.HasMetadata)
            {
                await manager.WaitForMetadataAsync(ct);
            }

            if (ct.IsCancellationRequested || manager.Files.Count == 0)
            {
                return;
            }

            var bestIndex = ChoosePrimaryVideoIndex(manager);
            await SelectFileInternalAsync(bestIndex, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _errorMessage = $"Error preparando el stream: {ex.Message}";
            SessionFailed?.Invoke(_errorMessage);
        }
    }

    public async Task<StreamSessionStatus> SelectFileAsync(int fileIndex, CancellationToken ct = default)
    {
        await _sessionLock.WaitAsync(ct);
        try
        {
            await SelectFileInternalAsync(fileIndex, ct);
            return BuildStatusSnapshot();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task SelectFileInternalAsync(int fileIndex, CancellationToken ct)
    {
        var manager = _manager;
        if (manager is null || !manager.HasMetadata)
        {
            throw new InvalidOperationException("Los metadatos del torrent aún se están descargando.");
        }

        if (fileIndex < 0 || fileIndex >= manager.Files.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        }

        CancellableTorrentStream readyStream;
        string fileName;

        await _streamLock.WaitAsync(ct);
        try
        {
            if (_activeStream is not null)
            {
                _activeStream.CancelImmediately();
                await _activeStream.DisposeAsync();
                _activeStream = null;
            }

            var targetFile = manager.Files[fileIndex];
            fileName = Path.GetFileName(targetFile.Path);

            // Concentrar el 100% del ancho de banda en el capítulo seleccionado (+ subtítulos)
            if (manager.Files.Count > 1)
            {
                for (var i = 0; i < manager.Files.Count; i++)
                {
                    var f = manager.Files[i];
                    var ext = Path.GetExtension(f.Path);
                    var prio = i == fileIndex
                        ? Priority.Highest
                        : SubtitleExtensions.Contains(ext)
                            ? Priority.High
                            : Priority.DoNotDownload;
                    await manager.SetFilePriorityAsync(f, prio);
                }
            }
            else
            {
                await manager.SetFilePriorityAsync(targetFile, Priority.Highest);
            }

            if (_isDownloadOnlySession)
            {
                _activeFileIndex = fileIndex;
                _activeFileFullPath = targetFile.FullPath;
                return;
            }

            // Prebuffer inteligente con límite de 4.5s:
            // Intenta descargar cabecera y cola con prebuffer: true. Si tarda más de 4.5s
            // conmuta de inmediato a prebuffer: false para garantizar un arranque en menos de 10s.
            Stream rawStream;
            using var prebufferCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            prebufferCts.CancelAfter(TimeSpan.FromMilliseconds(4500));
            try
            {
                rawStream = await manager.StreamProvider!.CreateStreamAsync(targetFile, prebuffer: true, prebufferCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                rawStream = await manager.StreamProvider!.CreateStreamAsync(targetFile, prebuffer: false, ct);
            }

            readyStream = new CancellableTorrentStream(manager, targetFile, rawStream);
            readyStream.StartLookaheadPrefetch();

            _activeStream = readyStream;
            _activeFileIndex = fileIndex;
            _activeFileFullPath = targetFile.FullPath;
        }
        finally
        {
            _streamLock.Release();
        }

        StreamReady?.Invoke(readyStream, fileName);
    }

    public (long Length, string MimeType) GetFileMetadata(int fileIndex)
    {
        var manager = _manager;
        if (manager is null || !manager.HasMetadata)
        {
            throw new InvalidOperationException("No hay ningún stream con metadatos activos.");
        }

        var file = manager.Files[fileIndex];
        var ext = Path.GetExtension(file.Path).ToLowerInvariant();
        var mime = ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            _ => "application/octet-stream"
        };

        return (file.Length, mime);
    }

    public async Task<int> ReadStreamChunkAsync(int fileIndex, long offset, byte[] buffer, int count, CancellationToken ct)
    {
        await _streamLock.WaitAsync(ct);
        try
        {
            if (_activeStream is null || _activeFileIndex != fileIndex)
            {
                return 0;
            }

            _activeStream.Position = offset;
            return _activeStream.Read(buffer, 0, count);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    public async Task<string> ReadSubtitleAsWebVttAsync(int subtitleFileIndex, CancellationToken ct)
    {
        var manager = _manager;
        var saveDir = _currentSaveDir;
        if (manager is null || string.IsNullOrWhiteSpace(saveDir))
        {
            throw new InvalidOperationException("No hay un torrent activo.");
        }

        if (subtitleFileIndex < 0 || subtitleFileIndex >= manager.Files.Count)
        {
            throw new InvalidOperationException("Índice de subtítulo inválido.");
        }

        var file = manager.Files[subtitleFileIndex];
        var ext = Path.GetExtension(file.Path);
        if (!SubtitleExtensions.Contains(ext))
        {
            throw new InvalidOperationException("El archivo seleccionado no es un subtítulo.");
        }

        var root = Path.GetFullPath(saveDir);
        var relative = file.Path
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(root, relative));
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Ruta de subtítulo inválida.");
        }

        byte[] bytes;

        if (file.BitField.PercentComplete >= 99.9 && File.Exists(fullPath))
        {
            bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        }
        else
        {
            // El proveedor de streaming solo admite un stream a la vez (el del video),
            // así que se acelera la prioridad y se espera a que bajen sus pocas piezas.
            try
            {
                if (file.Priority != Priority.Highest)
                {
                    await manager.SetFilePriorityAsync(file, Priority.Highest).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (file.BitField.PercentComplete < 99.9)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new InvalidOperationException("El subtítulo todavía se está descargando; prueba de nuevo en unos segundos.");
                }

                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("No se encontró el archivo de subtítulo.", fullPath);
            }

            bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
        }

        return SubtitleConverter.ToWebVtt(bytes, ext);
    }

    public StreamSessionStatus GetStatus() => BuildStatusSnapshot();

    /// <summary>
    /// Abre el stream actual en un reproductor externo.
    /// Usa <paramref name="customPlayerPath"/> si está configurado; si no, busca
    /// VLC o mpv instalados y, como último recurso, delega en el manejador del sistema.
    /// </summary>
    public bool OpenInExternalPlayer(string? customPlayerPath = null)
    {
#if ANDROID
        // En Android el player nativo siempre tiene prioridad; no hay reproductor externo configurable.
        _ = customPlayerPath;
        return false;
#else
        if (_localServerPort <= 0)
        {
            return false;
        }

        var status = BuildStatusSnapshot();
        if (string.IsNullOrWhiteSpace(status.StreamUrl))
        {
            return false;
        }

        var url = $"http://127.0.0.1:{_localServerPort}{status.StreamUrl}";
        var player = ResolveExternalPlayer(customPlayerPath);

        try
        {
            if (string.IsNullOrWhiteSpace(player))
            {
                // Sin reproductor conocido: el sistema decide (browser o app asociada al .m3u8).
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
                {
                    UseShellExecute = true
                });
                return true;
            }

            var startInfo = new System.Diagnostics.ProcessStartInfo(player)
            {
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add(url);

            // Si el capítulo trae subtítulos, se pasan al reproductor como archivo externo.
            var subtitle = status.SubtitleTracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.Url));
            if (subtitle is not null)
            {
                startInfo.ArgumentList.Add($"--sub-file=http://127.0.0.1:{_localServerPort}{subtitle.Url}");
            }

            System.Diagnostics.Process.Start(startInfo);
            return true;
        }
        catch
        {
            return false;
        }
#endif
    }

#if !ANDROID
    private static string? ResolveExternalPlayer(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string?[] candidates =
        [
            Path.Combine(programFiles, "VideoLAN", "VLC", "vlc.exe"),
            Path.Combine(programFilesX86, "VideoLAN", "VLC", "vlc.exe"),
            Path.Combine(programFiles, "mpv", "mpv.exe"),
            Path.Combine(programFilesX86, "mpv", "mpv.exe")
        ];

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
#endif

    public void CancelActiveRead()
    {
        _activeStream?.CancelImmediately();
    }

    public void MarkCurrentSessionForDownload()
    {
        _keepAsDownload = true;
        var hls = _hlsSession;
        if (hls is not null)
        {
            if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
            {
                _directDownloadTask = Task.Run(() => RunHlsDownloadAsync(hls, _sessionTitle));
            }
            NotifyDownloadStateChanged();
            return;
        }

        if (_manager is null && !string.IsNullOrWhiteSpace(_directStreamUrl))
        {
            if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
            {
                _directDownloadTask = DownloadDirectStreamToDiskAsync(_directStreamUrl, _directStreamReferer, _sessionTitle);
            }
        }
        NotifyDownloadStateChanged();
    }

    private static string NormalizeQueueTitle(string? t)
    {
        if (string.IsNullOrWhiteSpace(t)) return string.Empty;
        var chars = t.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    private static bool QueueTitlesMatch(string? a, string? b)
    {
        var na = NormalizeQueueTitle(a);
        var nb = NormalizeQueueTitle(b);
        return !string.IsNullOrEmpty(na) && na == nb;
    }

    /// <summary>
    /// Velocidad real de la descarga directa: bytes medidos sobre la última
    /// muestra. Si los bytes dejaron de llegar, la velocidad cae a cero en vez
    /// de conservar un valor viejo.
    /// </summary>
    private long CurrentDirectDownloadSpeed()
    {
        var value = Volatile.Read(ref _directDownloadSpeedBytes);
        if (value <= 0) return 0;
        var ageMs = Environment.TickCount64 - Volatile.Read(ref _directDownloadSpeedAtMs);
        return ageMs is >= 0 and <= 1500 ? value : 0;
    }

    private void NotifyDownloadStateChanged()
    {
        try
        {
            var snap = GetDownloadQueueSnapshot();
            if (snap.Active is not null)
            {
                var title = snap.Active.Title;
                if (string.Equals(snap.Active.State, "remuxing", StringComparison.OrdinalIgnoreCase))
                {
                    title = $"{title} · Remuxeando";
                }
                else if (string.Equals(snap.Active.State, "finalizing", StringComparison.OrdinalIgnoreCase))
                {
                    title = $"{title} · Preparando archivo";
                }

                DownloadStateChanged?.Invoke(true, title, snap.Active.Progress, snap.Queued.Count);
            }
            else if (snap.Queued.Count > 0)
            {
                DownloadStateChanged?.Invoke(true, snap.Queued[0].Title, 0, snap.Queued.Count - 1);
            }
            else
            {
                DownloadStateChanged?.Invoke(false, null, 0, 0);
            }
        }
        catch { }
    }

    public DownloadQueueSnapshot GetDownloadQueueSnapshot()
    {
        var st = BuildStatusSnapshot();
        var isRemuxing = string.Equals(st.DownloadPhase, "remuxing", StringComparison.OrdinalIgnoreCase);
        var activeProgress = st.ActiveFileProgress;
        var isActiveDl = st.Active && st.IsSavingAsDownload && (activeProgress < 99.9 || isRemuxing);

        lock (_queueLock)
        {
            DownloadQueueItemDto? activeDto = null;
            if (isActiveDl)
            {
                if (activeProgress > _lastActiveQueuedProgress)
                {
                    _lastActiveQueuedProgress = activeProgress;
                }

                activeDto = new DownloadQueueItemDto
                {
                    Id = _activeQueuedEntry?.Id ?? "active",
                    Title = !string.IsNullOrWhiteSpace(st.Title) ? st.Title : (_activeQueuedEntry?.Title ?? "Descargando..."),
                    AnimeTitle = _activeQueuedEntry?.Request.AnimeTitle,
                    EpisodeTag = _activeQueuedEntry?.Request.EpisodeTag,
                    State = isRemuxing ? "remuxing" : "downloading",
                    Progress = isRemuxing ? Math.Max(100, activeProgress) : activeProgress,
                    DownloadSpeedBytes = isRemuxing ? 0 : st.DownloadSpeedBytes,
                    Seeds = isRemuxing ? 0 : st.Seeds
                };
            }
            else if (_activeQueuedEntry is not null)
            {
                // La sesión ya se detuvo pero la entrada sigue viva mientras se
                // copia/mueve el archivo final. No retroceder el porcentaje a 0.
                var nearEnd = Math.Max(_lastActiveQueuedProgress, st.Active ? activeProgress : 0);
                activeDto = new DownloadQueueItemDto
                {
                    Id = _activeQueuedEntry.Id,
                    Title = _activeQueuedEntry.Title,
                    AnimeTitle = _activeQueuedEntry.Request.AnimeTitle,
                    EpisodeTag = _activeQueuedEntry.Request.EpisodeTag,
                    State = isRemuxing ? "remuxing" : nearEnd > 0 ? "finalizing" : "starting",
                    Progress = isRemuxing ? Math.Max(100, nearEnd) : nearEnd,
                    DownloadSpeedBytes = 0,
                    Seeds = 0
                };
            }

            var queuedDtos = _downloadQueue.Select(q => new DownloadQueueItemDto
            {
                Id = q.Id,
                Title = q.Title,
                AnimeTitle = q.Request.AnimeTitle,
                EpisodeTag = q.Request.EpisodeTag,
                State = "queued",
                Progress = 0
            }).ToList();

            return new DownloadQueueSnapshot
            {
                Active = activeDto,
                Queued = queuedDtos
            };
        }
    }

    public DownloadQueueSnapshot EnqueueDownload(StartStreamRequest request)
        => EnqueueDownloadBatch([request]);

    public DownloadQueueSnapshot EnqueueDownloadBatch(IEnumerable<StartStreamRequest> requests)
    {
        var addedAny = false;
        lock (_queueLock)
        {
            foreach (var rawReq in requests)
            {
                if (rawReq is null) continue;
                var title = string.IsNullOrWhiteSpace(rawReq.Title) ? "Capítulo" : rawReq.Title.Trim();
                if (FindExistingDownloadedFile(title) is not null) continue;

                var isCurrentActive = (_activeQueuedEntry is not null && QueueTitlesMatch(_activeQueuedEntry.Title, title))
                                      || (_keepAsDownload && QueueTitlesMatch(_sessionTitle, title));
                if (isCurrentActive) continue;

                if (_downloadQueue.Any(q => QueueTitlesMatch(q.Title, title))) continue;

                _downloadQueue.Add(new QueuedDownloadEntry
                {
                    Title = title,
                    Request = rawReq with { DownloadOnly = true, Title = title }
                });
                addedAny = true;
            }

            if (addedAny && (_downloadQueueWorker is null || _downloadQueueWorker.IsCompleted))
            {
                _downloadQueueWorker = Task.Run(RunDownloadQueueLoopAsync);
            }
        }

        if (addedAny) NotifyDownloadStateChanged();
        return GetDownloadQueueSnapshot();
    }

    public async Task<DownloadQueueSnapshot> CancelDownloadAsync(string? id = null, string? title = null)
    {
        var cancelActive = false;
        lock (_queueLock)
        {
            if (!string.IsNullOrWhiteSpace(id) || !string.IsNullOrWhiteSpace(title))
            {
                var queuedIdx = _downloadQueue.FindIndex(q =>
                    (!string.IsNullOrWhiteSpace(id) && string.Equals(q.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(title) && QueueTitlesMatch(q.Title, title)));
                if (queuedIdx >= 0)
                {
                    _downloadQueue.RemoveAt(queuedIdx);
                    NotifyDownloadStateChanged();
                    return GetDownloadQueueSnapshot();
                }

                if (_activeQueuedEntry is not null &&
                    ((!string.IsNullOrWhiteSpace(id) && string.Equals(_activeQueuedEntry.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                     (!string.IsNullOrWhiteSpace(title) && QueueTitlesMatch(_activeQueuedEntry.Title, title))))
                {
                    cancelActive = true;
                }
                else if (string.Equals(id, "active", StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrWhiteSpace(title) && QueueTitlesMatch(_sessionTitle, title)))
                {
                    cancelActive = true;
                }
            }
            else
            {
                cancelActive = true;
            }
        }

        if (cancelActive)
        {
            await CancelActiveDownloadAsync();
            try { _activeQueuedItemCts?.Cancel(); } catch { }
            NotifyDownloadStateChanged();
        }

        return GetDownloadQueueSnapshot();
    }

    private async Task RunDownloadQueueLoopAsync()
    {
        while (true)
        {
            // Esperar a que termine cualquier descarga activa o la reproducción
            // en curso: iniciar un elemento de la cola detiene la sesión actual.
            while (true)
            {
                var current = BuildStatusSnapshot();
                var downloading = _keepAsDownload && current.Active && current.ActiveFileProgress < 99.9;
                var playing = current.Active && !_keepAsDownload;
                if (!downloading && !playing)
                {
                    break;
                }

                NotifyDownloadStateChanged();
                await Task.Delay(500);
            }

            QueuedDownloadEntry? next;
            CancellationTokenSource itemCts;
            lock (_queueLock)
            {
                if (_downloadQueue.Count == 0)
                {
                    _activeQueuedEntry = null;
                    break;
                }
                next = _downloadQueue[0];
                _downloadQueue.RemoveAt(0);
                _activeQueuedEntry = next;
                _lastActiveQueuedProgress = 0;
                _activeQueuedItemCts?.Dispose();
                itemCts = new CancellationTokenSource();
                _activeQueuedItemCts = itemCts;
            }

            var ct = itemCts.Token;
            NotifyDownloadStateChanged();

            try
            {
                await StartSessionAsync(next.Request, ct);

                while (!ct.IsCancellationRequested)
                {
                    var dlTask = _directDownloadTask;
                    if (_manager is null && dlTask is not null)
                    {
                        var finished = await Task.WhenAny(dlTask, Task.Delay(500, ct));
                        NotifyDownloadStateChanged();
                        if (finished == dlTask)
                        {
                            break;
                        }
                    }
                    else
                    {
                        var st = BuildStatusSnapshot();
                        NotifyDownloadStateChanged();
                        if (!st.Active || !st.IsSavingAsDownload || st.ActiveFileProgress >= 99.9)
                        {
                            if (st.Active && st.ActiveFileProgress >= 99.9 && _isDownloadOnlySession)
                            {
                                await _sessionLock.WaitAsync();
                                try { await StopCurrentUnlockedAsync(); }
                                finally { _sessionLock.Release(); }
                            }
                            break;
                        }
                        await Task.Delay(500, ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelado individualmente: continuar con el siguiente elemento de la cola
            }
            catch
            {
                // Error en un episodio: continuar con el siguiente de la cola
            }
            finally
            {
                lock (_queueLock)
                {
                    if (ReferenceEquals(_activeQueuedEntry, next))
                    {
                        _activeQueuedEntry = null;
                    }
                }
            }
        }

        // Si llegó un elemento justo cuando este worker iba a terminar, el
        // enqueue lo vio en ejecución y no arrancó otro: hay que relanzarlo.
        var restarted = false;
        lock (_queueLock)
        {
            if (_downloadQueue.Count > 0)
            {
                _downloadQueueWorker = Task.Run(RunDownloadQueueLoopAsync);
                restarted = true;
            }
        }

        if (!restarted)
        {
            NotifyDownloadStateChanged();
        }
    }

    public async Task DetachPlaybackToBackgroundDownloadAsync()
    {
        await _sessionLock.WaitAsync();
        try
        {
            if (!_keepAsDownload)
            {
                await StopCurrentUnlockedAsync();
                return;
            }

            _isDownloadOnlySession = true;
            if (_activeStream is not null)
            {
                _activeStream.CancelImmediately();
                try { await _activeStream.DisposeAsync(); } catch { }
                _activeStream = null;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task CancelActiveDownloadAsync()
    {
        await _sessionLock.WaitAsync();
        try
        {
            _keepAsDownload = false;
            _directDownloadPercent = 0;
            _directDownloadSpeedBytes = 0;
            _maxActiveFileProgress = 0;
            Interlocked.Exchange(ref _directDownloadStarted, 0);

            if (_directDownloadCts is not null)
            {
                try { _directDownloadCts.Cancel(); } catch { }
                _directDownloadCts.Dispose();
                _directDownloadCts = null;
            }

            if (!string.IsNullOrWhiteSpace(_sessionTitle))
            {
                try
                {
                    var safeName = SanitizeFileName(_sessionTitle);
                    var partPath = Path.Combine(_store.DownloadsDirectory, safeName + ".mp4.part");
                    if (File.Exists(partPath)) File.Delete(partPath);
                }
                catch { }
            }

            if (_isDownloadOnlySession)
            {
                _isDownloadOnlySession = false;
                var partialFile = _activeFileFullPath;
                await StopCurrentUnlockedAsync();
                if (!string.IsNullOrWhiteSpace(partialFile) && File.Exists(partialFile))
                {
                    try { File.Delete(partialFile); } catch { }
                }
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public async Task StartOfflineFileSessionAsync(string filePath, string title)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("El archivo descargado no existe.", filePath);

        var stableKey = ComputeStableKey(filePath, null);
        SessionStarting?.Invoke(new SessionVisualMetadata
        {
            HistoryKey = stableKey,
            EpisodeTitle = title,
            AnimeTitle = AnimeArtworkService.ExtractCleanAnimeTitle(title),
            EpisodeTag = AnimeArtworkService.ExtractEpisodeTag(title),
            AccentColor = "#F47521"
        });

        await _sessionLock.WaitAsync();
        try
        {
            await StopCurrentUnlockedAsync();
            _sessionCts = new CancellationTokenSource();
            _sessionId = stableKey;
            _sessionTitle = title;
            _errorMessage = null;
            _activeFileFullPath = filePath;
            _directStreamUrl = filePath;
            _directDownloadPercent = 100;

            var fileUri = new Uri(filePath).AbsoluteUri;
            DirectStreamReady?.Invoke(fileUri, $"{title} · Offline", null);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task RunHlsDownloadAsync(HlsSession hls, string title)
    {
        var sessionCt = _sessionCts?.Token ?? CancellationToken.None;
        var wasDownloadOnly = _isDownloadOnlySession;

        _directDownloadCts?.Cancel();
        _directDownloadCts?.Dispose();
        var dlCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
        _directDownloadCts = dlCts;
        var ct = dlCts.Token;

        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressLoop = Task.Run(async () =>
        {
            try
            {
                while (!progressCts.IsCancellationRequested)
                {
                    NotifyDownloadStateChanged();
                    await Task.Delay(TimeSpan.FromSeconds(1), progressCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        try
        {
            var destination = await hls.FinalizeDownloadAsync(_store.DownloadsDirectory, title, ct);
            _directDownloadPercent = 100;
            _activeFileFullPath = destination;
            _directDownloadSpeedBytes = 0;
            _keepAsDownload = false;

            if (_isDownloadOnlySession)
            {
                _isDownloadOnlySession = false;
                _directStreamUrl = null;
            }
        }
        catch (OperationCanceledException)
        {
            _directDownloadSpeedBytes = 0;
        }
        catch (Exception ex)
        {
            _errorMessage = ex.Message;
            _directDownloadSpeedBytes = 0;
        }
        finally
        {
            progressCts.Cancel();
            try { await progressLoop; } catch { }

            _directDownloadPercent = Math.Min(_directDownloadPercent, 100);
            if (ReferenceEquals(_directDownloadCts, dlCts))
            {
                _directDownloadCts = null;
            }
            dlCts.Dispose();
            Interlocked.Exchange(ref _directDownloadStarted, 0);

            // La sesión de descarga ya no sirve para reproducir: cerrarla para
            // que el estado deje de mostrarse como activo.
            if ((wasDownloadOnly || _isDownloadOnlySession) && ReferenceEquals(_hlsSession, hls))
            {
                await _sessionLock.WaitAsync();
                try
                {
                    if (ReferenceEquals(_hlsSession, hls))
                    {
                        await StopCurrentUnlockedAsync();
                    }
                }
                catch
                {
                }
                finally
                {
                    _sessionLock.Release();
                }
            }

            // La caché se borra después de cerrar la sesión: en discos lentos el
            // borrado tarda segundos y no debe retrasar el estado a Idle.
            if (wasDownloadOnly)
            {
                _ = Task.Run(() =>
                {
                    try { hls.DeleteCache(); } catch { }
                });
            }

            NotifyDownloadStateChanged();
        }
    }

    private async Task DownloadDirectStreamToDiskAsync(string url, string? referer, string title)
    {
        if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/m3u8/", StringComparison.OrdinalIgnoreCase) ||
            url.Contains(".urlset/", StringComparison.OrdinalIgnoreCase))
        {
            _errorMessage = "El stream es HLS; debe descargarse con el motor HLS.";
            return;
        }

        _directDownloadCts?.Cancel();
        _directDownloadCts?.Dispose();
        var dlCts = new CancellationTokenSource();
        _directDownloadCts = dlCts;
        var ct = dlCts.Token;
        string? tempPath = null;

        try
        {
            Directory.CreateDirectory(_store.DownloadsDirectory);
            var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(title) ? $"AnimeW_{DateTime.Now:yyyyMMdd_HHmmss}" : title);
            var destPath = Path.Combine(_store.DownloadsDirectory, safeName + ".mp4");
            tempPath = destPath + ".part";

            long totalBytes = -1L;
            bool supportsRanges = false;
            try
            {
                using var probeReq = new HttpRequestMessage(HttpMethod.Get, url);
                probeReq.Headers.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                if (!string.IsNullOrWhiteSpace(referer))
                    probeReq.Headers.TryAddWithoutValidation("Referer", referer);
                probeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

                using var probeResp = await DownloadHttpClient.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct);
                if (probeResp.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                    probeResp.Content.Headers.ContentRange?.Length is long fullLen && fullLen > 0)
                {
                    totalBytes = fullLen;
                    supportsRanges = true;
                }
                else if (probeResp.IsSuccessStatusCode)
                {
                    totalBytes = probeResp.Content.Headers.ContentLength ?? -1L;
                    supportsRanges = probeResp.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            long totalDownloaded = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long lastSampleBytes = 0;
            var lastSampleMs = 0L;
            var lastNotifyMs = 0L;
            var speedLock = new object();

            // La notificación/estado de Android también debe avanzar en descargas
            // directas, que no pasan por el bucle de la cola.
            void NotifyProgressThrottled()
            {
                var now = sw.ElapsedMilliseconds;
                var last = Volatile.Read(ref lastNotifyMs);
                if (now - last >= 1000 &&
                    Interlocked.CompareExchange(ref lastNotifyMs, now, last) == last)
                {
                    NotifyDownloadStateChanged();
                }
            }

            void RecordBytes(int n)
            {
                var current = Interlocked.Add(ref totalDownloaded, n);
                if (totalBytes > 0)
                {
                    var pct = Math.Clamp((double)current / totalBytes * 100.0, 0, 99.9);
                    if (pct > _directDownloadPercent)
                        _directDownloadPercent = pct;
                }
                var elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - Volatile.Read(ref lastSampleMs) >= 300)
                {
                    lock (speedLock)
                    {
                        var dt = elapsedMs - lastSampleMs;
                        if (dt >= 300)
                        {
                            var delta = current - lastSampleBytes;
                            _directDownloadSpeedBytes = (long)(delta * 1000.0 / dt);
                            _directDownloadSpeedAtMs = Environment.TickCount64;
                            lastSampleBytes = current;
                            lastSampleMs = elapsedMs;
                        }
                    }
                }
            }

            if (supportsRanges && totalBytes >= 2 * 1024 * 1024)
            {
                const int workerCount = 8;
                var chunkSize = totalBytes / workerCount;

                using (var handle = File.OpenHandle(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous, preallocationSize: totalBytes))
                {
                    RandomAccess.SetLength(handle, totalBytes);
                    var tasks = new Task[workerCount];
                    for (var i = 0; i < workerCount; i++)
                    {
                        var start = i * chunkSize;
                        var end = (i == workerCount - 1) ? totalBytes - 1 : (start + chunkSize - 1);
                        tasks[i] = Task.Run(async () =>
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, url);
                            req.Headers.UserAgent.ParseAdd(
                                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                            if (!string.IsNullOrWhiteSpace(referer))
                                req.Headers.TryAddWithoutValidation("Referer", referer);
                            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);

                            using var resp = await DownloadHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                            resp.EnsureSuccessStatusCode();
                            await using var src = await resp.Content.ReadAsStreamAsync(ct);

                            var buf = new byte[256 * 1024];
                            var offset = start;
                            int read;
                            while ((read = await src.ReadAsync(buf, ct)) > 0)
                            {
                                await RandomAccess.WriteAsync(handle, buf.AsMemory(0, read), offset, ct);
                                offset += read;
                                RecordBytes(read);
                                NotifyProgressThrottled();
                            }
                        }, ct);
                    }
                    await Task.WhenAll(tasks);
                }
            }
            else
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                if (!string.IsNullOrWhiteSpace(referer))
                    req.Headers.TryAddWithoutValidation("Referer", referer);

                using var resp = await DownloadHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                if (totalBytes <= 0)
                    totalBytes = resp.Content.Headers.ContentLength ?? -1L;

                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous))
                {
                    var buffer = new byte[256 * 1024];
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                        RecordBytes(read);
                        NotifyProgressThrottled();
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destPath, overwrite: true);
            _directDownloadSpeedBytes = 0;
            _directDownloadPercent = 100.0;
            _keepAsDownload = false;
            if (_isDownloadOnlySession)
            {
                _directStreamUrl = null;
                _isDownloadOnlySession = false;
            }
        }
        catch (OperationCanceledException)
        {
            _directDownloadSpeedBytes = 0;
            if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            Interlocked.Exchange(ref _directDownloadStarted, 0);
        }
        catch
        {
            _directDownloadSpeedBytes = 0;
            if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            if (_isDownloadOnlySession)
            {
                _directStreamUrl = null;
                _keepAsDownload = false;
                _isDownloadOnlySession = false;
            }
            Interlocked.Exchange(ref _directDownloadStarted, 0);
        }
        finally
        {
            NotifyDownloadStateChanged();
        }
    }

    public string? FindExistingDownloadedFile(string? title)
    {
        if (string.IsNullOrWhiteSpace(title) || !Directory.Exists(_store.DownloadsDirectory))
            return null;

        var safeName = SanitizeFileName(title);
        var exact = Path.Combine(_store.DownloadsDirectory, safeName + ".mp4");
        if (File.Exists(exact)) return exact;

        var normTarget = NormalizeForMatch(title);
        if (string.IsNullOrWhiteSpace(normTarget)) return null;

        var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".avi", ".m4v", ".ts" };
        foreach (var file in Directory.EnumerateFiles(_store.DownloadsDirectory))
        {
            if (!videoExts.Contains(Path.GetExtension(file))) continue;
            var nameOnly = Path.GetFileNameWithoutExtension(file);
            var normFile = NormalizeForMatch(nameOnly);
            if (normFile == normTarget) return file;
        }
        return null;
    }

    private static string NormalizeForMatch(string s)
    {
        // Quita "ep"/"episodio" solo como token completo: antes se borraba la
        // subcadena y palabras como "Deep" o "Step" quedaban mutiladas.
        var lower = s.ToLowerInvariant();
        var sb = new StringBuilder(lower.Length);
        var token = new StringBuilder();
        void FlushToken()
        {
            if (token.Length == 0) return;
            var text = token.ToString();
            if (text is not "ep" and not "episodio")
            {
                sb.Append(text);
            }
            token.Clear();
        }

        foreach (var ch in lower)
        {
            if (char.IsLetterOrDigit(ch))
            {
                token.Append(ch);
            }
            else
            {
                FlushToken();
            }
        }
        FlushToken();
        return sb.ToString();
    }

    private static async Task EnsureScrapedStreamUrlAllowedAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        // Solo se valida HTTP(S); esquemas propios (magnet, file) no llegan aquí
        // porque el stream ya viene resuelto por el scraper.
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!await NetworkSafety.IsSafePublicHttpUriAsync(uri, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "La web resolvió un stream hacia una dirección privada o reservada; se bloqueó por seguridad.");
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = $"AnimeW_{DateTime.Now:yyyyMMdd_HHmmss}";
        }
        return cleaned.Length > 100 ? cleaned[..100] : cleaned;
    }

    public async Task StopSessionAsync()
    {
        await _sessionLock.WaitAsync();
        try
        {
            await StopCurrentUnlockedAsync();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task StopCurrentUnlockedAsync()
    {
        _activeStream?.CancelImmediately();

        if (_sessionCts is not null)
        {
            await _sessionCts.CancelAsync();
            _sessionCts.Dispose();
            _sessionCts = null;
        }

        var hlsToDispose = _hlsSession;
        _hlsSession = null;
        if (hlsToDispose is not null)
        {
            try { await hlsToDispose.DisposeAsync(); } catch { }
        }

        await _streamLock.WaitAsync();
        try
        {
            if (_activeStream is not null)
            {
                await _activeStream.DisposeAsync();
                _activeStream = null;
            }
            _activeFileIndex = -1;
        }
        finally
        {
            _streamLock.Release();
        }

        if (_manager is not null)
        {
            try
            {
                await _manager.StopAsync(TimeSpan.FromSeconds(1));
                await _engine.RemoveAsync(_manager);
            }
            catch
            {
            }
            _manager = null;
        }

        var dirToProcess = _currentSaveDir;
        var fileToKeep = _activeFileFullPath;
        var keep = _keepAsDownload;
        _currentSaveDir = null;
        _activeFileFullPath = null;
        _keepAsDownload = false;
        _sessionId = string.Empty;
        _sessionTitle = string.Empty;
        _isDownloadOnlySession = false;
        _directStreamUrl = null;
        _directStreamReferer = null;
        _directDownloadPercent = 0;
        _directDownloadSpeedBytes = 0;
        _directDownloadSpeedAtMs = 0;
        _maxActiveFileProgress = 0;
        Interlocked.Exchange(ref _directDownloadStarted, 0);
        Interlocked.Exchange(ref _torrentFinalizedToDownloads, 0);
        if (_directDownloadCts is not null)
        {
            try { _directDownloadCts.Cancel(); } catch { }
            _directDownloadCts.Dispose();
            _directDownloadCts = null;
        }

        if (!string.IsNullOrWhiteSpace(dirToProcess) && Directory.Exists(dirToProcess))
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (keep && !string.IsNullOrWhiteSpace(fileToKeep) && File.Exists(fileToKeep))
                    {
                        var destPath = Path.Combine(_store.DownloadsDirectory, Path.GetFileName(fileToKeep));
                        File.Move(fileToKeep, destPath, overwrite: true);
                    }
                    Directory.Delete(dirToProcess, recursive: true);
                }
                catch
                {
                }
            });
        }
    }

    private StreamSessionStatus BuildStatusSnapshot()
    {
        var hls = _hlsSession;
        if (hls is not null)
        {
            var progress = hls.GetProgress();
            return new StreamSessionStatus
            {
                Active = true,
                SessionId = _sessionId,
                Title = _sessionTitle,
                State = !string.IsNullOrWhiteSpace(_errorMessage) ? "Error" : "Streaming",
                HasMetadata = true,
                Progress = 100,
                ActiveFileProgress = progress.Percent,
                IsSavingAsDownload = _keepAsDownload,
                DownloadSpeedBytes = progress.SpeedBytesPerSecond,
                DownloadPhase = _keepAsDownload ? hls.Phase : null,
                StreamUrl = hls.RelativePlaybackPath,
                IsHls = true,
                HlsCachedSegments = progress.CompletedSegments,
                HlsTotalSegments = progress.TotalSegments,
                HlsCacheBytes = progress.DownloadedBytes,
                ErrorMessage = _errorMessage
            };
        }

        var manager = _manager;
        if (manager is null)
        {
            if (!string.IsNullOrWhiteSpace(_directStreamUrl))
            {
                return new StreamSessionStatus
                {
                    Active = true,
                    SessionId = _sessionId,
                    Title = _sessionTitle,
                    State = !string.IsNullOrWhiteSpace(_errorMessage) ? "Error" : "Streaming",
                    HasMetadata = true,
                    Progress = 100,
                    ActiveFileProgress = _keepAsDownload ? Math.Round(_directDownloadPercent, 1) : 0,
                    IsSavingAsDownload = _keepAsDownload,
                    DownloadSpeedBytes = _keepAsDownload ? CurrentDirectDownloadSpeed() : 0,
                    DownloadPhase = _keepAsDownload ? "downloading" : null,
                    StreamUrl = $"/api/proxy-stream/{_sessionId}",
                    ErrorMessage = _errorMessage
                };
            }
            return new StreamSessionStatus { Active = false, State = "Idle" };
        }

        var hasMeta = manager.HasMetadata;
        var files = new List<TorrentFileItem>();
        var subtitleTracks = new List<SubtitleTrackInfo>();
        double activeFileProgress = 0;
        string? activeFileName = null;

        if (hasMeta)
        {
            for (var i = 0; i < manager.Files.Count; i++)
            {
                var f = manager.Files[i];
                var ext = Path.GetExtension(f.Path);
                var fileName = Path.GetFileName(f.Path);
                var isVid = VideoExtensions.Contains(ext);
                var isSub = SubtitleExtensions.Contains(ext);
                var pct = Math.Round(f.BitField.PercentComplete, 2);

                files.Add(new TorrentFileItem
                {
                    Index = i,
                    Name = fileName,
                    RelativePath = f.Path,
                    Length = f.Length,
                    SizeDisplay = FeedDiscoveryService.FormatBytes(f.Length),
                    Progress = pct,
                    IsVideo = isVid,
                    IsSubtitle = isSub
                });

                if (isSub && !string.IsNullOrWhiteSpace(_sessionId))
                {
                    subtitleTracks.Add(new SubtitleTrackInfo
                    {
                        FileIndex = i,
                        Label = fileName,
                        Url = $"/api/subtitles/{_sessionId}/{i}.vtt"
                    });
                }

                if (i == _activeFileIndex)
                {
                    activeFileProgress = pct;
                    activeFileName = fileName;
                }
            }
        }

        var rawActivePct = _keepAsDownload ? Math.Max(activeFileProgress, _maxActiveFileProgress) : activeFileProgress;
        if (_keepAsDownload) _maxActiveFileProgress = rawActivePct;

        if (_keepAsDownload && rawActivePct >= 99.9 && !string.IsNullOrWhiteSpace(_activeFileFullPath))
        {
            if (Interlocked.Exchange(ref _torrentFinalizedToDownloads, 1) == 0)
            {
                var sourceFile = _activeFileFullPath;
                var downloadOnly = _isDownloadOnlySession;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (downloadOnly)
                        {
                            await _sessionLock.WaitAsync();
                            try
                            {
                                await StopCurrentUnlockedAsync();
                            }
                            finally
                            {
                                _sessionLock.Release();
                            }
                        }
                        else if (File.Exists(sourceFile))
                        {
                            Directory.CreateDirectory(_store.DownloadsDirectory);
                            var destPath = Path.Combine(_store.DownloadsDirectory, Path.GetFileName(sourceFile));
                            if (!File.Exists(destPath))
                            {
                                File.Copy(sourceFile, destPath, overwrite: true);
                            }
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }

        return new StreamSessionStatus
        {
            Active = true,
            SessionId = _sessionId,
            Title = hasMeta && !string.IsNullOrWhiteSpace(manager.Torrent?.Name) ? manager.Torrent.Name : _sessionTitle,
            State = !string.IsNullOrWhiteSpace(_errorMessage) ? "Error" : manager.State.ToString(),
            HasMetadata = hasMeta,
            Progress = Math.Round(manager.Progress, 2),
            ActiveFileProgress = rawActivePct,
            IsSavingAsDownload = _keepAsDownload,
            DownloadSpeedBytes = (long)Math.Max(0, manager.Monitor.DownloadRate),
            DownloadPhase = _keepAsDownload ? "downloading" : null,
            UploadSpeedBytes = manager.Monitor.UploadRate,
            Seeds = manager.Peers.Seeds,
            Leechs = manager.Peers.Leechs,
            AvailablePeers = manager.Peers.Available,
            ActiveFileIndex = _activeFileIndex,
            ActiveFileName = activeFileName,
            StreamUrl = _activeFileIndex >= 0 && !string.IsNullOrWhiteSpace(activeFileName)
                ? $"/api/stream/{_sessionId}/{_activeFileIndex}/{Uri.EscapeDataString(activeFileName)}"
                : null,
            Files = files,
            SubtitleTracks = subtitleTracks,
            ErrorMessage = _errorMessage
        };
    }

    private static int ChoosePrimaryVideoIndex(TorrentManager manager)
    {
        var files = manager.Files;
        var bestVideoIdx = -1;
        long bestVideoSize = -1;

        for (var i = 0; i < files.Count; i++)
        {
            var ext = Path.GetExtension(files[i].Path);
            if (VideoExtensions.Contains(ext) && files[i].Length > bestVideoSize)
            {
                bestVideoSize = files[i].Length;
                bestVideoIdx = i;
            }
        }

        if (bestVideoIdx >= 0) return bestVideoIdx;

        var largestIdx = 0;
        for (var i = 1; i < files.Count; i++)
        {
            if (files[i].Length > files[largestIdx].Length)
            {
                largestIdx = i;
            }
        }
        return largestIdx;
    }

    private static string AppendPublicTrackers(string magnetUri)
    {
        var sb = new StringBuilder(magnetUri.Trim());
        foreach (var tr in PublicTrackers)
        {
            var encoded = Uri.EscapeDataString(tr);
            if (!magnetUri.Contains(encoded, StringComparison.OrdinalIgnoreCase) &&
                !magnetUri.Contains(tr, StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("&tr=").Append(encoded);
            }
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await StopSessionAsync();
        await _engine.StopAllAsync();
        _engine.Dispose();
        _sessionLock.Dispose();
        _streamLock.Dispose();
    }
}
