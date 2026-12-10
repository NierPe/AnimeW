using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace AnimeW.Services;

/// <summary>
/// Sesión HLS local: elige la mejor variante (auto-best), descarga los segmentos
/// en paralelo a disco y sirve una playlist local. El reproductor (LibVLC,
/// MediaPlayer o hls.js) lee siempre de 127.0.0.1, así que el buffer efectivo es
/// todo lo que permita la conexión: si el ancho de banda alcanza, el capítulo
/// completo queda cacheado antes de que el reproductor lo pida.
/// </summary>
public sealed class HlsSession : IAsyncDisposable
{
    /// <summary>
    /// Hook opcional para remuxear TS → MP4 sin binarios externos (Android usa
    /// MediaExtractor/MediaMuxer). Recibe (entradaTs, salidaMp4, ct).
    /// </summary>
    public static Func<string, string, CancellationToken, Task<bool>>? PlatformRemuxHook { get; set; }

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private const int StatePending = 0;
    private const int StateDownloading = 1;
    private const int StateDone = 2;
    private const int StateFailed = 3;

    private static readonly HttpClient Http = new(NetworkSafety.CreateGuardedHandler(
        decompression: true,
        connectTimeout: TimeSpan.FromSeconds(12),
        maxConnectionsPerServer: 64,
        pooledConnectionLifetime: TimeSpan.FromMinutes(5)))
    {
        Timeout = TimeSpan.FromSeconds(90)
    };

    private readonly string _sessionId;
    private readonly Uri _sourceUri;
    private readonly string? _referer;
    private readonly int _workerCount;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _queueLock = new();
    private readonly PriorityQueue<WorkItem, long> _queue = new();
    private readonly HashSet<(HlsRendition Rendition, int Index)> _enqueued = [];
    private readonly List<Task> _workers = [];
    private readonly List<HlsRendition> _renditions = [];
    private readonly ConcurrentDictionary<string, Task<byte[]>> _keyTasks = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _errorLock = new();
    private readonly object _speedLock = new();
    private long _networkBytes;
    // Muestras reales de bytes de red con marca de tiempo para promediar el
    // último segundo. Nada de suavizados que inventen una velocidad.
    private readonly List<(long Ms, long Bytes)> _speedSamples = [];
    private long _speedLastSampleMs;
    private const int SpeedWindowMs = 1000;
    private volatile string _phase = "downloading";
    private HlsMasterInfo? _master;
    private HlsVariant? _chosenVariant;
    private int _targetDuration = 10;
    private string? _error;
    private bool _started;
    private bool _disposed;

    public HlsSession(string sessionId, string sourceUrl, string? referer, string cacheRoot, int workerCount = 8)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("La sesión HLS necesita un identificador.", nameof(sessionId));
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("La URL HLS no es válida.", nameof(sourceUrl));

        _sessionId = sessionId;
        _sourceUri = uri;
        _referer = referer;
        _workerCount = Math.Clamp(workerCount, 2, 16);
        CacheDir = Path.Combine(cacheRoot, "hls", sessionId);
    }

    public string SessionId => _sessionId;
    public string CacheDir { get; }
    public bool IsLive { get; private set; }
    public string RelativePlaybackPath => $"/api/hls-local/{Uri.EscapeDataString(_sessionId)}/master.m3u8";

    public string? ErrorMessage
    {
        get { lock (_errorLock) return _error; }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_started) throw new InvalidOperationException("La sesión HLS ya fue iniciada.");
        _started = true;

        var (rootText, rootUri) = await FetchTextAsync(_sourceUri, ct).ConfigureAwait(false);
        var root = ParsePlaylist(rootText, rootUri);

        if (root.IsMaster)
        {
            _master = root;
            var best = SelectBest(root.Variants);
            if (best is null)
                throw new InvalidOperationException("La playlist HLS no contiene variantes de video.");

            _chosenVariant = best;
            var video = await LoadRenditionAsync(best.Uri!, "video", "video", "Video", 0, ct).ConfigureAwait(false);
            _renditions.Add(video);

            if (!string.IsNullOrWhiteSpace(best.AudioGroup))
            {
                var audioTags = root.Media
                    .Where(m => string.Equals(m.Type, "AUDIO", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(m.GroupId, best.AudioGroup, StringComparison.OrdinalIgnoreCase) &&
                                m.Uri is not null)
                    .ToList();

                for (var i = 0; i < audioTags.Count; i++)
                {
                    var tag = audioTags[i];
                    var audio = await LoadRenditionAsync(tag.Uri!, $"audio{i}", "audio", tag.Name, 0, ct).ConfigureAwait(false);
                    audio.IsDefaultAudio = tag.IsDefault || i == 0;
                    audio.Language = tag.Language;
                    _renditions.Add(audio);
                }
            }
        }
        else
        {
            var video = new HlsRendition { Id = "video", Kind = "video", PlaylistUri = rootUri, Name = "Video" };
            ParseMediaPlaylist(rootText, rootUri, video);
            _renditions.Add(video);
        }

        if (_renditions.Count == 0 || _renditions.All(r => r.Segments.Count == 0))
            throw new InvalidOperationException("La playlist HLS no contiene segmentos de video.");

        IsLive = _renditions.Any(r => r.IsLive);
        if (IsLive)
            throw new NotSupportedException("El stream HLS es en vivo; se usará el proxy en tiempo real.");

        _targetDuration = Math.Max(1, (int)Math.Ceiling(
            _renditions.SelectMany(r => r.Segments).Max(s => s.Duration)));

        PrepareCacheAndStates();
        StartWorkers();

        foreach (var rendition in _renditions)
        {
            for (var i = 0; i < rendition.Segments.Count; i++)
            {
                if (Volatile.Read(ref rendition.States[i]) == StatePending)
                {
                    Enqueue(rendition, i, 100_000L + i);
                }
            }
        }
    }

    /// <summary>Fase actual del motor: "downloading", "remuxing" o "done".</summary>
    public string Phase => _phase;

    public HlsProgressSnapshot GetProgress()
    {
        var total = _renditions.Sum(r => r.Segments.Count);
        var done = _renditions.Sum(r => Volatile.Read(ref r.CompletedCount));
        var bytes = _renditions.Sum(r => Interlocked.Read(ref r.DownloadedBytes));
        var networkBytes = Interlocked.Read(ref _networkBytes);

        long speed;
        lock (_speedLock)
        {
            var nowMs = _clock.ElapsedMilliseconds;
            if (_speedSamples.Count == 0 || nowMs - _speedLastSampleMs >= 120)
            {
                _speedSamples.Add((nowMs, networkBytes));
                _speedLastSampleMs = nowMs;
            }

            // Conservamos una muestra justo antes del borde de la ventana para
            // promediar los bytes realmente transferidos en el último segundo.
            while (_speedSamples.Count > 2 && _speedSamples[1].Ms <= nowMs - SpeedWindowMs)
            {
                _speedSamples.RemoveAt(0);
            }

            var oldest = _speedSamples[0];
            var dtMs = nowMs - oldest.Ms;
            speed = dtMs >= 250
                ? (long)Math.Round(Math.Max(0, networkBytes - oldest.Bytes) * 1000.0 / dtMs)
                : 0;
        }

        var isComplete = total > 0 && done >= total;
        if (isComplete && !string.Equals(_phase, "remuxing", StringComparison.Ordinal))
        {
            speed = 0;
        }

        return new HlsProgressSnapshot(
            total,
            done,
            bytes,
            Math.Max(0, speed),
            isComplete,
            ErrorMessage);
    }

    public Task<string?> GetPlaylistAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var file = (name ?? string.Empty).Trim().Trim('/');
        if (file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            file = file[..^5];
        }

        if (string.Equals(file, "master", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>(BuildMasterPlaylist());
        }

        var rendition = FindRendition(file);
        return Task.FromResult(rendition is null ? null : BuildMediaPlaylist(rendition));
    }

    public async Task<string?> EnsureSegmentAsync(string renditionId, int index, CancellationToken ct)
    {
        var rendition = FindRendition(renditionId);
        if (rendition is null || index < 0 || index >= rendition.Segments.Count)
        {
            return null;
        }

        var waiter = rendition.Waiters[index];
        if (waiter is null)
        {
            var created = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiter = Interlocked.CompareExchange(ref rendition.Waiters[index], created, null) ?? created;
        }

        if (Volatile.Read(ref rendition.States[index]) == StateDone)
        {
            return SegmentPath(rendition, index);
        }

        if (Volatile.Read(ref rendition.States[index]) == StateFailed)
        {
            Volatile.Write(ref rendition.States[index], StatePending);
            Interlocked.Exchange(ref rendition.Waiters[index], null);
            lock (_queueLock)
            {
                _enqueued.Remove((rendition, index));
            }
        }

        Enqueue(rendition, index, 0);

        try
        {
            using var registration = ct.Register(() => waiter.TrySetCanceled(ct));
            await waiter.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // El segmento falló; el reproductor puede reintentar la petición.
        }

        return Volatile.Read(ref rendition.States[index]) == StateDone
            ? SegmentPath(rendition, index)
            : null;
    }

    public async Task<string?> EnsureInitAsync(string renditionId, CancellationToken ct)
    {
        var rendition = FindRendition(renditionId);
        if (rendition?.InitUri is null || string.IsNullOrWhiteSpace(rendition.InitPath))
        {
            return null;
        }

        if (File.Exists(rendition.InitPath))
        {
            return rendition.InitPath;
        }

        await rendition.InitLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(rendition.InitPath))
            {
                return rendition.InitPath;
            }

            var bytes = await FetchBytesWithRetryAsync(
                rendition.InitUri,
                rendition.InitRangeOffset,
                rendition.InitRangeLength,
                ct).ConfigureAwait(false);

            var tmp = rendition.InitPath + ".part";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, rendition.InitPath, overwrite: true);
            return rendition.InitPath;
        }
        finally
        {
            rendition.InitLock.Release();
        }
    }

    public string GetSegmentContentType(string renditionId)
    {
        var rendition = FindRendition(renditionId);
        var ext = rendition?.SegmentExtension;
        return ext switch
        {
            ".ts" => "video/mp2t",
            ".aac" => "audio/aac",
            ".mp3" => "audio/mpeg",
            ".m4s" or ".mp4" or ".m4v" or ".cmfv" or ".cmfa" => rendition?.Kind == "audio" ? "audio/mp4" : "video/mp4",
            _ => "application/octet-stream"
        };
    }

    public async Task WaitForCompletionAsync(CancellationToken ct)
    {
        await WaitForAsync(ct).ConfigureAwait(false);
        if (!HasFailedSegments())
        {
            return;
        }

        // Un reintento global antes de darnos por vencidos.
        foreach (var rendition in _renditions)
        {
            for (var i = 0; i < rendition.States.Length; i++)
            {
                if (Volatile.Read(ref rendition.States[i]) != StateFailed)
                {
                    continue;
                }

                Volatile.Write(ref rendition.States[i], StatePending);
                lock (_queueLock)
                {
                    _enqueued.Remove((rendition, i));
                }
                Enqueue(rendition, i, 1_000_000L + i);
            }
        }

        await WaitForAsync(ct).ConfigureAwait(false);
        if (HasFailedSegments())
        {
            throw new InvalidOperationException(ErrorMessage ?? "Falló la descarga de uno o más segmentos HLS.");
        }
    }

    public async Task<string?> FinalizeDownloadAsync(string downloadsDir, string title, CancellationToken ct)
    {
        await WaitForCompletionAsync(ct).ConfigureAwait(false);

        // Todos los segmentos están en disco: desde aquí solo queda concatenar y
        // remuxear. La UI usa esta fase para no mostrar "descargando" al 100%.
        _phase = "remuxing";
        try
        {
            return await FinalizeCoreAsync(downloadsDir, title, ct).ConfigureAwait(false);
        }
        finally
        {
            _phase = "done";
        }
    }

    private async Task<string?> FinalizeCoreAsync(string downloadsDir, string title, CancellationToken ct)
    {
        Directory.CreateDirectory(downloadsDir);

        foreach (var r in _renditions)
        {
            if (r.InitUri is not null)
            {
                await EnsureInitAsync(r.Id, ct).ConfigureAwait(false);
            }
        }

        var safeName = SanitizeFileName(title);
        var video = _renditions.First(r => r.Kind == "video");
        var audios = _renditions.Where(r => r.Kind == "audio").ToList();

        if (audios.Count == 0)
        {
            if (video.IsFmp4)
            {
                var fmp4Dest = Path.Combine(downloadsDir, safeName + ".mp4");
                await ConcatRenditionAsync(video, fmp4Dest, ct).ConfigureAwait(false);
                return fmp4Dest;
            }

            // El TS intermedio vive en la caché: Descargas solo ve el archivo final.
            var tsPath = Path.Combine(CacheDir, safeName + ".ts");
            await ConcatRenditionAsync(video, tsPath, ct).ConfigureAwait(false);

            var mp4 = await TryConvertTsToMp4Async(tsPath, safeName, downloadsDir, ct).ConfigureAwait(false);
            if (mp4 is not null)
            {
                return mp4;
            }

            var dest = Path.Combine(downloadsDir, safeName + ".ts");
            MoveFileSafe(tsPath, dest);
            return dest;
        }

        var masterPath = WriteLocalDownloadPlaylists();
        var ffmpeg = ToolLocatorService.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(ffmpeg) && File.Exists(ffmpeg))
        {
            var dest = Path.Combine(downloadsDir, safeName + ".mp4");
            if (await TryFfmpegRemuxAsync(ffmpeg, masterPath, dest, ct).ConfigureAwait(false))
            {
                return dest;
            }

            // Respaldo directo: concatenar video + pista de audio principal y muxear sin pasar por el demuxer HLS
            var primaryAudio = audios.FirstOrDefault(a => a.IsDefaultAudio) ?? audios[0];
            var vidTmp = Path.Combine(CacheDir, "mux_video" + (video.IsFmp4 ? ".mp4" : ".ts"));
            var audTmp = Path.Combine(CacheDir, "mux_audio" + (primaryAudio.IsFmp4 ? ".mp4" : ".ts"));
            await ConcatRenditionAsync(video, vidTmp, ct).ConfigureAwait(false);
            await ConcatRenditionAsync(primaryAudio, audTmp, ct).ConfigureAwait(false);
            if (await TryFfmpegMuxTwoInputsAsync(ffmpeg, vidTmp, audTmp, dest, ct).ConfigureAwait(false))
            {
                try { File.Delete(vidTmp); } catch { }
                try { File.Delete(audTmp); } catch { }
                return dest;
            }
            try { File.Delete(vidTmp); } catch { }
            try { File.Delete(audTmp); } catch { }
        }

        // Sin ffmpeg no podemos mezclar audio y video en un solo archivo:
        // dejamos la carpeta HLS local, reproducible por la app.
        var folder = Path.Combine(downloadsDir, safeName);
        Directory.CreateDirectory(folder);

        foreach (var rendition in _renditions)
        {
            var destDir = Path.Combine(folder, rendition.Id);
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.EnumerateFiles(rendition.Dir))
            {
                File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
            }
            File.Copy(
                Path.Combine(CacheDir, rendition.Id + ".m3u8"),
                Path.Combine(folder, rendition.Id + ".m3u8"),
                overwrite: true);
        }

        File.Copy(masterPath, Path.Combine(folder, "master.m3u8"), overwrite: true);
        return Path.Combine(folder, "master.m3u8");
    }

    public void DeleteCache()
    {
        try
        {
            if (Directory.Exists(CacheDir))
            {
                Directory.Delete(CacheDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch { }

        try
        {
            await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }

    // =========================================================
    // CARGA Y PARSEO DE PLAYLISTS
    // =========================================================

    private async Task<HlsRendition> LoadRenditionAsync(
        Uri uri,
        string id,
        string kind,
        string? name,
        int depth,
        CancellationToken ct)
    {
        if (depth > 3)
        {
            throw new InvalidOperationException("Playlist HLS anidada demasiado profunda.");
        }

        var (text, finalUri) = await FetchTextAsync(uri, ct).ConfigureAwait(false);
        var parsed = ParsePlaylist(text, finalUri);

        if (parsed.IsMaster)
        {
            var best = SelectBest(parsed.Variants);
            if (best?.Uri is null)
            {
                throw new InvalidOperationException($"La variante HLS '{id}' no contiene streams.");
            }
            return await LoadRenditionAsync(best.Uri, id, kind, name, depth + 1, ct).ConfigureAwait(false);
        }

        var rendition = new HlsRendition
        {
            Id = id,
            Kind = kind,
            PlaylistUri = finalUri,
            Name = string.IsNullOrWhiteSpace(name) ? id : name
        };
        ParseMediaPlaylist(text, finalUri, rendition);
        return rendition;
    }

    private async Task<(string Text, Uri FinalUri)> FetchTextAsync(Uri uri, CancellationToken ct)
    {
        using var request = CreateRequest(uri, null, null, acceptPlaylist: true);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var finalUri = response.RequestMessage?.RequestUri ?? uri;

        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("La URL no devolvió una playlist HLS válida.");
        }

        return (text, finalUri);
    }

    private static HlsMasterInfo ParsePlaylist(string content, Uri baseUri)
    {
        var info = new HlsMasterInfo();
        var lines = content.Replace("\r\n", "\n").Split('\n');
        HlsVariant? pendingVariant = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (pendingVariant is not null && !line.StartsWith('#'))
            {
                pendingVariant.Uri = new Uri(baseUri, line);
                info.Variants.Add(pendingVariant);
                pendingVariant = null;
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                info.IsMaster = true;
                var attrs = ParseAttributeList(line["#EXT-X-STREAM-INF:".Length..]);
                pendingVariant = new HlsVariant
                {
                    Bandwidth = ParseLong(attrs.GetValueOrDefault("BANDWIDTH")),
                    Resolution = attrs.GetValueOrDefault("RESOLUTION"),
                    AudioGroup = attrs.GetValueOrDefault("AUDIO"),
                    Codecs = attrs.GetValueOrDefault("CODECS")
                };
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributeList(line["#EXT-X-MEDIA:".Length..]);
                var uriValue = attrs.GetValueOrDefault("URI");
                info.Media.Add(new HlsMediaTag
                {
                    Type = attrs.GetValueOrDefault("TYPE") ?? string.Empty,
                    GroupId = attrs.GetValueOrDefault("GROUP-ID") ?? string.Empty,
                    Name = attrs.GetValueOrDefault("NAME") ?? "Audio",
                    Language = attrs.GetValueOrDefault("LANGUAGE"),
                    IsDefault = string.Equals(attrs.GetValueOrDefault("DEFAULT"), "YES", StringComparison.OrdinalIgnoreCase),
                    Uri = !string.IsNullOrWhiteSpace(uriValue) && Uri.TryCreate(baseUri, uriValue, out var mediaUri)
                        ? mediaUri
                        : null
                });
            }
        }

        if (pendingVariant is not null && info.Variants.Count == 0)
        {
            info.IsMaster = false;
        }

        return info;
    }

    private static void ParseMediaPlaylist(string content, Uri baseUri, HlsRendition rendition)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        double pendingDuration = 0;
        long? pendingRangeLength = null;
        long? pendingRangeOffset = null;
        long rangeCursor = 0;
        HlsKey? currentKey = null;
        long mediaSequence = 0;
        long segmentIndex = 0;
        var endList = false;
        var playlistType = string.Empty;
        var hasMap = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                mediaSequence = ParseLong(line["#EXT-X-MEDIA-SEQUENCE:".Length..]);
                continue;
            }

            if (line.StartsWith("#EXT-X-PLAYLIST-TYPE:", StringComparison.OrdinalIgnoreCase))
            {
                playlistType = line["#EXT-X-PLAYLIST-TYPE:".Length..].Trim();
                continue;
            }

            if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
            {
                endList = true;
                continue;
            }

            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                rendition.PendingDiscontinuity = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributeList(line["#EXT-X-KEY:".Length..]);
                var method = attrs.GetValueOrDefault("METHOD") ?? "NONE";

                if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                {
                    currentKey = null;
                }
                else if (method.Equals("AES-128", StringComparison.OrdinalIgnoreCase))
                {
                    var keyUriValue = attrs.GetValueOrDefault("URI");
                    if (string.IsNullOrWhiteSpace(keyUriValue) ||
                        !Uri.TryCreate(baseUri, keyUriValue, out var keyUri))
                    {
                        throw new InvalidOperationException("Clave AES-128 HLS sin URI válida.");
                    }

                    var iv = attrs.TryGetValue("IV", out var ivValue) ? ParseHex(ivValue) : null;
                    currentKey = new HlsKey(keyUri, iv);
                }
                else
                {
                    throw new NotSupportedException($"Cifrado HLS '{method}' no soportado.");
                }
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var attrs = ParseAttributeList(line["#EXT-X-MAP:".Length..]);
                var mapValue = attrs.GetValueOrDefault("URI");
                if (!string.IsNullOrWhiteSpace(mapValue) && Uri.TryCreate(baseUri, mapValue, out var mapUri))
                {
                    hasMap = true;
                    rendition.InitUri = mapUri;
                    if (attrs.TryGetValue("BYTERANGE", out var byteRange))
                    {
                        var (length, offset) = ParseByteRange(byteRange, 0);
                        rendition.InitRangeLength = length;
                        rendition.InitRangeOffset = offset;
                    }
                }
                continue;
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
            {
                var (length, offset) = ParseByteRange(line["#EXT-X-BYTERANGE:".Length..], rangeCursor);
                pendingRangeLength = length;
                pendingRangeOffset = offset;
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["#EXTINF:".Length..];
                var comma = value.IndexOf(',');
                if (comma >= 0)
                {
                    value = value[..comma];
                }
                pendingDuration = double.TryParse(
                    value.Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var parsed)
                    ? parsed
                    : 0;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            var segment = new HlsSegment
            {
                Uri = new Uri(baseUri, line),
                Duration = pendingDuration > 0 ? pendingDuration : 1,
                ByteRangeLength = pendingRangeLength,
                ByteRangeOffset = pendingRangeOffset,
                Key = currentKey,
                Sequence = mediaSequence + segmentIndex,
                DiscontinuityBefore = rendition.PendingDiscontinuity
            };

            if (pendingRangeLength is > 0)
            {
                rangeCursor = (pendingRangeOffset ?? 0) + pendingRangeLength.Value;
            }

            rendition.Segments.Add(segment);
            rendition.PendingDiscontinuity = false;
            pendingDuration = 0;
            pendingRangeLength = null;
            pendingRangeOffset = null;
            segmentIndex++;
        }

        rendition.IsLive = !endList &&
            !string.Equals(playlistType, "VOD", StringComparison.OrdinalIgnoreCase);
        rendition.MediaSequence = mediaSequence;

        if (rendition.Segments.Count > 0)
        {
            var ext = Path.GetExtension(rendition.Segments[0].Uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                rendition.SegmentExtension = ext.ToLowerInvariant();
            }
        }

        var isFmp4Extension = rendition.SegmentExtension is ".m4s" or ".mp4" or ".m4v" or ".cmfv" or ".cmfa";
        rendition.IsFmp4 = isFmp4Extension ||
            (hasMap && (string.IsNullOrWhiteSpace(rendition.SegmentExtension) || rendition.SegmentExtension == ".m3u8"));

        if (rendition.IsFmp4)
        {
            if (!isFmp4Extension)
            {
                rendition.SegmentExtension = ".m4s";
            }
        }
        else if (string.IsNullOrWhiteSpace(rendition.SegmentExtension) || rendition.SegmentExtension == ".m3u8")
        {
            rendition.SegmentExtension = ".ts";
        }
    }

    private static HlsVariant? SelectBest(IReadOnlyList<HlsVariant> variants)
    {
        return variants
            .Where(v => v.Uri is not null)
            .OrderByDescending(v => ParseResolutionPixels(v.Resolution))
            .ThenByDescending(v => v.Bandwidth)
            .FirstOrDefault();
    }

    // =========================================================
    // CACHÉ Y DESCARGA PARALELA
    // =========================================================

    private void PrepareCacheAndStates()
    {
        Directory.CreateDirectory(CacheDir);

        foreach (var rendition in _renditions)
        {
            rendition.Dir = Path.Combine(CacheDir, rendition.Id);
            Directory.CreateDirectory(rendition.Dir);
            rendition.States = new int[rendition.Segments.Count];
            rendition.Waiters = new TaskCompletionSource<bool>?[rendition.Segments.Count];

            if (rendition.InitUri is not null)
            {
                rendition.InitPath = Path.Combine(
                    rendition.Dir,
                    "init" + (rendition.IsFmp4 ? ".mp4" : ".bin"));
            }

            for (var i = 0; i < rendition.Segments.Count; i++)
            {
                try
                {
                    var path = SegmentPath(rendition, i);
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var length = new FileInfo(path).Length;
                    if (length <= 0)
                    {
                        continue;
                    }

                    Volatile.Write(ref rendition.States[i], StateDone);
                    Interlocked.Increment(ref rendition.CompletedCount);
                    Interlocked.Add(ref rendition.DownloadedBytes, length);
                }
                catch
                {
                }
            }
        }
    }

    private void StartWorkers()
    {
        var count = Math.Max(1, _workerCount);
        for (var i = 0; i < count; i++)
        {
            _workers.Add(Task.Run(WorkerLoopAsync));
        }
    }

    private void Enqueue(HlsRendition rendition, int index, long priority)
    {
        if (_disposed || Volatile.Read(ref rendition.States[index]) != StatePending)
        {
            return;
        }

        lock (_queueLock)
        {
            if (!_enqueued.Add((rendition, index)))
            {
                return;
            }
            _queue.Enqueue(new WorkItem(rendition, index), priority);
        }

        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task WorkerLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            WorkItem item;
            lock (_queueLock)
            {
                _queue.TryDequeue(out item, out _);
            }

            if (item.Rendition is null)
            {
                try
                {
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            try
            {
                await DownloadSegmentAsync(item.Rendition, item.Index, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // DownloadSegmentAsync ya registra el error y marca el segmento.
            }
        }
    }

    private async Task DownloadSegmentAsync(HlsRendition rendition, int index, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref rendition.States[index], StateDownloading, StatePending) != StatePending)
        {
            return;
        }

        try
        {
            var segment = rendition.Segments[index];
            var bytes = await FetchBytesWithRetryAsync(
                segment.Uri,
                segment.ByteRangeOffset,
                segment.ByteRangeLength,
                ct).ConfigureAwait(false);

            if (segment.Key is not null)
            {
                var key = await GetKeyAsync(segment.Key.Uri, ct).ConfigureAwait(false);
                bytes = DecryptAes128(bytes, key, segment.Key.Iv ?? SequenceToIv(segment.Sequence));
            }

            var path = SegmentPath(rendition, index);
            var tmp = path + ".part";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);

            Interlocked.Add(ref rendition.DownloadedBytes, bytes.Length);
            Interlocked.Increment(ref rendition.CompletedCount);
            Volatile.Write(ref rendition.States[index], StateDone);
            rendition.Waiters[index]?.TrySetResult(true);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref rendition.States[index], StatePending);
            lock (_queueLock)
            {
                _enqueued.Remove((rendition, index));
            }
            throw;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref rendition.States[index], StateFailed);
            rendition.Waiters[index]?.TrySetException(ex);
            lock (_errorLock)
            {
                _error ??= ex.Message;
            }
            lock (_queueLock)
            {
                _enqueued.Remove((rendition, index));
            }
        }
    }

    private async Task<byte[]> FetchBytesWithRetryAsync(
        Uri uri,
        long? rangeStart,
        long? rangeLength,
        CancellationToken ct)
    {
        Exception? lastError = null;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var request = CreateRequest(uri, rangeStart, rangeLength, acceptPlaylist: false);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} al descargar segmento HLS.");
                }

                // Se contabilizan los bytes según llegan para que la velocidad
                // no dependa de cuándo termina cada segmento.
                var buffer = new byte[64 * 1024];
                using var accumulated = new MemoryStream();
                await using (var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        accumulated.Write(buffer, 0, read);
                        Interlocked.Add(ref _networkBytes, read);
                    }
                }

                var bytes = accumulated.ToArray();

                if (rangeLength is > 0 &&
                    response.StatusCode == HttpStatusCode.OK &&
                    bytes.Length > rangeLength.Value)
                {
                    var start = (int)Math.Clamp(rangeStart ?? 0, 0, bytes.Length);
                    var length = (int)Math.Min(rangeLength.Value, bytes.Length - start);
                    return bytes[start..(start + length)];
                }

                return bytes;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), ct).ConfigureAwait(false);
                }
            }
        }

        throw lastError ?? new HttpRequestException("No se pudo descargar el segmento HLS.");
    }

    private Task<byte[]> GetKeyAsync(Uri keyUri, CancellationToken ct)
    {
        var key = keyUri.ToString();
        return _keyTasks.GetOrAdd(key, _ => FetchKeyAsync(keyUri, ct));
    }

    private async Task<byte[]> FetchKeyAsync(Uri keyUri, CancellationToken ct)
    {
        try
        {
            using var request = CreateRequest(keyUri, null, null, acceptPlaylist: false);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 16)
            {
                throw new InvalidOperationException("Clave AES-128 HLS inválida.");
            }

            return bytes.Length == 16 ? bytes : bytes[..16];
        }
        catch
        {
            _keyTasks.TryRemove(keyUri.ToString(), out _);
            throw;
        }
    }

    private HttpRequestMessage CreateRequest(
        Uri uri,
        long? rangeStart,
        long? rangeLength,
        bool acceptPlaylist)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd(UserAgent);

        if (!string.IsNullOrWhiteSpace(_referer))
        {
            request.Headers.TryAddWithoutValidation("Referer", _referer);
            if (Uri.TryCreate(_referer, UriKind.Absolute, out var refererUri))
            {
                request.Headers.TryAddWithoutValidation(
                    "Origin",
                    $"{refererUri.Scheme}://{refererUri.Authority}");
            }
        }

        request.Headers.TryAddWithoutValidation(
            "Accept",
            acceptPlaylist
                ? "application/vnd.apple.mpegurl,application/x-mpegURL,text/plain,*/*"
                : "*/*");

        if (rangeLength is > 0)
        {
            var start = rangeStart ?? 0;
            request.Headers.Range = new RangeHeaderValue(start, start + rangeLength.Value - 1);
        }

        return request;
    }

    private async Task WaitForAsync(CancellationToken ct)
    {
        while (true)
        {
            if (_cts.IsCancellationRequested)
            {
                throw new OperationCanceledException();
            }

            ct.ThrowIfCancellationRequested();

            if (_renditions.All(r => Volatile.Read(ref r.CompletedCount) >= r.Segments.Count))
            {
                return;
            }

            if (HasFailedSegments())
            {
                return;
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    private bool HasFailedSegments()
    {
        foreach (var rendition in _renditions)
        {
            for (var i = 0; i < rendition.States.Length; i++)
            {
                if (Volatile.Read(ref rendition.States[i]) == StateFailed)
                {
                    return true;
                }
            }
        }
        return false;
    }

    // =========================================================
    // PLAYLISTS LOCALES
    // =========================================================

    private string BuildMasterPlaylist()
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:3");

        var audioRenditions = _renditions.Where(r => r.Kind == "audio").ToList();
        foreach (var audio in audioRenditions)
        {
            var language = string.IsNullOrWhiteSpace(audio.Language)
                ? string.Empty
                : $",LANGUAGE=\"{EscapeAttribute(audio.Language)}\"";
            sb.AppendLine(
                $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"{EscapeAttribute(audio.Name)}\"," +
                $"DEFAULT={(audio.IsDefaultAudio ? "YES" : "NO")},AUTOSELECT=YES{language}," +
                $"URI=\"{RenditionPath(audio)}\"");
        }

        var attributes = new List<string>
        {
            $"BANDWIDTH={Math.Max(1, _chosenVariant?.Bandwidth ?? 0)}"
        };
        if (!string.IsNullOrWhiteSpace(_chosenVariant?.Resolution))
        {
            attributes.Add($"RESOLUTION={_chosenVariant!.Resolution}");
        }
        if (!string.IsNullOrWhiteSpace(_chosenVariant?.Codecs))
        {
            attributes.Add($"CODECS=\"{EscapeAttribute(_chosenVariant!.Codecs!)}\"");
        }
        if (audioRenditions.Count > 0)
        {
            attributes.Add("AUDIO=\"aud\"");
        }

        sb.AppendLine($"#EXT-X-STREAM-INF:{string.Join(",", attributes)}");
        sb.AppendLine(RenditionPath(_renditions.First(r => r.Kind == "video")));
        return sb.ToString();
    }

    private string BuildMediaPlaylist(HlsRendition rendition)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine($"#EXT-X-VERSION:{(rendition.IsFmp4 ? 7 : 3)}");
        sb.AppendLine($"#EXT-X-TARGETDURATION:{_targetDuration}");
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");

        if (rendition.InitUri is not null)
        {
            sb.AppendLine(
                $"#EXT-X-MAP:URI=\"/api/hls-local/{Uri.EscapeDataString(_sessionId)}/{rendition.Id}/init\"");
        }

        for (var i = 0; i < rendition.Segments.Count; i++)
        {
            var segment = rendition.Segments[i];
            if (segment.DiscontinuityBefore)
            {
                sb.AppendLine("#EXT-X-DISCONTINUITY");
            }
            sb.AppendLine($"#EXTINF:{segment.Duration.ToString("0.###", CultureInfo.InvariantCulture)},");
            sb.AppendLine($"/api/hls-local/{Uri.EscapeDataString(_sessionId)}/{rendition.Id}/seg/{i}");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    private string WriteLocalDownloadPlaylists()
    {
        var audioRenditions = _renditions.Where(r => r.Kind == "audio").ToList();
        var master = new StringBuilder();
        master.AppendLine("#EXTM3U");
        master.AppendLine("#EXT-X-VERSION:3");

        foreach (var audio in audioRenditions)
        {
            master.AppendLine(
                $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"{EscapeAttribute(audio.Name)}\"," +
                $"DEFAULT={(audio.IsDefaultAudio ? "YES" : "NO")},AUTOSELECT=YES,URI=\"{audio.Id}.m3u8\"");
        }

        var attributes = new List<string>
        {
            $"BANDWIDTH={Math.Max(1, _chosenVariant?.Bandwidth ?? 0)}"
        };
        if (!string.IsNullOrWhiteSpace(_chosenVariant?.Resolution))
        {
            attributes.Add($"RESOLUTION={_chosenVariant!.Resolution}");
        }
        if (audioRenditions.Count > 0)
        {
            attributes.Add("AUDIO=\"aud\"");
        }

        master.AppendLine($"#EXT-X-STREAM-INF:{string.Join(",", attributes)}");
        master.AppendLine("video.m3u8");

        var masterPath = Path.Combine(CacheDir, "master.m3u8");
        File.WriteAllText(masterPath, master.ToString(), new UTF8Encoding(false));

        foreach (var rendition in _renditions)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");
            sb.AppendLine($"#EXT-X-VERSION:{(rendition.IsFmp4 ? 7 : 3)}");
            sb.AppendLine($"#EXT-X-TARGETDURATION:{_targetDuration}");
            sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
            sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");

            if (rendition.InitUri is not null)
            {
                sb.AppendLine(
                    $"#EXT-X-MAP:URI=\"{rendition.Id}/init{(rendition.IsFmp4 ? ".mp4" : ".bin")}\"");
            }

            for (var i = 0; i < rendition.Segments.Count; i++)
            {
                var segment = rendition.Segments[i];
                if (segment.DiscontinuityBefore)
                {
                    sb.AppendLine("#EXT-X-DISCONTINUITY");
                }
                sb.AppendLine($"#EXTINF:{segment.Duration.ToString("0.###", CultureInfo.InvariantCulture)},");
                sb.AppendLine($"{rendition.Id}/{Path.GetFileName(SegmentPath(rendition, i))}");
            }

            sb.AppendLine("#EXT-X-ENDLIST");
            File.WriteAllText(
                Path.Combine(CacheDir, rendition.Id + ".m3u8"),
                sb.ToString(),
                new UTF8Encoding(false));
        }

        return masterPath;
    }

    private string RenditionPath(HlsRendition rendition)
        => $"/api/hls-local/{Uri.EscapeDataString(_sessionId)}/{rendition.Id}.m3u8";

    private static string SegmentPath(HlsRendition rendition, int index)
        => Path.Combine(rendition.Dir, $"seg_{index:D5}{rendition.SegmentExtension}");

    // =========================================================
    // EMPAQUETADO FINAL
    // =========================================================

    private static async Task ConcatRenditionAsync(HlsRendition rendition, string destinationPath, CancellationToken ct)
    {
        var tmp = destinationPath + ".part";

        try
        {
            await using (var output = new FileStream(
                tmp,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                1 << 20,
                FileOptions.Asynchronous))
            {
                if (rendition.IsFmp4 &&
                    !string.IsNullOrWhiteSpace(rendition.InitPath) &&
                    File.Exists(rendition.InitPath))
                {
                    await CopyFileAsync(rendition.InitPath, output, ct).ConfigureAwait(false);
                }

                for (var i = 0; i < rendition.Segments.Count; i++)
                {
                    await CopyFileAsync(SegmentPath(rendition, i), output, ct).ConfigureAwait(false);
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tmp, destinationPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }
            throw;
        }
    }

    private static void MoveFileSafe(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: true);
        }
        catch (IOException)
        {
            // Volúmenes distintos: copiar y borrar el origen.
            File.Copy(source, destination, overwrite: true);
            try { File.Delete(source); } catch { }
        }
    }

    private static async Task CopyFileAsync(string path, Stream destination, CancellationToken ct)
    {
        await using var source = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1 << 20,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, 1 << 20, ct).ConfigureAwait(false);
    }

    private static async Task<string?> TryConvertTsToMp4Async(
        string tsPath,
        string safeName,
        string downloadsDir,
        CancellationToken ct)
    {
        var mp4Path = Path.Combine(downloadsDir, safeName + ".mp4");

        // 1. Remux nativo de la plataforma (Android: MediaExtractor + MediaMuxer).
        var hook = PlatformRemuxHook;
        if (hook is not null)
        {
            try
            {
                if (await hook(tsPath, mp4Path, ct).ConfigureAwait(false) &&
                    File.Exists(mp4Path) &&
                    new FileInfo(mp4Path).Length > 0)
                {
                    try { File.Delete(tsPath); } catch { }
                    return mp4Path;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        // 2. ffmpeg en Windows (remux sin recodificar).
        var ffmpeg = ToolLocatorService.FfmpegPath;
        if (!string.IsNullOrWhiteSpace(ffmpeg) && File.Exists(ffmpeg))
        {
            try
            {
                if (await TryFfmpegRemuxAsync(ffmpeg, tsPath, mp4Path, ct).ConfigureAwait(false))
                {
                    try { File.Delete(tsPath); } catch { }
                    return mp4Path;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        return null;
    }

    private static async Task<bool> TryFfmpegRemuxAsync(
        string ffmpeg,
        string inputPath,
        string destinationPath,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var tmp = destinationPath + ".part.mp4";
            var isPlaylist = inputPath.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            var inputOptions = isPlaylist ? "-protocol_whitelist file,crypto,data,pipe -allowed_extensions ALL " : string.Empty;
            var args = $"-y -hide_banner -loglevel error {inputOptions}-i \"{inputPath}\" -c copy";
            if (attempt == 1)
            {
                args += " -bsf:a aac_adtstoasc";
            }
            args += $" \"{tmp}\"";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            var errorTask = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            _ = await errorTask.ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, destinationPath, overwrite: true);
                return true;
            }

            try { File.Delete(tmp); } catch { }
        }

        return false;
    }

    private static async Task<bool> TryFfmpegMuxTwoInputsAsync(
        string ffmpeg,
        string videoInputPath,
        string audioInputPath,
        string destinationPath,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var tmp = destinationPath + ".part.mp4";
            var audioCodecArgs = attempt switch
            {
                0 => "-c:a copy",
                1 => "-c:a copy -bsf:a aac_adtstoasc",
                _ => "-c:a aac -b:a 128k"
            };
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoInputPath);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(audioInputPath);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("1:a:0");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("copy");
            foreach (var tok in audioCodecArgs.Split(' '))
                psi.ArgumentList.Add(tok);
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(tmp);

            using var process = Process.Start(psi);
            if (process is null) return false;

            var errorTask = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            _ = await errorTask.ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, destinationPath, overwrite: true);
                return true;
            }

            try { File.Delete(tmp); } catch { }
        }
        return false;
    }

    // =========================================================
    // UTILIDADES
    // =========================================================

    private HlsRendition? FindRendition(string id)
        => _renditions.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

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

    private static string EscapeAttribute(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static long ParseLong(string? value)
        => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static long ParseResolutionPixels(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return 0;
        }

        var separator = resolution.IndexOf('x');
        if (separator <= 0)
        {
            return 0;
        }

        return long.TryParse(resolution[..separator], NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) &&
               long.TryParse(resolution[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var height)
            ? width * height
            : 0;
    }

    private static (long Length, long Offset) ParseByteRange(string value, long cursor)
    {
        var at = value.IndexOf('@');
        if (at >= 0)
        {
            return (ParseLong(value[..at]), ParseLong(value[(at + 1)..]));
        }
        return (ParseLong(value), cursor);
    }

    private static Dictionary<string, string> ParseAttributeList(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;

        while (index < value.Length)
        {
            while (index < value.Length && (value[index] == ',' || char.IsWhiteSpace(value[index])))
            {
                index++;
            }

            if (index >= value.Length)
            {
                break;
            }

            var keyStart = index;
            while (index < value.Length && value[index] != '=')
            {
                index++;
            }

            if (index >= value.Length)
            {
                break;
            }

            var key = value[keyStart..index].Trim();
            index++;

            string attributeValue;
            if (index < value.Length && value[index] == '"')
            {
                index++;
                var valueStart = index;
                while (index < value.Length && value[index] != '"')
                {
                    index++;
                }
                attributeValue = value[valueStart..index];
                if (index < value.Length)
                {
                    index++;
                }
            }
            else
            {
                var valueStart = index;
                while (index < value.Length && value[index] != ',')
                {
                    index++;
                }
                attributeValue = value[valueStart..index].Trim();
            }

            result[key] = attributeValue;
        }

        return result;
    }

    private static byte[] ParseHex(string value)
    {
        var hex = value.Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            hex = hex[2..];
        }

        if (hex.Length == 0)
        {
            return new byte[16];
        }

        if (hex.Length % 2 != 0)
        {
            hex = "0" + hex;
        }

        var bytes = Convert.FromHexString(hex);
        if (bytes.Length == 16)
        {
            return bytes;
        }

        var iv = new byte[16];
        Array.Copy(bytes, 0, iv, Math.Max(0, 16 - bytes.Length), Math.Min(16, bytes.Length));
        return iv;
    }

    private static byte[] SequenceToIv(long sequence)
    {
        var iv = new byte[16];
        for (var i = 15; i >= 0 && sequence > 0; i--)
        {
            iv[i] = (byte)(sequence & 0xFF);
            sequence >>= 8;
        }
        return iv;
    }

    private static byte[] DecryptAes128(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(data, 0, data.Length);
    }

    private readonly record struct WorkItem(HlsRendition? Rendition, int Index);

    private sealed record HlsKey(Uri Uri, byte[]? Iv);

    private sealed class HlsMasterInfo
    {
        public bool IsMaster { get; set; }
        public List<HlsVariant> Variants { get; } = [];
        public List<HlsMediaTag> Media { get; } = [];
    }

    private sealed class HlsVariant
    {
        public Uri? Uri { get; set; }
        public long Bandwidth { get; init; }
        public string? Resolution { get; init; }
        public string? AudioGroup { get; init; }
        public string? Codecs { get; init; }
    }

    private sealed class HlsMediaTag
    {
        public string Type { get; init; } = string.Empty;
        public string GroupId { get; init; } = string.Empty;
        public string Name { get; init; } = "Audio";
        public string? Language { get; init; }
        public bool IsDefault { get; init; }
        public Uri? Uri { get; init; }
    }

    private sealed class HlsRendition
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = "video";
        public string Name { get; set; } = string.Empty;
        public string? Language { get; set; }
        public bool IsDefaultAudio { get; set; }
        public Uri PlaylistUri { get; init; } = null!;
        public List<HlsSegment> Segments { get; } = [];
        public Uri? InitUri { get; set; }
        public long? InitRangeLength { get; set; }
        public long? InitRangeOffset { get; set; }
        public bool IsFmp4 { get; set; }
        public bool IsLive { get; set; }
        public long MediaSequence { get; set; }
        public string SegmentExtension { get; set; } = ".ts";
        public string Dir { get; set; } = string.Empty;
        public string InitPath { get; set; } = string.Empty;
        public int[] States { get; set; } = [];
        public TaskCompletionSource<bool>?[] Waiters { get; set; } = [];
        public int CompletedCount;
        public long DownloadedBytes;
        public bool PendingDiscontinuity { get; set; }
        public SemaphoreSlim InitLock { get; } = new(1, 1);
    }

    private sealed class HlsSegment
    {
        public Uri Uri { get; init; } = null!;
        public double Duration { get; init; }
        public long? ByteRangeLength { get; init; }
        public long? ByteRangeOffset { get; init; }
        public HlsKey? Key { get; init; }
        public long Sequence { get; init; }
        public bool DiscontinuityBefore { get; init; }
    }
}

public sealed record HlsProgressSnapshot(
    int TotalSegments,
    int CompletedSegments,
    long DownloadedBytes,
    long SpeedBytesPerSecond,
    bool IsComplete,
    string? Error)
{
    public double Percent => TotalSegments > 0
        ? Math.Clamp((double)CompletedSegments / TotalSegments * 100.0, 0, 100)
        : 0;
}
