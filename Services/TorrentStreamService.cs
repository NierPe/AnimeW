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
    private string? _currentSaveDir;
    private string? _activeFileFullPath;
    private bool _keepAsDownload;
    private string? _errorMessage;
    private CancellationTokenSource? _sessionCts;
    private int _localServerPort;
    private string? _directStreamUrl;
    private string? _directStreamReferer;
    private double _directDownloadPercent;
    private int _directDownloadStarted;

    public (string? Url, string? Referer) GetDirectStreamTarget() => (_directStreamUrl, _directStreamReferer);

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
                    DirectStreamReady?.Invoke(new Uri(existingLocal).AbsoluteUri, $"{displayTitle} · Offline", null);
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
                }

                _directStreamUrl = resolvedUrl;
                _directStreamReferer = referer;
                _activeFileFullPath = null;
                var isHlsStream = resolvedUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                  resolvedUrl.Contains("/hls", StringComparison.OrdinalIgnoreCase) ||
                                  resolvedUrl.Contains(".urlset/", StringComparison.OrdinalIgnoreCase);
                var playbackUrl = (!isHlsStream && _localServerPort > 0)
                    ? $"http://127.0.0.1:{_localServerPort}/api/proxy-stream/{_sessionId}"
                    : resolvedUrl;
                if (request.DownloadOnly)
                {
                    _keepAsDownload = true;
                    if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
                    {
                        _ = DownloadDirectStreamToDiskAsync(_directStreamUrl, _directStreamReferer, _sessionTitle);
                    }
                }
                else
                {
                    DirectStreamReady?.Invoke(playbackUrl, $"{displayTitle} · {serverName}", referer);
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
            _keepAsDownload = false;
            _activeFileFullPath = null;

            // En modo streaming principal usamos caché temporal en cache\streams;
            // solo se guarda en downloads\ si el usuario pulsa "⬇ Descargar".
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
                        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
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
                        createdManager = await _engine.AddStreamingAsync(torrent, saveDir, torrentSettings);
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
                createdManager = await _engine.AddStreamingAsync(magnet, saveDir, torrentSettings);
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

    public Task<string> ReadSubtitleAsWebVttAsync(int subtitleFileIndex, CancellationToken ct)
        => Task.FromResult("WEBVTT\n\n");

    public StreamSessionStatus GetStatus() => BuildStatusSnapshot();

    public bool OpenInExternalPlayer(string? customPlayerPath = null) => false;

    public void CancelActiveRead()
    {
        _activeStream?.CancelImmediately();
    }

    public void MarkCurrentSessionForDownload()
    {
        _keepAsDownload = true;
        if (_manager is null && !string.IsNullOrWhiteSpace(_directStreamUrl))
        {
            if (Interlocked.Exchange(ref _directDownloadStarted, 1) == 0)
            {
                _ = DownloadDirectStreamToDiskAsync(_directStreamUrl, _directStreamReferer, _sessionTitle);
            }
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

    private async Task DownloadDirectStreamToDiskAsync(string url, string? referer, string title)
    {
        try
        {
            Directory.CreateDirectory(_store.DownloadsDirectory);
            var safeName = SanitizeFileName(string.IsNullOrWhiteSpace(title) ? $"AnimeW_{DateTime.Now:yyyyMMdd_HHmmss}" : title);
            var destPath = Path.Combine(_store.DownloadsDirectory, safeName + ".mp4");
            var tempPath = destPath + ".part";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            if (!string.IsNullOrWhiteSpace(referer))
            {
                req.Headers.TryAddWithoutValidation("Referer", referer);
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using (var dst = File.Create(tempPath))
            {
                var buffer = new byte[64 * 1024];
                long totalRead = 0;
                int read;
                while ((read = await src.ReadAsync(buffer)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read));
                    totalRead += read;
                    if (totalBytes > 0)
                    {
                        _directDownloadPercent = Math.Clamp((double)totalRead / totalBytes * 100.0, 0, 99.9);
                    }
                }
            }

            File.Move(tempPath, destPath, overwrite: true);
            _directDownloadPercent = 100.0;
        }
        catch
        {
            Interlocked.Exchange(ref _directDownloadStarted, 0);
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

        var videoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".webm", ".avi", ".m4v" };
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
        var lower = s.ToLowerInvariant().Replace("episodio", "").Replace("ep", "");
        return new string(lower.Where(char.IsLetterOrDigit).ToArray());
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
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
        _directStreamUrl = null;
        _directStreamReferer = null;
        _directDownloadPercent = 0;
        Interlocked.Exchange(ref _directDownloadStarted, 0);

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
                    StreamUrl = $"/api/proxy-stream/{_sessionId}",
                    ErrorMessage = _errorMessage
                };
            }
            return new StreamSessionStatus { Active = false, State = "Idle" };
        }

        var hasMeta = manager.HasMetadata;
        var files = new List<TorrentFileItem>();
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

                if (i == _activeFileIndex)
                {
                    activeFileProgress = pct;
                    activeFileName = fileName;
                }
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
            ActiveFileProgress = activeFileProgress,
            DownloadSpeedBytes = manager.Monitor.DownloadRate,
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
