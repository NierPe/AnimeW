using System.IO;
using Microsoft.Win32.SafeHandles;
using MonoTorrent;
using MonoTorrent.Client;

namespace AnimeW.Services;

/// <summary>
/// Stream adaptable de alto rendimiento que conecta MonoTorrent con LibVLC (StreamMediaInput).
/// Implementa:
/// 1) Lectura directa desde disco (0 ms) mediante SafeFileHandle compartido cuando los bloques están verificados.
/// 2) Prefetcher secuencial en segundo plano que mantiene un colchón de 25 MB por delante de la reproducción,
///    forzando al swarm a descargar a máxima velocidad de línea sin parar ni congelar la imagen.
/// 3) Cancelación instantánea (0 ms) al cambiar de capítulo o salir al catálogo.
/// </summary>
public sealed class CancellableTorrentStream : Stream
{
    private readonly TorrentManager _manager;
    private readonly ITorrentManagerFile _file;
    private readonly Stream _inner;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sync = new();
    private readonly object _handleLock = new();

    private SafeFileHandle? _sharedHandle;
    private long _position;
    private bool _disposed;
    private bool _prefetchStarted;

    public CancellableTorrentStream(TorrentManager manager, ITorrentManagerFile file, Stream inner)
    {
        _manager = manager;
        _file = file;
        _inner = inner;
        _position = 0;
    }

    public override bool CanRead => !_disposed && !_cts.IsCancellationRequested;
    public override bool CanSeek => !_disposed && !_cts.IsCancellationRequested;
    public override bool CanWrite => false;
    public override long Length => _file.Length;

    public override long Position
    {
        get => Interlocked.Read(ref _position);
        set => Seek(value, SeekOrigin.Begin);
    }

    public void CancelImmediately()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
        }
    }

    private SafeFileHandle? GetOrCreateSharedHandle()
    {
        if (_sharedHandle is { IsInvalid: false, IsClosed: false }) return _sharedHandle;
        lock (_handleLock)
        {
            if (_sharedHandle is { IsInvalid: false, IsClosed: false }) return _sharedHandle;
            if (!File.Exists(_file.FullPath)) return null;

            try
            {
                _sharedHandle = File.OpenHandle(
                    _file.FullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch
            {
                _sharedHandle = null;
            }
            return _sharedHandle;
        }
    }

    public void StartLookaheadPrefetch()
    {
        if (_prefetchStarted) return;
        _prefetchStarted = true;

        _ = Task.Run(async () =>
        {
            var prefetchBuffer = new byte[256 * 1024]; // Bloques de 256 KiB
            while (!_disposed && !_cts.IsCancellationRequested)
            {
                try
                {
                    var playerPos = Interlocked.Read(ref _position);
                    var lookaheadTarget = Math.Min(_file.Length, playerPos + (25 * 1024 * 1024));

                    var checkPos = playerPos;
                    while (checkPos < lookaheadTarget && ArePiecesVerified(checkPos, 32768))
                    {
                        checkPos += 32768;
                    }

                    if (checkPos < lookaheadTarget)
                    {
                        lock (_sync)
                        {
                            if (_disposed || _cts.IsCancellationRequested) break;
                            if (_inner.Position != checkPos)
                            {
                                _inner.Position = checkPos;
                            }
                        }

                        var readLen = (int)Math.Min(prefetchBuffer.Length, lookaheadTarget - checkPos);
                        _ = await _inner.ReadAsync(prefetchBuffer.AsMemory(0, readLen), _cts.Token);
                    }
                    else
                    {
                        // Si ya tenemos 25 MB de margen por delante, esperar un instante
                        await Task.Delay(120, _cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(200, _cts.Token); } catch { break; }
                }
            }
        }, _cts.Token);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed || _cts.IsCancellationRequested || count <= 0)
        {
            return 0;
        }

        var pos = Interlocked.Read(ref _position);
        if (pos >= _file.Length)
        {
            return 0;
        }

        var toRead = (int)Math.Min(count, _file.Length - pos);

        // 1) Vía ultrarrápida: lectura directa desde disco con handle compartido
        // cuando los bloques ya están verificados (no mueve _inner.Position ni resetea peticiones)
        if (ArePiecesVerified(pos, toRead))
        {
            var handle = GetOrCreateSharedHandle();
            if (handle is not null)
            {
                try
                {
                    var directRead = RandomAccess.Read(handle, buffer.AsSpan(offset, toRead), pos);
                    if (directRead > 0)
                    {
                        Interlocked.Add(ref _position, directRead);
                        return directRead;
                    }
                }
                catch
                {
                    // Fallback a lectura gestionada
                }
            }
        }

        // 2) Lectura en vivo desde los peers vía StreamProvider
        lock (_sync)
        {
            if (_disposed || _cts.IsCancellationRequested)
            {
                return 0;
            }

            try
            {
                if (_inner.Position != pos)
                {
                    _inner.Position = pos;
                }

                var bytesRead = _inner.ReadAsync(buffer.AsMemory(offset, toRead), _cts.Token)
                    .GetAwaiter()
                    .GetResult();

                if (bytesRead > 0)
                {
                    Interlocked.Exchange(ref _position, pos + bytesRead);
                }

                return bytesRead;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var basePos = origin switch
        {
            SeekOrigin.Begin => 0L,
            SeekOrigin.Current => Interlocked.Read(ref _position),
            SeekOrigin.End => _file.Length,
            _ => 0L
        };

        var next = Math.Clamp(basePos + offset, 0L, _file.Length);
        Interlocked.Exchange(ref _position, next);
        return next;
    }

    private bool ArePiecesVerified(long offset, int length)
    {
        if (length <= 0 || _manager.Torrent is null) return false;
        var pieceLen = _manager.Torrent.PieceLength;
        if (pieceLen <= 0) return false;

        var globalStart = _file.OffsetInTorrent + offset;
        var globalEnd = globalStart + length - 1;

        var firstRel = (int)(globalStart / pieceLen) - _file.StartPieceIndex;
        var lastRel = (int)(globalEnd / pieceLen) - _file.StartPieceIndex;

        if (firstRel < 0 || lastRel >= _file.BitField.Length)
        {
            return false;
        }

        for (var p = firstRel; p <= lastRel; p++)
        {
            if (!_file.BitField[p])
            {
                return false;
            }
        }

        return true;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        CancelImmediately();

        if (disposing)
        {
            try
            {
                _inner.Dispose();
            }
            catch
            {
            }

            lock (_handleLock)
            {
                try
                {
                    _sharedHandle?.Dispose();
                }
                catch
                {
                }
                _sharedHandle = null;
            }

            _cts.Dispose();
        }

        base.Dispose(disposing);
    }
}
