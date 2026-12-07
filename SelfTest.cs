using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MusicQuizCompanion;

/// <summary>
/// `<exe> --self-test` writes self-test.txt next to the exe. It checks the origin/host policy,
/// the pause/play safety logic (with a fake player) and the real WebSocket server. It never sends pause or play to
/// a real player, so it cannot interrupt music.
/// </summary>
internal static class SelfTest
{
    private sealed class FakePlayer : IPlayerControl
    {
        public bool HasSession { get; set; } = true;
        public bool IsPlaying { get; set; }
        public int PauseCalls, PlayCalls;
        public int PauseWorksOnCall = 1;   // which pause call actually takes effect (0 = never)
        public Task<bool> TryPauseAsync() { PauseCalls++; if (PauseCalls == PauseWorksOnCall) IsPlaying = false; return Task.FromResult(true); }
        public Task<bool> TryPlayAsync() { PlayCalls++; IsPlaying = true; return Task.FromResult(true); }
        public int SkipCalls;
        public Task<bool> TrySkipNextAsync() { SkipCalls++; return Task.FromResult(true); }
    }

    private static readonly StringBuilder Log = new();
    private static int _failures;

    private static void Check(string name, bool ok)
    {
        if (!ok) _failures++;
        Log.AppendLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    }

    public static int Run()
    {
        try { RunAsync().GetAwaiter().GetResult(); }
        catch (Exception e) { _failures++; Log.AppendLine($"FAIL  unexpected exception: {e}"); }
        Log.AppendLine(_failures == 0 ? "\nALL PASSED" : $"\n{_failures} FAILED");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "self-test.txt"), Log.ToString());
        return _failures == 0 ? 0 : 1;
    }

    private static async Task RunAsync()
    {
        // ---- origin and host policy ----
        var allowed = new[] { "http://localhost:3000", "https://quiz.example.com" };
        Check("origin: exact match allowed", OriginPolicy.IsOriginAllowed("http://localhost:3000", allowed));
        Check("origin: case and trailing slash normalised", OriginPolicy.IsOriginAllowed("HTTPS://Quiz.Example.com/", allowed));
        Check("origin: other site refused", !OriginPolicy.IsOriginAllowed("https://evil.example", allowed));
        Check("origin: look-alike suffix refused", !OriginPolicy.IsOriginAllowed("https://quiz.example.com.evil.example", allowed));
        Check("origin: different port refused", !OriginPolicy.IsOriginAllowed("http://localhost:3001", allowed));
        Check("origin: scheme downgrade refused", !OriginPolicy.IsOriginAllowed("http://quiz.example.com", allowed));
        Check("origin: missing refused", !OriginPolicy.IsOriginAllowed(null, allowed) && !OriginPolicy.IsOriginAllowed("", allowed));
        Check("origin: 'null' refused", !OriginPolicy.IsOriginAllowed("null", allowed));
        Check("origin: with path is not an origin", OriginPolicy.Normalize("http://localhost:3000/x") is null);
        Check("host: loopback with our port allowed", OriginPolicy.IsHostAllowed("127.0.0.1:47600", 47600) && OriginPolicy.IsHostAllowed("localhost:47600", 47600));
        Check("host: DNS-rebinding name refused", !OriginPolicy.IsHostAllowed("attacker.example:47600", 47600));
        Check("host: wrong port / missing refused", !OriginPolicy.IsHostAllowed("127.0.0.1:1", 47600) && !OriginPolicy.IsHostAllowed(null, 47600));

        // ---- command parsing ----
        Check("parse: pause", CompanionServer.ParseCommand("{\"t\":\"pause\"}") == "pause");
        Check("parse: play", CompanionServer.ParseCommand("{\"t\":\"play\"}") == "play");
        Check("parse: next", CompanionServer.ParseCommand("{\"t\":\"next\"}") == "next");
        Check("parse: toggle and unknown commands refused", CompanionServer.ParseCommand("{\"t\":\"toggle\"}") is null && CompanionServer.ParseCommand("{\"t\":\"stop\"}") is null);
        Check("parse: garbage refused", CompanionServer.ParseCommand("nope") is null && CompanionServer.ParseCommand("[1]") is null && CompanionServer.ParseCommand("{\"t\":5}") is null);

        Check("ad: artist Spotify without album is an ad", new MediaState(true, "Spotify", "Listen without breaks.", "", "0:27").IsAd);
        Check("ad: the monitor flag marks advertiser ads", new MediaState(true, "Carlings", "Hitta jeans", "", "0:30", 5, 30, true).IsAd);
        Check("ad: a normal song is not an ad", !new MediaState(true, "Atheist", "Mother Man", "Unquestionable Presence", "4:32").IsAd);

        // ---- state formatting ----
        Check("length: 5:55", MediaState.FormatLength(TimeSpan.FromSeconds(355)) == "5:55");
        Check("length: over an hour", MediaState.FormatLength(TimeSpan.FromSeconds(3725)) == "1:02:05");
        Check("length: zero is empty", MediaState.FormatLength(TimeSpan.Zero) == "");
        using (var doc = JsonDocument.Parse(new MediaState(true, "Queen", "Bohemian Rhapsody", "A Night at the Opera", "5:55").ToJson()))
        {
            var r = doc.RootElement;
            Check("state json shape", r.GetProperty("t").GetString() == "state" && r.GetProperty("playing").GetBoolean()
                && r.GetProperty("artist").GetString() == "Queen" && r.GetProperty("year").GetString() == "");
            Check("state json: player flag is false without a session", !r.GetProperty("player").GetBoolean());
        }
        using (var doc = JsonDocument.Parse(MediaState.None.ToJson()))
        {
            Check("state json: no player for the empty state", !doc.RootElement.GetProperty("player").GetBoolean());
        }

        // ---- pause / play safety (fake player) ----
        var short1 = TimeSpan.FromMilliseconds(200);
        var p = new FakePlayer { IsPlaying = true };
        Check("pause: playing -> paused, one call", await PlaybackCommands.PauseAsync(p, short1) && !p.IsPlaying && p.PauseCalls == 1);
        p = new FakePlayer { IsPlaying = false };
        Check("pause: already paused -> no call (never a toggle)", await PlaybackCommands.PauseAsync(p, short1) && p.PauseCalls == 0 && p.PlayCalls == 0);
        p = new FakePlayer { IsPlaying = false };
        Check("next: skips once, then plays (never toggles)", await PlaybackCommands.NextAsync(p, short1) && p.SkipCalls == 1 && p.IsPlaying && p.PlayCalls == 1);
        p = new FakePlayer { HasSession = false };
        Check("next: no session -> false, no skip", !await PlaybackCommands.NextAsync(p, short1) && p.SkipCalls == 0);
        p = new FakePlayer { IsPlaying = true };
        Check("play: already playing -> no call", await PlaybackCommands.PlayAsync(p, short1) && p.PlayCalls == 0 && p.PauseCalls == 0);
        p = new FakePlayer { IsPlaying = false };
        Check("play: paused -> playing, one call", await PlaybackCommands.PlayAsync(p, short1) && p.IsPlaying && p.PlayCalls == 1);
        p = new FakePlayer { IsPlaying = true, PauseWorksOnCall = 2 };
        Check("pause: ignored once -> retried once -> ok", await PlaybackCommands.PauseAsync(p, short1) && p.PauseCalls == 2);
        p = new FakePlayer { IsPlaying = true, PauseWorksOnCall = 0 };
        Check("pause: never works -> exactly two calls, reports failure", !await PlaybackCommands.PauseAsync(p, short1) && p.PauseCalls == 2);
        p = new FakePlayer { HasSession = false };
        Check("pause: no player -> failure, no calls", !await PlaybackCommands.PauseAsync(p, short1) && p.PauseCalls == 0);

        // ---- real server (read-only: no pause/play is ever sent) ----
        var settings = new Settings { Port = 47998, AllowedOrigins = new[] { "http://localhost:3000" }, PreferredPlayer = "Spotify" };
        using var monitor = new MediaMonitor(settings.PreferredPlayer);
        await monitor.StartAsync();
        var s = monitor.State;
        Log.AppendLine($"INFO  media session: {(monitor.SessionName ?? "none matching '" + settings.PreferredPlayer + "'")}; {(s.Title.Length > 0 ? $"{(s.Playing ? "playing" : "paused")} {s.Artist} - {s.Title} [{s.Album}] {s.Length}" : "no song")}");
        using var server = new CompanionServer(settings, monitor);
        server.Start();

        async Task<ClientWebSocket?> Connect(string? origin, string host = "127.0.0.1")
        {
            var ws = new ClientWebSocket();
            if (origin != null) ws.Options.SetRequestHeader("Origin", origin);
            try { await ws.ConnectAsync(new Uri($"ws://{host}:{settings.Port}/"), new CancellationTokenSource(3000).Token); return ws; }
            catch (Exception) { ws.Dispose(); return null; }
        }
        static async Task<string?> Read(ClientWebSocket ws, int ms = 3000)
        {
            var buf = new byte[4096];
            try
            {
                var r = await ws.ReceiveAsync(buf, new CancellationTokenSource(ms).Token);
                return r.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buf, 0, r.Count);
            }
            catch (Exception) { return null; }
        }

        using (var good = await Connect("http://localhost:3000"))
        {
            Check("server: allowed origin connects", good is not null);
            if (good is not null)
            {
                var first = await Read(good);
                Check("server: sends state on connect", first is not null && first.Contains("\"t\":\"state\""));
                Check("server: reports a connected client", server.ClientCount == 1);

                await good.SendAsync(Encoding.UTF8.GetBytes("this is not json"), WebSocketMessageType.Text, true, CancellationToken.None);
                await good.SendAsync(Encoding.UTF8.GetBytes("{\"t\":\"toggle\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
                await Task.Delay(300);
                Check("server: garbage and toggle are ignored, connection stays open", good.State == WebSocketState.Open);

                await good.SendAsync(new byte[2048], WebSocketMessageType.Text, true, CancellationToken.None);
                var closeBuf = new byte[256];
                WebSocketReceiveResult? cr = null;
                // A state update may still arrive first (a newly connected client makes the monitor re-read the position): skip those.
                try
                {
                    var until = new CancellationTokenSource(3000).Token;
                    do { cr = await good.ReceiveAsync(closeBuf, until); } while (cr.MessageType != WebSocketMessageType.Close);
                }
                catch (Exception) { }
                Check("server: oversized message closes the connection", cr?.MessageType == WebSocketMessageType.Close || good.State is WebSocketState.CloseReceived or WebSocketState.Closed or WebSocketState.Aborted);
            }
        }
        using (var bad = await Connect("https://evil.example")) Check("server: other site's origin refused", bad is null);
        using (var none = await Connect(null)) Check("server: missing origin refused", none is null);
        using (var rebind = await Connect("http://localhost:3000", host: "localhost")) Check("server: localhost host name accepted", rebind is not null);
    }
}
