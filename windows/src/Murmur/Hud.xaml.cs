using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Murmur;

/// The dictation bar: a black island at the bottom of the screen while Murmur
/// listens. The words being written on top; below them the timer, the waveform
/// and the app the text is going to. It never takes focus or blocks a click.
public partial class Hud : Window
{
    private static readonly double[] BarWeights = [0.5, 0.8, 1.0, 0.8, 0.5];
    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x9F, 0x0A));

    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer hideTimer = new();
    private DateTime startedAt;
    private bool recording;

    public Hud()
    {
        InitializeComponent();
        clock.Tick += (_, _) => ShowElapsed();
        hideTimer.Tick += (_, _) => HideNow();
        SizeChanged += (_, _) => Place();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var window = new WindowInteropHelper(this).Handle;
        Native.SetWindowLong(window, Native.GWL_EXSTYLE, Native.GetWindowLong(window, Native.GWL_EXSTYLE)
            | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TRANSPARENT);
    }

    // shortcut: always on the primary screen; follow the foreground window's
    // monitor if dictating on a second screen makes the bar hard to see.
    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + (area.Width - ActualWidth) / 2;
        Top = area.Bottom - ActualHeight;
    }

    public string? TargetApp
    {
        set
        {
            AppName.Text = value ?? "";
            AppChip.Visibility = recording && !string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public string PartialText
    {
        set
        {
            if (recording) SetWords(value);
        }
    }

    /// 0...1 microphone level.
    public float Level
    {
        set
        {
            for (var i = 0; i < BarWeights.Length; i++)
                ((Rectangle)Bars.Children[i]).Height = Math.Max(4, Math.Clamp(value, 0.12, 1) * BarWeights[i] * 18);
        }
    }

    public void ShowRecording()
    {
        startedAt = DateTime.Now;
        SetWords("");
        Level = 0;
        Present(recording: true, working: false);
        ShowElapsed();
        clock.Start();
    }

    public void ShowTranscribing() => Present(recording: false, working: true);

    public void ShowResult(bool success, string message, double seconds = 1.4)
    {
        SetWords(message);
        Outcome.Text = success ? "\uE73E" : "\uE7BA";
        Outcome.Foreground = success ? Good : Bad;
        Present(recording: false, working: false);
        hideTimer.Interval = TimeSpan.FromSeconds(seconds);
        hideTimer.Start();
    }

    public void HideNow()
    {
        hideTimer.Stop();
        clock.Stop();
        recording = false;
        Hide();
    }

    private void Present(bool recording, bool working)
    {
        hideTimer.Stop();
        if (!recording) clock.Stop();
        this.recording = recording;
        Bars.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        Timer.Visibility = recording ? Visibility.Visible : Visibility.Hidden;
        Dots.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        Outcome.Visibility = recording || working ? Visibility.Collapsed : Visibility.Visible;
        AppChip.Visibility = recording && AppName.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Show();
        Place();
    }

    private void ShowElapsed()
    {
        var seconds = (int)(DateTime.Now - startedAt).TotalSeconds;
        Timer.Text = $"{seconds / 60}:{seconds % 60:00}";
    }

    private void SetWords(string text)
    {
        // WPF cannot trim a text block at its start, so keep the tail that fits two lines.
        const int fits = 78;
        text = text.Replace('\n', ' ');
        if (text.Length > fits)
        {
            var cut = text.IndexOf(' ', text.Length - fits);
            text = "…" + text[(cut < 0 ? text.Length - fits : cut + 1)..];
        }
        Words.Text = text;
        Words.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
