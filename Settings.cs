using System.Text.Json;

namespace MusicQuizCompanion;

/// <summary>Companion settings: %LOCALAPPDATA%\<exe name>\settings.json, overridable by --origin, --port and --player.</summary>
public sealed class Settings
{
    private const int DefaultPort = 47600;
    private static readonly string[] DefaultOrigins = { "https://twitch.bytevandal.com" };

    public int Port { get; init; } = DefaultPort;
    /// <summary>Only web pages from these origins may talk to the companion.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = DefaultOrigins;
    /// <summary>The app whose media session is preferred (matched against the app id). Falls back to the system's current session.</summary>
    public string PreferredPlayer { get; init; } = AppInfo.Spotify;

    /// <summary>True when Windows started the app at sign-in (the Run entry passes --startup).</summary>
    public bool LaunchedAtStartup { get; init; }

    private sealed class FileModel
    {
        public int? Port { get; set; }
        public List<string>? AllowedOrigins { get; set; }
        public string? PreferredPlayer { get; set; }
    }

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Id);
    public static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load(string[] args)
    {
        if (!File.Exists(FilePath))
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(
                new FileModel { Port = DefaultPort, AllowedOrigins = DefaultOrigins.ToList(), PreferredPlayer = AppInfo.Spotify },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        var f = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(FilePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new FileModel();
        var port = f.Port ?? DefaultPort;
        var player = string.IsNullOrWhiteSpace(f.PreferredPlayer) ? AppInfo.Spotify : f.PreferredPlayer;
        IReadOnlyList<string> origins = f.AllowedOrigins is { Count: > 0 } ? f.AllowedOrigins : DefaultOrigins;

        var cliOrigins = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--origin" && i + 1 < args.Length) cliOrigins.Add(args[++i]);
            else if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var cp)) port = cp;
            else if (args[i] == "--player" && i + 1 < args.Length) player = args[++i];
        }
        if (cliOrigins.Count > 0) origins = cliOrigins;

        if (port is < 1024 or > 65535) throw new ArgumentException($"Port {port} is not allowed (use 1024-65535).");
        var normalized = origins.Select(OriginPolicy.Normalize).Where(o => o != null).Select(o => o!).Distinct().ToList();
        if (normalized.Count == 0) throw new ArgumentException("No valid allowed origins configured.");
        return new Settings { Port = port, AllowedOrigins = normalized, PreferredPlayer = player, LaunchedAtStartup = args.Contains(AppInfo.StartupArgument) };
    }
}
