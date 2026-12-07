using System.Text.Json;

namespace MusicQuizCompanion;

/// <summary>What the player is doing now. HasPlayer is false when no matching media session exists. Year is not available from Windows, so it is always empty.</summary>
public sealed record MediaState(bool Playing, string Artist, string Title, string Album, string Length, double Position = 0, double Duration = 0, bool Ad = false, bool HasPlayer = false)
{
    /// <summary>Spotify's free-tier ads are not songs: artist is "Spotify" or the advertiser, there is no album, and they are short. The monitor sets Ad for those.</summary>
    public bool IsAd => Ad || (Artist.Equals(AppInfo.Spotify, StringComparison.OrdinalIgnoreCase) && Album.Length == 0);

    public static readonly MediaState None = new(false, "", "", "", "");

    private static string Clip(string s) => s.Length <= 100 ? s : s[..100];

    public string ToJson() => JsonSerializer.Serialize(new
    {
        t = "state",
        playing = Playing,
        artist = Clip(Artist),
        title = Clip(Title),
        album = Clip(Album),
        year = "",
        ad = IsAd,
        player = HasPlayer,
        length = Length,
        pos = Math.Round(Position, 1),   // seconds into the song when this was sent; the page keeps counting while playing
        dur = Math.Round(Duration, 1),
    });

    public static string FormatLength(TimeSpan span)
    {
        if (span <= TimeSpan.Zero || span > TimeSpan.FromHours(24)) return "";
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes}:{span.Seconds:00}";
    }
}
