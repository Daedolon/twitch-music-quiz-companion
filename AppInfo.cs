namespace MusicQuizCompanion;

internal static class AppInfo
{
    /// <summary>The assembly (exe) name, which is the project file name. Used as the settings folder, single-instance mutex and Run-key value.</summary>
    public static readonly string Id = typeof(AppInfo).Assembly.GetName().Name!;
    /// <summary>Name shown in dialogs and the tray tooltip.</summary>
    public const string Title = "Music Quiz Companion";
    public const string Spotify = "Spotify";
}
