using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Murmur;

/// The dashboard: Home, History, Dictionary, Snippets, Settings.
public partial class MainWindow : Window
{
    private static readonly double[] SilenceChoices = [0, 1.5, 2.5, 4];

    private readonly AppController controller;
    /// True while the controls are being filled in, so that is not taken for the user changing a setting.
    private bool loading;

    public sealed record RecentRow(string Time, string Line, string? App, Thickness Divider)
    {
        public bool HasApp => !string.IsNullOrEmpty(App);
    }

    public sealed record HistoryRow(HistoryEntry Entry)
    {
        public string Text => Entry.FinalText.TrimEnd();
        public string When => Entry.Date.Date == DateTime.Today ? $"Today, {Entry.Date:t}" : $"{Entry.Date:MMM d}, {Entry.Date:t}";
        public string? App => Entry.AppName;
        public bool HasApp => !string.IsNullOrEmpty(App);
        public string Problem => Entry.Outcome.StartsWith("history-only") ? "Not inserted" : "";
    }

    public sealed record TermRow(DictionaryTerm Term)
    {
        public string Canonical => Term.Canonical;
        public string Heard => Term.Aliases.Count > 0 ? "heard as " + string.Join(", ", Term.Aliases) : "";
    }

    public MainWindow(AppController controller)
    {
        InitializeComponent();
        this.controller = controller;
        controller.Changed += RefreshHome;
        controller.History.Changed += () =>
        {
            RefreshHome();
            RefreshHistory(this, EventArgs.Empty);
        };
        controller.Dictionary.Changed += RefreshDictionary;
        LoadSettings();
        RefreshDictionary();
        RefreshHistory(this, EventArgs.Empty);
        NavHome.IsChecked = true;
        RefreshHome();
    }

    /// Closing the window keeps Murmur running in the tray.
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void Navigate(object sender, EventArgs e)
    {
        foreach (var (nav, page) in new (RadioButton, UIElement)[]
        {
            (NavHome, HomePage), (NavHistory, HistoryPage), (NavDictionary, DictionaryPage),
            (NavSnippets, SnippetsPage), (NavSettings, SettingsPage),
        })
        {
            page.Visibility = nav.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // MARK: Home

    private void RefreshHome()
    {
        var (title, detail) = controller.Status;
        var recording = controller.Phase == DictationPhase.Recording;
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        StatusGlyph.Foreground = controller.IsReady ? (Brush)FindResource("BrandGradient") : Brushes.DarkOrange;
        HandsFreeButton.Content = recording ? "Stop" : "Start hands-free";
        HandsFreeButton.IsEnabled = controller.IsReady && controller.Phase != DictationPhase.Finishing;

        var history = controller.History;
        StatWeek.Text = history.WordsSince(DateTime.Today.AddDays(-6)).ToString("N0");
        StatSpeed.Text = history.WordsPerMinute?.ToString() ?? "-";
        StatStreak.Text = history.DayStreak().ToString();
        StatCount.Text = history.Entries.Count.ToString("N0");

        var recent = history.Entries.Take(6).ToList();
        RecentList.ItemsSource = recent.Select((entry, index) => new RecentRow(
            entry.Date.Date == DateTime.Today ? entry.Date.ToString("t") : entry.Date.ToString("MMM d"),
            entry.FinalText.Replace('\n', ' ').Trim(), entry.AppName,
            new Thickness(0, 0, 0, index == recent.Count - 1 ? 0 : 1))).ToList();
        RecentCard.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentEmpty.Visibility = recent.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        RecentEmpty.Text = $"Nothing yet. Click into any text field, hold {Settings.Label(controller.Settings.Hotkey)}, and speak.";
    }

    private void ToggleHandsFree(object sender, EventArgs e) => controller.ToggleHandsFree();

    // MARK: History

    private void RefreshHistory(object sender, EventArgs e)
    {
        var search = HistorySearch.Text.Trim();
        var rows = controller.History.Entries
            .Where(entry => search.Length == 0
                || entry.FinalText.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || (entry.AppName?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false))
            .Select(entry => new HistoryRow(entry)).ToList();
        HistoryList.ItemsSource = rows;
        HistoryEmpty.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryEmpty.Text = search.Length > 0 ? "No dictations match." : "Every dictation is kept here, even one that could not be inserted.";
    }

    private void CopyEntry(object sender, EventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is HistoryRow row) InsertionEngine.CopyToClipboard(row.Text);
    }

    private void ClearHistory(object sender, EventArgs e)
    {
        if (controller.History.Entries.Count == 0) return;
        var answer = MessageBox.Show(this, "Delete every saved dictation? This cannot be undone.", "Clear history",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) controller.History.Clear();
    }

    // MARK: Dictionary and snippets

    private void RefreshDictionary()
    {
        var dictionary = controller.Dictionary;
        TermList.ItemsSource = dictionary.Terms.Select(term => new TermRow(term)).ToList();
        TermsEmpty.Visibility = dictionary.Terms.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        SnippetList.ItemsSource = dictionary.Snippets.ToList();
        SnippetsEmpty.Visibility = dictionary.Snippets.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddTerm(object sender, EventArgs e)
    {
        var spelling = TermSpelling.Text.Trim();
        if (spelling.Length == 0)
        {
            TermSpelling.Focus();
            return;
        }
        controller.Dictionary.Terms.Add(new DictionaryTerm
        {
            Canonical = spelling,
            Aliases = TermAliases.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
        });
        TermSpelling.Text = TermAliases.Text = "";
        SaveDictionary();
        TermSpelling.Focus();
    }

    private void AddSnippet(object sender, EventArgs e)
    {
        var trigger = SnippetTrigger.Text.Trim();
        if (trigger.Length == 0 || SnippetExpansion.Text.Length == 0)
        {
            (trigger.Length == 0 ? SnippetTrigger : SnippetExpansion).Focus();
            return;
        }
        controller.Dictionary.Snippets.Add(new Snippet { Trigger = trigger, Expansion = SnippetExpansion.Text });
        SnippetTrigger.Text = SnippetExpansion.Text = "";
        SaveDictionary();
        SnippetTrigger.Focus();
    }

    private void SubmitOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender == TermAliases) AddTerm(sender, e);
        else AddSnippet(sender, e);
    }

    private void RemoveTerm(object sender, EventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is TermRow row) controller.Dictionary.Terms.Remove(row.Term);
        SaveDictionary();
    }

    private void RemoveSnippet(object sender, EventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is Snippet snippet) controller.Dictionary.Snippets.Remove(snippet);
        SaveDictionary();
    }

    private void SaveDictionary()
    {
        controller.Dictionary.Save();
        RefreshDictionary();
    }

    // MARK: Settings

    private void LoadSettings()
    {
        loading = true;
        var settings = controller.Settings;
        HotkeyBox.ItemsSource = Enum.GetValues<HotkeyChoice>().Select(Settings.Label).ToList();
        HotkeyBox.SelectedIndex = (int)settings.Hotkey;
        SilenceBox.ItemsSource = new[] { "Never, I press the key again", "1.5 seconds of silence", "2.5 seconds of silence", "4 seconds of silence" };
        SilenceBox.SelectedIndex = settings.SilenceAutoStop
            ? Math.Max(1, Array.FindIndex(SilenceChoices, seconds => seconds >= settings.SilenceSeconds))
            : 0;
        CleanupBox.ItemsSource = new[] { "None (raw transcript)", "Light (recommended)" };
        CleanupBox.SelectedIndex = (int)settings.CleanupLevel;
        RetentionBox.ItemsSource = new[] { "Keep the last 1,000", "Delete after 24 hours", "Never store" };
        RetentionBox.SelectedIndex = (int)settings.HistoryRetention;
        MuteBox.IsChecked = settings.MuteWhileDictating;
        SoundBox.IsChecked = settings.SoundFeedback;
        PunctuationBox.IsChecked = settings.SpokenPunctuation;
        StartupBox.IsChecked = LaunchAtLogin.Enabled;
        loading = false;
        LoadMicrophones(this, EventArgs.Empty);
    }

    /// Also runs each time the list opens: microphones come and go.
    private void LoadMicrophones(object sender, EventArgs e)
    {
        loading = true;
        var devices = AudioRecorder.InputDevices();
        devices.Insert(0, new InputDevice("", "Windows default"));
        MicBox.ItemsSource = devices;
        // A chosen microphone that is unplugged shows as the default, which is what will be used.
        MicBox.SelectedItem = devices.FirstOrDefault(device => device.Id == controller.Settings.MicDeviceId) ?? devices[0];
        loading = false;
    }

    private void SettingChanged(object sender, EventArgs e)
    {
        if (loading) return;
        var settings = controller.Settings;
        settings.Hotkey = (HotkeyChoice)HotkeyBox.SelectedIndex;
        // Picking "Windows default" clears the choice; an unplugged choice is otherwise kept.
        if (sender == MicBox) settings.MicDeviceId = (MicBox.SelectedItem as InputDevice)?.Id ?? "";
        settings.SilenceAutoStop = SilenceBox.SelectedIndex > 0;
        if (settings.SilenceAutoStop) settings.SilenceSeconds = SilenceChoices[SilenceBox.SelectedIndex];
        settings.CleanupLevel = (CleanupLevel)CleanupBox.SelectedIndex;
        settings.HistoryRetention = (HistoryRetention)RetentionBox.SelectedIndex;
        settings.MuteWhileDictating = MuteBox.IsChecked == true;
        settings.SoundFeedback = SoundBox.IsChecked == true;
        settings.SpokenPunctuation = PunctuationBox.IsChecked == true;
        controller.ApplySettings();
    }

    private void StartupChanged(object sender, EventArgs e) => LaunchAtLogin.Enabled = StartupBox.IsChecked == true;

    private void OpenDataFolder(object sender, EventArgs e) => Process.Start("explorer.exe", AppPaths.Data);
}
