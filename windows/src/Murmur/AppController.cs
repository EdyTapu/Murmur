using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Murmur;

public enum DictationPhase { Idle, Recording, Finishing }

/// Central coordinator: hotkey, record, transcribe, clean, insert, history.
/// Everything here runs on the UI thread.
public sealed class AppController
{
    /// A hold shorter than this is a tap, which switches to hands-free.
    private const double TapSeconds = 0.35;
    /// Hard cap on one dictation.
    private const double MaxSessionSeconds = 600;
    /// The live preview re-transcribes this much recent audio, which keeps it
    /// under a second and so never holds up the final transcription for long.
    private const double PreviewSeconds = 30;

    public Settings Settings { get; } = Settings.Load();
    public HistoryStore History { get; } = new();
    public DictionaryStore Dictionary { get; } = new();
    public Transcriber Transcriber { get; } = new();
    public DictationPhase Phase { get; private set; }

    /// The dictation phase or the speech model's state changed.
    public event Action? Changed;

    private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
    private readonly AudioRecorder recorder = new();
    private readonly HotkeyMonitor hotkey = new();
    private readonly OutputMuter muter = new();
    private readonly Hud hud = new();
    private readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool handsFree;
    private long keyDownAt;
    private DateTime startedAt;
    private CancellationTokenSource? preview;

    public void Start()
    {
        recorder.Level += level => ui.BeginInvoke(() => hud.Level = level);
        // Timed on the hook thread, so a busy UI thread cannot turn a tap into a hold.
        hotkey.KeyDown += () => { var at = Environment.TickCount64; ui.BeginInvoke(() => HotkeyDown(at)); };
        hotkey.KeyUp += () => { var at = Environment.TickCount64; ui.BeginInvoke(() => HotkeyUp(at)); };
        hotkey.Use(Settings.Hotkey);
        watch.Tick += (_, _) => Watch();
        Transcriber.StateChanged += _ => ui.BeginInvoke(() => Changed?.Invoke());
        _ = Transcriber.LoadAsync();
        // The first UI Automation call is slow; make it now rather than on the first dictation.
        _ = InsertionEngine.FocusIsPasswordFieldAsync();
        Log.Info($"Murmur started, dictation key {Settings.Label(Settings.Hotkey)}, hook installed: {hotkey.IsInstalled}");
    }

    public void ApplySettings()
    {
        Settings.Save();
        hotkey.Use(Settings.Hotkey);
        Changed?.Invoke();
    }

    /// Undo anything that must not outlive the app (a muted output).
    public void Shutdown()
    {
        recorder.Stop();
        muter.Restore();
        hotkey.Dispose();
        hud.Close();
    }

    // MARK: Status, for the Home page and the tray

    public bool IsReady => Transcriber.State.Phase == ModelPhase.Ready;

    public (string Title, string Detail) Status => Transcriber.State switch
    {
        { Phase: ModelPhase.Downloading } state =>
            ($"Downloading the speech model… {(int)(state.Progress * 100)}%", "This happens once. It is about 500 MB."),
        { Phase: ModelPhase.Failed } state => ("The speech model failed to load", state.Error ?? ""),
        { Phase: ModelPhase.Ready } when !hotkey.IsInstalled =>
            ("The dictation key is unavailable", "Windows refused the keyboard hook. Use Start hands-free instead."),
        { Phase: ModelPhase.Ready } when Phase == DictationPhase.Recording =>
            ("Listening…", "Speak, then release the key or go quiet."),
        { Phase: ModelPhase.Ready } =>
            ("Ready", $"Hold {Settings.Label(Settings.Hotkey)} to dictate, quick-tap for hands-free. Everything stays on this PC."),
        _ => ("Loading the speech model…", "Dictation is ready in a few seconds."),
    };

    // MARK: Hotkey

    private void HotkeyDown(long at)
    {
        if (Phase == DictationPhase.Idle)
        {
            keyDownAt = at;
            Begin(handsFree: false);
        }
        else if (Phase == DictationPhase.Recording && handsFree)
        {
            // A press while hands-free stops it.
            keyDownAt = 0;
            Finish();
        }
    }

    private void HotkeyUp(long at)
    {
        if (Phase != DictationPhase.Recording || handsFree || keyDownAt == 0) return;
        var held = (at - keyDownAt) / 1000.0;
        keyDownAt = 0;
        // A quick tap switches to hands-free: it stops on the next press or on silence.
        if (held < TapSeconds) handsFree = true;
        else Finish();
    }

    public void ToggleHandsFree()
    {
        if (Phase == DictationPhase.Idle) Begin(handsFree: true);
        else if (Phase == DictationPhase.Recording) Finish();
    }

    // MARK: Recording

    private void Begin(bool handsFree)
    {
        if (!IsReady)
        {
            hud.ShowResult(false, Transcriber.State.Phase == ModelPhase.Failed
                ? "Speech model failed to load - open Murmur"
                : Status.Title);
            return;
        }
        try
        {
            recorder.Start(Settings.MicDeviceId);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Info("Could not start the microphone: " + error);
            hud.ShowResult(false, AudioRecorder.InputDevices().Count == 0
                ? "No microphone found - plug one in"
                : "Couldn't start the microphone - check Windows privacy settings", 3);
            return;
        }

        this.handsFree = handsFree;
        Phase = DictationPhase.Recording;
        startedAt = DateTime.Now;
        hud.TargetApp = InsertionEngine.CaptureContext().AppName;
        hud.ShowRecording();
        if (Settings.SoundFeedback) Sounds.PlayStart();
        if (Settings.MuteWhileDictating) _ = MuteSoon();
        preview = new CancellationTokenSource();
        _ = PreviewLoop(preview.Token);
        watch.Start();
        Changed?.Invoke();
    }

    /// After the start sound has played, so it is still heard.
    private async Task MuteSoon()
    {
        var session = startedAt;
        await Task.Delay(250);
        if (Phase == DictationPhase.Recording && session == startedAt) muter.Mute();
    }

    /// Runs four times a second while recording.
    private void Watch()
    {
        if (Phase != DictationPhase.Recording) return;
        var elapsed = (DateTime.Now - startedAt).TotalSeconds;
        // Text lands wherever the user is when they stop, so the bar follows them.
        hud.TargetApp = InsertionEngine.CaptureContext().AppName;
        if (elapsed > 2 && !recorder.HasSignal) hud.PartialText = "No sound from the microphone";
        var quiet = handsFree && Settings.SilenceAutoStop && recorder.HasDetectedVoice
            && recorder.SecondsSinceLastVoice > Settings.SilenceSeconds;
        if (quiet || elapsed > MaxSessionSeconds) Finish();
    }

    /// Show the words as they are recognized.
    private async Task PreviewLoop(CancellationToken stop)
    {
        while (true)
        {
            await Task.Delay(700);
            if (stop.IsCancellationRequested) return;
            if (recorder.CapturedSeconds < 0.6) continue;
            var snapshot = recorder.Snapshot(PreviewSeconds);
            string text;
            try { text = await Task.Run(() => Transcriber.Transcribe(snapshot)); }
            catch (InvalidOperationException) { return; }
            if (stop.IsCancellationRequested) return;
            if (text.Length > 0) hud.PartialText = text;
        }
    }

    private void Finish()
    {
        if (Phase != DictationPhase.Recording) return;
        Phase = DictationPhase.Finishing;
        preview?.Cancel();
        watch.Stop();
        hud.ShowTranscribing();
        muter.Restore();
        var samples = recorder.Stop();
        Changed?.Invoke();
        _ = ProcessAsync(samples);
    }

    /// Transcribe a recording and type it into the focused window, exactly as a
    /// dictation would: the way to test Murmur without a microphone.
    public async Task DictateFileAsync(string wavPath)
    {
        while (Transcriber.State.Phase is not (ModelPhase.Ready or ModelPhase.Failed)) await Task.Delay(100);
        if (Phase != DictationPhase.Idle || !IsReady) return;
        Phase = DictationPhase.Finishing;
        hud.TargetApp = InsertionEngine.CaptureContext().AppName;
        hud.ShowTranscribing();
        var samples = await Task.Run(() => WavFile.Read(wavPath));
        await ProcessAsync(samples);
    }

    // MARK: Pipeline

    private async Task ProcessAsync(float[] samples)
    {
        try
        {
            var seconds = (double)samples.Length / Transcriber.SampleRate;
            if (samples.Length == 0)
            {
                hud.ShowResult(false, "Didn't catch that");
                return;
            }
            if (seconds <= 0.25)
            {
                hud.HideNow();
                return;
            }
            // Recording ran but the microphone delivered silence: say so plainly.
            if (samples.Max(Math.Abs) < 0.0005f)
            {
                hud.ShowResult(false, "No sound detected - check your microphone", 2.2);
                return;
            }

            var raw = await Task.Run(() => Transcriber.Transcribe(samples));
            Log.Info($"Dictation: {seconds:F1} s, {raw.Length} characters");
            if (raw.Length == 0)
            {
                hud.ShowResult(false, "Didn't catch that");
                return;
            }

            // "None" still honors spoken commands (scratch that) but edits nothing else.
            var rules = RulesCleaner.Clean(raw, removeFillers: true, Settings.SpokenPunctuation);
            if (rules.Cancelled)
            {
                hud.ShowResult(true, "Scratched");
                return;
            }
            if (Settings.CleanupLevel == CleanupLevel.None) rules = new RulesCleaner.Output(raw);
            var text = DictionaryStore.Apply(rules.Text, Dictionary.Terms, Dictionary.Snippets)
                + new string('\n', rules.TrailingNewlines);
            if (text.Length == 0)
            {
                hud.ShowResult(false, "Didn't catch that");
                return;
            }

            // Captured now, not at key-down: the text goes where the user is when they stop.
            var context = InsertionEngine.CaptureContext();
            var outcome = await InsertionEngine.InsertAsync(text, context);
            History.Add(new HistoryEntry
            {
                RawText = raw, FinalText = text, AppName = context.AppName, Outcome = outcome.Label, Duration = seconds,
            }, Settings.HistoryRetention);

            if (outcome.Success)
            {
                if (Settings.SoundFeedback) Sounds.PlayDone();
                var flat = text.Replace('\n', ' ').Trim();
                hud.ShowResult(true, flat.Length > 60 ? "…" + flat[^57..] : flat);
            }
            else
            {
                // Nothing is ever lost: it is in History, and on the clipboard too.
                InsertionEngine.CopyToClipboard(text);
                hud.ShowResult(false, outcome.Label.EndsWith("secure-field")
                    ? "Password field - copied to clipboard"
                    : "Couldn't insert - copied to clipboard", 2.2);
            }
        }
        catch (Exception error)
        {
            // Last line of defence for a background pipeline nobody awaits:
            // report it instead of leaving the bar stuck on "transcribing".
            Log.Info("Dictation failed: " + error);
            hud.ShowResult(false, "Transcription failed");
        }
        finally
        {
            Phase = DictationPhase.Idle;
            Changed?.Invoke();
        }
    }
}
