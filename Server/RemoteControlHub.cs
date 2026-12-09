#if !ANDROID
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AnimeW.Services;

namespace AnimeW.Server;

public sealed record RemoteCommand(string Action, double? Value = null, string? Text = null);

public sealed record RemotePlayerState(
    bool IsPlayerActive,
    bool IsPlaying,
    bool IsMuted,
    bool IsFullscreen,
    int Volume,
    long PositionMs,
    long DurationMs,
    double PlaybackSpeed,
    string? Title,
    string? Episode,
    string? PosterUrl,
    bool CanSkipIntro,
    string? SkipLabel,
    bool HasNextEpisode,
    string? SubtitleTrack,
    string? AudioTrack);

public sealed class RemoteControlHub : IAsyncDisposable
{
    public const int DiscoveryUdpPort = 48912;
    public const string DiscoveryMagic = "ANIMEW_DISCOVER_V1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private sealed class RemoteClient
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public string DeviceName { get; init; } = "Móvil";
        public WebSocket Socket { get; init; } = null!;
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private readonly ConcurrentDictionary<string, RemoteClient> _clients = new();
    private CancellationTokenSource? _discoveryCts;
    private UdpClient? _udpListener;
    private RemotePlayerState _lastState = new(
        IsPlayerActive: false,
        IsPlaying: false,
        IsMuted: false,
        IsFullscreen: false,
        Volume: 90,
        PositionMs: 0,
        DurationMs: 0,
        PlaybackSpeed: 1.0,
        Title: null,
        Episode: null,
        PosterUrl: null,
        CanSkipIntro: false,
        SkipLabel: null,
        HasNextEpisode: false,
        SubtitleTrack: null,
        AudioTrack: null);

    public string Pin { get; private set; } = GeneratePin();
    public int ConnectedCount => _clients.Count;
    public bool HasClients => !_clients.IsEmpty;

    public event Action<RemoteCommand>? CommandReceived;
    public event Action? ClientConnected;
    public event Action? ClientsChanged;

    // Rate limit por IP para que un dispositivo en la LAN no pueda probar
    // los 9000 PIN en segundos.
    private const int MaxPinFailures = 6;
    private static readonly TimeSpan PinFailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PinLockoutDuration = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset First)> _pinFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pinLockouts = new(StringComparer.Ordinal);

    // PIN de 4 dígitos generado con CSPRNG; la comparación es en tiempo constante.
    private static string GeneratePin() => RandomNumberGenerator.GetInt32(1000, 10000).ToString();

    private static bool PinEquals(string? candidate, string expected)
    {
        if (candidate is null) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim()));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string NormalizeRemoteIp(string? remoteIp) =>
        string.IsNullOrWhiteSpace(remoteIp) ? "desconocida" : remoteIp.Trim();

    private bool IsIpLockedOut(string ip) =>
        _pinLockouts.TryGetValue(ip, out var until) && until > DateTimeOffset.UtcNow;

    // Sin poda, un escaneo de la LAN podía dejar una entrada por IP en memoria.
    private void PruneExpiredEntriesIfNeeded()
    {
        if (_pinFailures.Count < 256 && _pinLockouts.Count < 256)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var entry in _pinFailures)
        {
            if (now - entry.Value.First > PinFailureWindow)
            {
                _pinFailures.TryRemove(entry.Key, out _);
            }
        }

        foreach (var entry in _pinLockouts)
        {
            if (entry.Value <= now)
            {
                _pinLockouts.TryRemove(entry.Key, out _);
            }
        }
    }

    private void RegisterPinFailure(string ip)
    {
        var now = DateTimeOffset.UtcNow;
        var entry = _pinFailures.AddOrUpdate(
            ip,
            _ => (1, now),
            (_, current) => (now - current.First) > PinFailureWindow ? (1, now) : (current.Count + 1, current.First));

        if (entry.Count >= MaxPinFailures)
        {
            _pinLockouts[ip] = now + PinLockoutDuration;
            _pinFailures.TryRemove(ip, out _);
        }
    }

    /// <summary>
    /// Valida el PIN del mando con comparación en tiempo constante y bloqueo
    /// temporal por IP tras varios intentos fallidos.
    /// </summary>
    public bool ValidatePin(string? candidates, string? remoteIp)
    {
        PruneExpiredEntriesIfNeeded();

        var ip = NormalizeRemoteIp(remoteIp);
        if (IsIpLockedOut(ip))
        {
            return false;
        }

        if (PinEquals(candidates, Pin))
        {
            _pinFailures.TryRemove(ip, out _);
            _pinLockouts.TryRemove(ip, out _);
            return true;
        }

        RegisterPinFailure(ip);
        return false;
    }

    public string RegeneratePin()
    {
        Pin = GeneratePin();
        _pinFailures.Clear();
        _pinLockouts.Clear();
        return Pin;
    }

    public void StartDiscoveryListener(Func<int> getServerPort)
    {
        if (_discoveryCts is not null) return;
        _discoveryCts = new CancellationTokenSource();
        var ct = _discoveryCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.EnableBroadcast = true;
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryUdpPort));
                _udpListener = udp;

                while (!ct.IsCancellationRequested)
                {
                    var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                    var msg = Encoding.UTF8.GetString(result.Buffer).Trim();
                    if (!string.Equals(msg, DiscoveryMagic, StringComparison.Ordinal)) continue;

                    var port = getServerPort();
                    if (port <= 0) continue;

                    var replyObj = new
                    {
                        app = "AnimeW",
                        name = Environment.MachineName,
                        port,
                        version = AutoUpdateService.CurrentVersion,
                        requiresPin = true
                    };
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(replyObj, JsonOptions));
                    await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Si el puerto UDP ya está en uso o bloqueado, el emparejamiento manual IP:Puerto sigue funcionando.
            }
        }, ct);
    }

    public async Task HandleSocketAsync(WebSocket socket, string? pin, string? deviceName, CancellationToken ct, string? remoteIp = null)
    {
        var ip = NormalizeRemoteIp(remoteIp);
        if (!ValidatePin(pin, ip))
        {
            try
            {
                var lockedOut = IsIpLockedOut(ip);
                var errJson = JsonSerializer.Serialize(new
                {
                    type = "error",
                    code = lockedOut ? "PIN_LOCKED" : "INVALID_PIN",
                    message = lockedOut
                        ? "Demasiados intentos fallidos. Espera unos minutos e inténtalo de nuevo."
                        : "PIN incorrecto. Verifica el código en tu PC."
                }, JsonOptions);
                var errBytes = Encoding.UTF8.GetBytes(errJson);
                await socket.SendAsync(errBytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "PIN incorrecto", ct).ConfigureAwait(false);
            }
            catch
            {
            }
            return;
        }

        var client = new RemoteClient
        {
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "AnimeW Móvil" : deviceName.Trim(),
            Socket = socket
        };
        _clients[client.Id] = client;
        ClientsChanged?.Invoke();

        try
        {
            await SendToClientAsync(client, new
            {
                type = "welcome",
                clientId = client.Id,
                machineName = Environment.MachineName,
                version = AutoUpdateService.CurrentVersion
            }, ct).ConfigureAwait(false);

            await SendToClientAsync(client, new
            {
                type = "state",
                state = _lastState
            }, ct).ConfigureAwait(false);

            ClientConnected?.Invoke();

            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                var json = Encoding.UTF8.GetString(ms.ToArray());
                await HandleIncomingMessageAsync(client, json, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            ClientsChanged?.Invoke();
            if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Desconectado", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private async Task HandleIncomingMessageAsync(RemoteClient client, string rawJson, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : "cmd";

            if (string.Equals(type, "ping", StringComparison.OrdinalIgnoreCase))
            {
                await SendToClientAsync(client, new { type = "pong", ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(type, "cmd", StringComparison.OrdinalIgnoreCase))
            {
                var action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(action)) return;

                double? val = null;
                if (root.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.Number && vEl.TryGetDouble(out var d))
                {
                    val = d;
                }
                var text = root.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String
                    ? txtEl.GetString()
                    : null;

                CommandReceived?.Invoke(new RemoteCommand(action.Trim(), val, text));
            }
        }
        catch
        {
        }
    }

    public void BroadcastState(RemotePlayerState state)
    {
        _lastState = state;
        if (_clients.IsEmpty) return;

        var payload = new { type = "state", state };
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        foreach (var client in _clients.Values)
        {
            if (client.Socket.State != WebSocketState.Open) continue;
            _ = SendRawToClientAsync(client, bytes);
        }
    }

    private static async Task SendToClientAsync(RemoteClient client, object payload, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
        await SendRawToClientAsync(client, bytes, ct).ConfigureAwait(false);
    }

    private static async Task SendRawToClientAsync(RemoteClient client, byte[] bytes, CancellationToken ct = default)
    {
        if (client.Socket.State != WebSocketState.Open) return;

        // Un cliente colgado no puede bloquear la cola de estados: cada envío
        // tiene un límite y, si se pasa, se corta el socket para que reconecte.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var acquired = false;
        try
        {
            await client.SendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            acquired = true;
            if (client.Socket.State == WebSocketState.Open)
            {
                await client.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            try { client.Socket.Abort(); } catch { }
        }
        finally
        {
            if (acquired)
            {
                client.SendLock.Release();
            }
        }
    }

    public static List<string> GetLocalIPv4Addresses()
    {
        var results = new List<(int Score, string Ip)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                var isVirtual = desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("vbox") ||
                                desc.Contains("hyper-v") || desc.Contains("wsl") || desc.Contains("docker") ||
                                desc.Contains("tailscale") || desc.Contains("zerotier");

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                    var score = 0;
                    if (!isVirtual) score += 100;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) score += 50;
                    if (ip.StartsWith("192.168.")) score += 20;
                    else if (ip.StartsWith("10.")) score += 10;

                    results.Add((score, ip));
                }
            }
        }
        catch
        {
        }

        return results
            .OrderByDescending(x => x.Score)
            .Select(x => x.Ip)
            .Distinct()
            .ToList();
    }

    public async ValueTask DisposeAsync()
    {
        _discoveryCts?.Cancel();
        try { _udpListener?.Close(); } catch { }
        _udpListener?.Dispose();
        _discoveryCts?.Dispose();

        foreach (var client in _clients.Values)
        {
            try
            {
                if (client.Socket.State == WebSocketState.Open)
                {
                    await client.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Servidor cerrado", CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
        _clients.Clear();
    }
}
#endif
