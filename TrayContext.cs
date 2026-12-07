using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MusicQuizCompanion;

/// <summary>The whole UI: a tray icon with a status menu, a launch notification and the Launch with Windows option.</summary>
public sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _status = new("Starting…") { Enabled = false };
    private readonly MediaMonitor _monitor;
    private readonly CompanionServer _server;
    private readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new SynchronizationContext();

    public TrayContext(Settings settings)
    {
        _monitor = new MediaMonitor(settings.PreferredPlayer);
        _server = new CompanionServer(settings, _monitor);

        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripMenuItem($"Accepts pages from: {string.Join(", ", settings.AllowedOrigins)}") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        var launch = new ToolStripMenuItem("Launch with Windows") { Checked = IsLaunchWithWindows(), CheckOnClick = true };
        launch.CheckedChanged += (_, _) => SetLaunchWithWindows(launch.Checked);
        menu.Items.Add(launch);
        menu.Items.Add("Open settings folder", null, (_, _) => Process.Start(new ProcessStartInfo(Settings.Folder) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());

        _icon = new NotifyIcon { Icon = LoadIcon(), ContextMenuStrip = menu, Visible = true, Text = AppInfo.Title };

        if (IsLaunchWithWindows()) SetLaunchWithWindows(true);   // keep the Run entry pointing here and carrying --startup
        if (!settings.LaunchedAtStartup) ShowStartNotice();

        _monitor.StateChanged += _ => _ui.Post(_ => UpdateStatus(), null);
        _server.ClientsChanged += () => _ui.Post(_ => UpdateStatus(), null);

        try
        {
            _server.Start();
            _ = _monitor.StartAsync().ContinueWith(t =>
            {
                if (t.IsFaulted) _ui.Post(_ => Fail($"Could not read the Windows media session: {t.Exception?.GetBaseException().Message}"), null);
                else _ui.Post(_ => UpdateStatus(), null);
            });
        }
        catch (System.Net.HttpListenerException e)
        {
            Fail($"Could not listen on 127.0.0.1:{settings.Port} ({e.Message}). Is another copy already running?");
            return;
        }
        UpdateStatus();
    }

    /// <summary>Windows drops a balloon requested before the icon has settled in the tray, so wait a moment.</summary>
    private void ShowStartNotice()
    {
        var delay = new System.Windows.Forms.Timer { Interval = 1500 };
        delay.Tick += (_, _) =>
        {
            delay.Dispose();
            _icon.ShowBalloonTip(10000, AppInfo.Title, "Running in the system tray.", ToolTipIcon.None);
        };
        delay.Start();
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const int MaxTooltipLength = 63;   // NotifyIcon.Text limit

    private static bool IsLaunchWithWindows()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(AppInfo.Id) is string;
    }

    // Opt-in, current user only, pointing at this executable's current location.
    private static void SetLaunchWithWindows(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on && Environment.ProcessPath is { } exe) k.SetValue(AppInfo.Id, $"\"{exe}\" {AppInfo.StartupArgument}");
        else k.DeleteValue(AppInfo.Id, throwOnMissingValue: false);
    }

    /// <summary>The buzzer icon, embedded in the exe, at the size the tray wants (sharp on high-DPI screens too).</summary>
    private static System.Drawing.Icon LoadIcon()
    {
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream("icon.ico");
        return stream is null ? System.Drawing.SystemIcons.Application : new System.Drawing.Icon(stream, SystemInformation.SmallIconSize);
    }

    private void UpdateStatus()
    {
        var s = _monitor.State;
        var page = _server.ClientCount > 0 ? "host page connected" : "waiting for the host page";
        var song = s.IsAd ? "Ad playing (not counted as a song)"
            : s.Title.Length > 0 ? $"{(s.Playing ? "Playing" : "Paused")}: {s.Artist} – {s.Title}" : "no song detected";
        _status.Text = $"{page} · {song}";
        var tip = s.IsAd ? $"{AppInfo.Title}: ad playing" : $"{AppInfo.Title}: {page}";
        _icon.Text = tip.Length > MaxTooltipLength ? tip[..MaxTooltipLength] : tip;
    }

    private void Fail(string message)
    {
        MessageBox.Show(message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _server.Dispose();
        _monitor.Dispose();
        base.ExitThreadCore();
    }
}
