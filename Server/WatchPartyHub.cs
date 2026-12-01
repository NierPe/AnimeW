#if !ANDROID
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace AnimeW.Server;

public sealed class WatchPartyHub
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class PeerConnection
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public string Name { get; set; } = "Invitado";
        public WebSocket Socket { get; init; } = null!;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private sealed class WatchPartyRoom
    {
        public string Code { get; init; } = string.Empty;
        public ConcurrentDictionary<string, PeerConnection> Peers { get; } = new();
        public string? MediaTitle { get; set; }
        public string? StreamUrl { get; set; }
        public double PositionSeconds { get; set; }
        public bool IsPlaying { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    }

    private readonly ConcurrentDictionary<string, WatchPartyRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);

    public async Task HandleSocketAsync(WebSocket socket, string? roomCode, string? displayName, CancellationToken ct)
    {
        var code = string.IsNullOrWhiteSpace(roomCode)
            ? $"AW-{Random.Shared.Next(1000, 9999)}"
            : roomCode.Trim().ToUpperInvariant();
        var name = string.IsNullOrWhiteSpace(displayName) ? $"Otaku-{Random.Shared.Next(10, 99)}" : displayName.Trim();

        var room = _rooms.GetOrAdd(code, c => new WatchPartyRoom { Code = c });
        var peer = new PeerConnection { Name = name, Socket = socket };
        room.Peers[peer.Id] = peer;

        await SendToPeerAsync(peer, new
        {
            type = "room_state",
            room = room.Code,
            peerId = peer.Id,
            peers = room.Peers.Values.Select(p => p.Name).ToArray(),
            state = new
            {
                mediaTitle = room.MediaTitle,
                streamUrl = room.StreamUrl,
                position = room.PositionSeconds,
                isPlaying = room.IsPlaying
            }
        }, ct);

        await BroadcastAsync(room, peer.Id, new
        {
            type = "system",
            text = $"{peer.Name} se unió a la sala.",
            peers = room.Peers.Values.Select(p => p.Name).ToArray()
        }, ct);

        var buffer = new byte[16 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                if (result.MessageType != WebSocketMessageType.Text || result.Count == 0)
                {
                    continue;
                }

                var raw = Encoding.UTF8.GetString(buffer, 0, result.Count);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;

                if (string.Equals(type, "sync", StringComparison.OrdinalIgnoreCase))
                {
                    var action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() : "play";
                    var pos = root.TryGetProperty("position", out var pEl) && pEl.TryGetDouble(out var dPos) ? dPos : room.PositionSeconds;
                    var isPlaying = root.TryGetProperty("isPlaying", out var ipEl) && ipEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? ipEl.GetBoolean()
                        : room.IsPlaying;
                    var title = root.TryGetProperty("title", out var mEl) ? mEl.GetString() : room.MediaTitle;
                    var streamUrl = root.TryGetProperty("streamUrl", out var sEl) ? sEl.GetString() : room.StreamUrl;

                    room.PositionSeconds = pos;
                    room.IsPlaying = isPlaying;
                    if (!string.IsNullOrWhiteSpace(title)) room.MediaTitle = title;
                    if (!string.IsNullOrWhiteSpace(streamUrl)) room.StreamUrl = streamUrl;
                    room.UpdatedAt = DateTimeOffset.UtcNow;

                    await BroadcastAsync(room, peer.Id, new
                    {
                        type = "sync",
                        sender = peer.Name,
                        action,
                        position = pos,
                        isPlaying,
                        title = room.MediaTitle,
                        streamUrl = room.StreamUrl
                    }, ct);
                }
                else if (string.Equals(type, "chat", StringComparison.OrdinalIgnoreCase))
                {
                    var text = root.TryGetProperty("text", out var cEl) ? cEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        await BroadcastAsync(room, null, new
                        {
                            type = "chat",
                            sender = peer.Name,
                            text,
                            timestamp = DateTimeOffset.Now.ToString("HH:mm")
                        }, ct);
                    }
                }
            }
        }
        catch
        {
        }
        finally
        {
            room.Peers.TryRemove(peer.Id, out _);
            if (room.Peers.IsEmpty)
            {
                _rooms.TryRemove(room.Code, out _);
            }
            else
            {
                await BroadcastAsync(room, null, new
                {
                    type = "system",
                    text = $"{peer.Name} salió de la sala.",
                    peers = room.Peers.Values.Select(p => p.Name).ToArray()
                }, CancellationToken.None);
            }

            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task BroadcastAsync(WatchPartyRoom room, string? excludePeerId, object payload, CancellationToken ct)
    {
        foreach (var kv in room.Peers)
        {
            if (excludePeerId is not null && kv.Key == excludePeerId)
            {
                continue;
            }
            await SendToPeerAsync(kv.Value, payload, ct);
        }
    }

    private static async Task SendToPeerAsync(PeerConnection peer, object payload, CancellationToken ct)
    {
        if (peer.Socket.State != WebSocketState.Open)
        {
            return;
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        await peer.SendLock.WaitAsync(ct);
        try
        {
            if (peer.Socket.State == WebSocketState.Open)
            {
                await peer.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
        }
        catch
        {
        }
        finally
        {
            peer.SendLock.Release();
        }
    }
}
#endif
