using Windows.Media.Control;

namespace MusicQuizCompanion;

/// <summary>
/// Reads and controls the player through the Windows media session (the same thing the volume
/// flyout and media keys use). Works with Spotify desktop or any player that exposes a session.
/// </summary>
public sealed class MediaMonitor : IPlayerControl, IDisposable
{
    private readonly string _preferred;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly System.Threading.Timer _debounce;
    private System.Threading.Timer? _poll;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private string? _sessionId;
    private string _lastTitle = "";
    private bool _lengthRetried;
    private volatile MediaState _state = MediaState.None;
    private DateTime _stateAt = DateTime.UtcNow;
    private readonly System.Threading.Timer _endTimer;
    private string _endFiredFor = "";
    private const double EndMarginSeconds = 0.8;    // pause this long before the song would end
    private const double ChangeWindowSeconds = 5;   // a track change this close to the previous song's end means "it ended on its own"
    private const int PollMs = 2000;

    public MediaMonitor(string preferredPlayer)
    {
        _preferred = preferredPlayer.Trim();
        _debounce = new System.Threading.Timer(_ => _ = RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _endTimer = new System.Threading.Timer(_ => OnEndTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public MediaState State => _state;
    public string? SessionName => _sessionId;
    public event Action<MediaState>? StateChanged;
    /// <summary>The playing song is about to end, or just rolled over into the next one on its own: the host wants it paused, not continued.</summary>
    public event Action<bool>? SongEnding;   // argument: true when the song already rolled over (reactive), false when it is about to end

    private static string KeyOf(MediaState s) => $"{s.Artist}{s.Title}{s.Duration:0}";

    private double EstimatedPosition(MediaState s, DateTime at) =>
        Math.Min(s.Duration, s.Position + (s.Playing ? (DateTime.UtcNow - at).TotalSeconds : 0));

    private void OnEndTimer()
    {
        var s = _state;
        if (!s.Playing || s.IsAd || s.Duration <= 0) return;
        _endFiredFor = KeyOf(s);
        SongEnding?.Invoke(false);
    }

    /// <summary>Arm a native timer for the end of the playing song (a browser tab in the background can't be trusted with this).</summary>
    private void ArmEndTimer(MediaState s)
    {
        var key = KeyOf(s);
        // A new song, or this one replayed from the start, may fire again.
        if (_endFiredFor.Length > 0 && (key != _endFiredFor || s.Position < s.Duration - 10)) _endFiredFor = "";
        if (!s.Playing || s.IsAd || s.Duration <= 0 || key == _endFiredFor)
        {
            _endTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
        var wait = s.Duration - s.Position - EndMarginSeconds;
        _endTimer.Change(TimeSpan.FromSeconds(Math.Max(0, wait)), Timeout.InfiniteTimeSpan);
    }

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.SessionsChanged += (_, _) => Schedule();
        _manager.CurrentSessionChanged += (_, _) => Schedule();
        await RefreshAsync();
        // Safety net: Windows events can be missed or arrive before the new track's data is ready (a skip made in
        // Spotify itself), so re-read periodically. The state is only broadcast when something changed.
        _poll = new System.Threading.Timer(_ => _ = RefreshAsync(), null, PollMs, PollMs);
    }

    /// <summary>Spotify's main window title: "Artist - Title" while a song plays, something else when paused or on an ad.</summary>
    private static string? SpotifyWindowTitle()
    {
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(AppInfo.Spotify))
        {
            try { if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) return p.MainWindowTitle; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { p.Dispose(); }
        }
        return null;
    }

    private void Schedule(int ms = 150) => _debounce.Change(ms, Timeout.Infinite);

    // Preferred player only: a browser tab playing a video must not start quiz rounds.
    // An empty preference means "whatever Windows considers the current session".
    private GlobalSystemMediaTransportControlsSession? Pick()
    {
        if (_manager is null) return null;
        if (_preferred.Length == 0) return _manager.GetCurrentSession();
        foreach (var s in _manager.GetSessions())
            if (s.SourceAppUserModelId.Contains(_preferred, StringComparison.OrdinalIgnoreCase)) return s;
        return null;
    }

    private void Attach(GlobalSystemMediaTransportControlsSession? s)
    {
        if (_session is not null)
        {
            _session.MediaPropertiesChanged -= OnChanged;
            _session.PlaybackInfoChanged -= OnChanged;
        }
        _session = s;
        _sessionId = s?.SourceAppUserModelId;
        if (s is not null)
        {
            s.MediaPropertiesChanged += OnChanged;
            s.PlaybackInfoChanged += OnChanged;
        }
    }

    private void OnChanged(GlobalSystemMediaTransportControlsSession sender, object args) => Schedule();

    public async Task RefreshAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            var picked = Pick();
            Attach(picked);   // always rebind: Spotify can replace its session object while keeping the same id, leaving ours stale

            var next = MediaState.None;
            if (_session is not null)
            {
                try
                {
                    var playing = _session.GetPlaybackInfo().PlaybackStatus ==
                                  GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    var props = await _session.TryGetMediaPropertiesAsync();
                    var tl = _session.GetTimelineProperties();
                    var duration = (tl.EndTime - tl.StartTime).TotalSeconds;
                    var pos = (tl.Position - tl.StartTime).TotalSeconds;
                    // Spotify only updates the timeline on play/pause/seek: add the time that passed since.
                    if (playing) pos += (DateTimeOffset.Now - tl.LastUpdatedTime).TotalSeconds;
                    pos = duration > 0 ? Math.Clamp(pos, 0, duration) : 0;
                    var artist = props.Artist ?? "";
                    var title = props.Title ?? "";
                    var album = props.AlbumTitle ?? "";
                    var isSpotify = _sessionId?.Contains(AppInfo.Spotify, StringComparison.OrdinalIgnoreCase) == true;
                    var fromWindow = false;
                    // Spotify sometimes keeps reporting the previous song's name after a skip (the length and position are
                    // right, the artist and title are stale). While it plays, its window title is "Artist - Title":
                    // when that does not contain the reported title, the reported name is stale, so use the window's.
                    if (playing && isSpotify
                        && SpotifyWindowTitle() is { } wt && wt.Contains(" - ", StringComparison.Ordinal)
                        && (title.Length == 0 || !wt.Contains(title, StringComparison.OrdinalIgnoreCase)))
                    {
                        var i = wt.IndexOf(" - ", StringComparison.Ordinal);
                        artist = wt[..i]; title = wt[(i + 3)..]; album = ""; fromWindow = true;
                    }
                    // Spotify songs always carry an album; its ads (artist = the advertiser) do not and run 15-60 s.
                    var ad = !fromWindow && isSpotify
                             && album.Length == 0 && title.Length > 0 && duration > 0 && duration <= 65;
                    next = new MediaState(playing, artist, title, album,
                        MediaState.FormatLength(tl.EndTime - tl.StartTime), pos, Math.Max(duration, 0), ad, HasPlayer: true);
                }
                catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException)
                {
                    next = MediaState.None;   // the session went away between the check and the read
                }
            }

            // The song length often arrives a moment after the title: look once more shortly after a new song.
            if (next.Title != _lastTitle) { _lastTitle = next.Title; _lengthRetried = false; }
            if (next.Title.Length > 0 && next.Length.Length == 0 && !_lengthRetried) { _lengthRetried = true; Schedule(1000); }

            // Reactive check: the song rolled over into the next one by itself (within seconds of its end).
            var prev = _state;
            var rolled = prev.Playing && !prev.IsAd && prev.Duration > 0 && next.Playing && !next.IsAd
                         && KeyOf(next) != KeyOf(prev) && prev.Duration - EstimatedPosition(prev, _stateAt) <= ChangeWindowSeconds;

            if (next != _state)
            {
                _state = next;
                _stateAt = DateTime.UtcNow;
                StateChanged?.Invoke(next);
            }
            ArmEndTimer(_state);
            if (rolled) SongEnding?.Invoke(true);
        }
        finally { _refreshLock.Release(); }
    }

    // ---- IPlayerControl: read the live state every time so confirmations are honest ----

    public bool HasSession => _session is not null;

    public bool IsPlaying
    {
        get
        {
            try
            {
                return _session?.GetPlaybackInfo().PlaybackStatus ==
                       GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch (System.Runtime.InteropServices.COMException) { return false; }
        }
    }

    private async Task<bool> TryControlAsync(Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> command)
    {
        try { return _session is not null && await command(_session); }
        catch (System.Runtime.InteropServices.COMException) { return false; }
    }

    public Task<bool> TryPauseAsync() => TryControlAsync(s => s.TryPauseAsync());

    public Task<bool> TryPlayAsync() => TryControlAsync(s => s.TryPlayAsync());

    public Task<bool> TrySkipNextAsync() => TryControlAsync(s => s.TrySkipNextAsync());

    /// <summary>Jump back to the start of the current song.</summary>
    public Task<bool> TryRestartAsync() => TryControlAsync(s => s.TryChangePlaybackPositionAsync(0));

    public void Dispose()
    {
        _poll?.Dispose();
        _endTimer.Dispose();
        _debounce.Dispose();
        Attach(null);
    }
}
