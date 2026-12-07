using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MusicQuizCompanion;

/// <summary>
/// WebSocket server on 127.0.0.1 only. Accepts only the configured quiz site origins, only the loopback Host header,
/// messages of at most 1 KB, and only the explicit commands "pause", "play" and "next".
/// </summary>
public sealed class CompanionServer : IDisposable
{
    private const int MaxMessage = 1024;
    private const double AfterPlayGraceSeconds = 8;   // after the host's "play", a song that rolled over is left alone
    private const double AfterNextGraceSeconds = 4;   // after the host's "next", an end-of-song pause is skipped
    private const double AtSongEndSeconds = 3;        // paused this close to the end counts as "paused at its end"

    private sealed class Client
    {
        public required WebSocket Socket { get; init; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public SemaphoreSlim CommandLock { get; } = new(1, 1);
    }

    private readonly Settings _settings;
    private readonly MediaMonitor _monitor;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Client> _clients = new();
    private DateTime _lastNextAt = DateTime.MinValue;
    private DateTime _lastPlayAt = DateTime.MinValue;

    public CompanionServer(Settings settings, MediaMonitor monitor)
    {
        _settings = settings;
        _monitor = monitor;
        _monitor.StateChanged += s => _ = BroadcastAsync(s.ToJson());
        // Quiz mode: while a host page is connected, a song that ends is paused instead of letting the player move on.
        // Not right after our own "next" (Start round): that skip is deliberate.
        // After the host's own "play" the song is allowed to run on into the next one: pressing play on a song that was paused
        // at its end means "carry on", not "start the next song and freeze it at 0:00".
        _monitor.SongEnding += rolled =>
        {
            if (ClientCount == 0) return;
            if (rolled && (DateTime.UtcNow - _lastPlayAt).TotalSeconds < AfterPlayGraceSeconds) return;
            if ((DateTime.UtcNow - _lastNextAt).TotalSeconds > AfterNextGraceSeconds) _ = PlaybackCommands.PauseAsync(_monitor);
        };
    }

    public int ClientCount { get { lock (_clients) return _clients.Count; } }
    public event Action? ClientsChanged;

    public void Start()
    {
        _listener.Prefixes.Add($"http://127.0.0.1:{_settings.Port}/");
        _listener.Start();   // throws if the port is taken
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening) { return; }
            catch (HttpListenerException) { continue; }
            _ = HandleAsync(ctx);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            if (!req.IsWebSocketRequest) { Reject(ctx, 400); return; }
            if (!OriginPolicy.IsHostAllowed(req.Headers["Host"], _settings.Port)) { Reject(ctx, 403); return; }
            if (!OriginPolicy.IsOriginAllowed(req.Headers["Origin"], _settings.AllowedOrigins)) { Reject(ctx, 403); return; }

            var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
            var client = new Client { Socket = wsCtx.WebSocket };
            lock (_clients) _clients.Add(client);
            ClientsChanged?.Invoke();
            try
            {
                await _monitor.RefreshAsync();   // the cached position is from the last event: re-read it so a reload does not show a stale time
                await SendAsync(client, _monitor.State.ToJson());
                await ReceiveLoopAsync(client);
            }
            finally
            {
                lock (_clients) _clients.Remove(client);
                client.Socket.Dispose();
                ClientsChanged?.Invoke();
            }
        }
        catch (Exception e) when (e is WebSocketException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
        {
            // client went away mid-handshake: nothing to do
        }
    }

    private static void Reject(HttpListenerContext ctx, int status)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.Close();
    }

    private async Task ReceiveLoopAsync(Client c)
    {
        var buffer = new byte[MaxMessage];
        while (c.Socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
        {
            var result = await c.Socket.ReceiveAsync(buffer, _stop.Token);
            if (result.MessageType == WebSocketMessageType.Close) return;
            if (result.MessageType != WebSocketMessageType.Text) continue;
            if (!result.EndOfMessage)
            {
                await c.Socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "too large", CancellationToken.None);
                return;
            }
            var cmd = ParseCommand(Encoding.UTF8.GetString(buffer, 0, result.Count));
            if (cmd is null) continue;
            _ = RunCommandAsync(c, cmd);
        }
    }

    /// <summary>Returns "pause", "play" or "next", or null for anything else.</summary>
    public static string? ParseCommand(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!doc.RootElement.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.String) return null;
            var s = t.GetString();
            return s is "pause" or "play" or "next" ? s : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task RunCommandAsync(Client c, string cmd)
    {
        await c.CommandLock.WaitAsync();   // one command at a time per client
        try
        {
            var ok = cmd switch
            {
                "pause" => await PlaybackCommands.PauseAsync(_monitor),
                "next" => await NextAsync(),
                _ => await PlayAsync(),
            };
            await SendAsync(c, JsonSerializer.Serialize(new { t = "result", cmd, ok }));
        }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { }
        finally { c.CommandLock.Release(); }
    }

    private async Task<bool> PlayAsync()
    {
        _lastPlayAt = DateTime.UtcNow;
        // A song that was paused at its very end (our end-of-song pause) would just roll into the next one:
        // play means "go again", so restart this song from the beginning first.
        var s = _monitor.State;
        if (!s.Playing && !s.IsAd && s.Duration > 0 && s.Duration - s.Position <= AtSongEndSeconds) await _monitor.TryRestartAsync();
        return await PlaybackCommands.PlayAsync(_monitor);
    }

    private async Task<bool> NextAsync()
    {
        _lastNextAt = DateTime.UtcNow;
        var ok = await PlaybackCommands.NextAsync(_monitor);
        _lastNextAt = DateTime.UtcNow;
        return ok;
    }

    private async Task BroadcastAsync(string json)
    {
        Client[] snapshot;
        lock (_clients) snapshot = _clients.ToArray();
        foreach (var c in snapshot)
        {
            try { await SendAsync(c, json); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private async Task SendAsync(Client c, string json)
    {
        if (c.Socket.State != WebSocketState.Open) return;
        await c.SendLock.WaitAsync();
        try { await c.Socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, _stop.Token); }
        finally { c.SendLock.Release(); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        if (_listener.IsListening) _listener.Stop();
        _listener.Close();
    }
}
