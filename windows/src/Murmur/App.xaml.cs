using System.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Murmur;

/// Murmur lives in the notification area. Opening it shows the dashboard;
/// "--background" (how it starts at sign-in) stays quiet.
public partial class App : Application
{
    private Mutex? single;
    private AppController? controller;
    private MainWindow? window;
    private Forms.NotifyIcon? tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One Murmur at a time. Starting it again brings the running one forward.
        single = new Mutex(true, "Murmur.SingleInstance", out var first);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Murmur.ShowWindow");
        if (!first)
        {
            show.Set();
            Shutdown();
            return;
        }
        new Thread(() =>
        {
            while (show.WaitOne()) Dispatcher.BeginInvoke(ShowWindow);
        }) { IsBackground = true, Name = "Murmur show signal" }.Start();

        DispatcherUnhandledException += (_, error) => Log.Info("Unhandled error: " + error.Exception);

        controller = new AppController();
        window = new MainWindow(controller);
        controller.Start();
        CreateTray();
        if (!e.Args.Contains("--background")) ShowWindow();

        // "--dictate-wav file.wav" runs a recording through the whole pipeline.
        var wav = Array.IndexOf(e.Args, "--dictate-wav");
        if (wav >= 0 && wav + 1 < e.Args.Length) _ = controller.DictateFileAsync(e.Args[wav + 1]);
    }

    private void ShowWindow()
    {
        if (window == null) return;
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void CreateTray()
    {
        var handsFree = new Forms.ToolStripMenuItem("Start hands-free dictation", null, (_, _) => controller!.ToggleHandsFree());
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Murmur", null, (_, _) => ShowWindow());
        menu.Items.Add(handsFree);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Murmur", null, (_, _) => Shutdown());
        menu.Opening += (_, _) =>
        {
            handsFree.Text = controller!.Phase == DictationPhase.Recording ? "Stop dictation" : "Start hands-free dictation";
            handsFree.Enabled = controller.IsReady && controller.Phase != DictationPhase.Finishing;
        };

        using var icon = GetResourceStream(new Uri("pack://application:,,,/Murmur.ico")).Stream;
        tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(icon, Forms.SystemInformation.SmallIconSize),
            ContextMenuStrip = menu,
            Visible = true,
        };
        tray.MouseClick += (_, click) =>
        {
            if (click.Button == Forms.MouseButtons.Left) ShowWindow();
        };
        void Describe()
        {
            var text = "Murmur - " + controller!.Status.Title;
            tray.Text = text.Length > 63 ? text[..63] : text;  // the tooltip's hard limit
        }
        controller!.Changed += Describe;
        Describe();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        controller?.Shutdown();
        tray?.Dispose();
        base.OnExit(e);
    }
}

/// The "run at sign-in" entry in the current user's registry.
public static class LaunchAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue("Murmur") is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Murmur", $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue("Murmur", false);
        }
    }
}
