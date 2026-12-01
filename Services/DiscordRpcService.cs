using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AnimeW.Services;

public sealed class DiscordRpcService : IDisposable
{
    private const string DefaultClientId = "1219364857391845446";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private bool _disposed;

    public void UpdateWatching(string animeTitle, string? episodeTag, string? coverUrl, long positionMs, long durationMs)
    {
        if (_disposed || string.IsNullOrWhiteSpace(animeTitle)) return;

        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!await EnsureConnectedAsync().ConfigureAwait(false) || _pipe is null)
                    return;

                var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var startUnix = nowUnix - Math.Max(0, positionMs / 1000);
                var endUnix = durationMs > positionMs ? nowUnix + ((durationMs - positionMs) / 1000) : (long?)null;

                var stateText = string.IsNullOrWhiteSpace(episodeTag) ? "Viendo en AnimeW" : episodeTag;
                var largeImage = !string.IsNullOrWhiteSpace(coverUrl) && coverUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? coverUrl
                    : null;

                var payload = new
                {
                    cmd = "SET_ACTIVITY",
                    args = new
                    {
                        pid = Environment.ProcessId,
                        activity = new
                        {
                            details = animeTitle.Length > 120 ? animeTitle[..120] : animeTitle,
                            state = stateText.Length > 120 ? stateText[..120] : stateText,
                            timestamps = endUnix.HasValue
                                ? new { start = startUnix, end = endUnix.Value }
                                : (object)new { start = startUnix },
                            assets = largeImage is not null
                                ? new { large_image = largeImage, large_text = "AnimeW Streaming" }
                                : null
                        }
                    },
                    nonce = Guid.NewGuid().ToString("N")
                };

                await WriteFrameAsync(_pipe, 1, JsonSerializer.Serialize(payload)).ConfigureAwait(false);
                await TryDrainOneFrameAsync(_pipe).ConfigureAwait(false);
            }
            catch
            {
                ClosePipe();
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    public void Clear()
    {
        if (_disposed) return;

        _ = Task.Run(async () =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_pipe is not { IsConnected: true }) return;

                var payload = new
                {
                    cmd = "SET_ACTIVITY",
                    args = new
                    {
                        pid = Environment.ProcessId,
                        activity = (object?)null
                    },
                    nonce = Guid.NewGuid().ToString("N")
                };

                await WriteFrameAsync(_pipe, 1, JsonSerializer.Serialize(payload)).ConfigureAwait(false);
                await TryDrainOneFrameAsync(_pipe).ConfigureAwait(false);
            }
            catch
            {
                ClosePipe();
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    private async Task<bool> EnsureConnectedAsync()
    {
        if (_pipe is { IsConnected: true })
            return true;

        ClosePipe();

        for (var i = 0; i <= 9; i++)
        {
            NamedPipeClientStream? candidate = null;
            try
            {
                candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                await candidate.ConnectAsync(160).ConfigureAwait(false);

                var handshake = JsonSerializer.Serialize(new { v = 1, client_id = DefaultClientId });
                await WriteFrameAsync(candidate, 0, handshake).ConfigureAwait(false);
                await TryDrainOneFrameAsync(candidate).ConfigureAwait(false);

                _pipe = candidate;
                return true;
            }
            catch
            {
                try { candidate?.Dispose(); } catch { }
            }
        }

        return false;
    }

    private static async Task WriteFrameAsync(Stream stream, int opcode, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = new byte[8];
        BitConverter.TryWriteBytes(header.AsSpan(0, 4), opcode);
        BitConverter.TryWriteBytes(header.AsSpan(4, 4), body.Length);

        await stream.WriteAsync(header).ConfigureAwait(false);
        await stream.WriteAsync(body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static async Task TryDrainOneFrameAsync(Stream stream)
    {
        using var cts = new CancellationTokenSource(250);
        var header = new byte[8];
        var read = await stream.ReadAsync(header, cts.Token).ConfigureAwait(false);
        if (read < 8) return;
        var len = BitConverter.ToInt32(header, 4);
        if (len <= 0 || len > 65536) return;
        var buf = new byte[len];
        var offset = 0;
        while (offset < len)
        {
            var n = await stream.ReadAsync(buf.AsMemory(offset, len - offset), cts.Token).ConfigureAwait(false);
            if (n <= 0) break;
            offset += n;
        }
    }

    private void ClosePipe()
    {
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClosePipe();
        _gate.Dispose();
    }
}
