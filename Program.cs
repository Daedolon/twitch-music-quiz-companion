using System.Windows.Forms;

namespace MusicQuizCompanion;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--self-test")) { Environment.ExitCode = SelfTest.Run(); return; }

        using var single = new Mutex(true, $@"Local\{AppInfo.Id}", out var isFirst);
        if (!isFirst) return;   // already running

        ApplicationConfiguration.Initialize();
        Settings settings;
        try { settings = Settings.Load(args); }
        catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException or IOException)
        {
            MessageBox.Show($"Bad settings: {e.Message}", AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Application.Run(new TrayContext(settings));
    }
}
