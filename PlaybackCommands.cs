namespace MusicQuizCompanion;

/// <summary>The part of a player the commands need. Implemented by the Windows media session; faked in tests.</summary>
public interface IPlayerControl
{
    bool HasSession { get; }
    bool IsPlaying { get; }
    Task<bool> TryPauseAsync();
    Task<bool> TryPlayAsync();
    Task<bool> TrySkipNextAsync();
}

/// <summary>
/// Explicit, state-checked commands. Never a play/pause toggle: a toggle can start a paused song.
/// pause acts only when playing, then confirms the state really changed; retries once; reports failure.
/// </summary>
public static class PlaybackCommands
{
    private static readonly TimeSpan DefaultConfirmWithin = TimeSpan.FromSeconds(1);

    public static Task<bool> PauseAsync(IPlayerControl p, TimeSpan? confirmWithin = null) =>
        RunAsync(p, wantPlaying: false, confirmWithin ?? DefaultConfirmWithin);

    public static Task<bool> PlayAsync(IPlayerControl p, TimeSpan? confirmWithin = null) =>
        RunAsync(p, wantPlaying: true, confirmWithin ?? DefaultConfirmWithin);

    /// <summary>Skip to the next track and make sure it is playing (Spotify may stay paused after a skip).</summary>
    public static async Task<bool> NextAsync(IPlayerControl p, TimeSpan? confirmWithin = null)
    {
        if (!p.HasSession) return false;
        if (!await p.TrySkipNextAsync()) return false;
        return await PlayAsync(p, confirmWithin);
    }

    private static async Task<bool> RunAsync(IPlayerControl p, bool wantPlaying, TimeSpan confirmWithin)
    {
        if (!p.HasSession) return false;                // nothing to control: report failure, never pretend
        if (p.IsPlaying == wantPlaying) return true;   // already in the wanted state: do nothing, never toggle
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (wantPlaying) await p.TryPlayAsync(); else await p.TryPauseAsync();
            var deadline = DateTime.UtcNow + confirmWithin;
            while (DateTime.UtcNow < deadline)
            {
                if (p.IsPlaying == wantPlaying) return true;
                await Task.Delay(50);
            }
            if (p.IsPlaying == wantPlaying) return true;
        }
        return false;
    }
}
