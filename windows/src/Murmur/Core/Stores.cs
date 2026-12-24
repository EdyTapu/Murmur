using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Murmur;

/// Where Murmur keeps its files. Portable: a "data" folder beside the exe, so
/// the app and everything it stores stay on one drive. MURMUR_DATA overrides it.
public static class AppPaths
{
    public static string Data { get; } = Directory.CreateDirectory(
        Environment.GetEnvironmentVariable("MURMUR_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(AppContext.BaseDirectory, "data")).FullName;

    public static string Models => Directory.CreateDirectory(Path.Combine(Data, "models")).FullName;
}

public static class Log
{
    private static readonly object Gate = new();
    private static readonly string File = Path.Combine(AppPaths.Data, "murmur.log");

    static Log()
    {
        // One previous log is plenty for a bug report.
        try { if (new FileInfo(File) is { Exists: true, Length: > 1_000_000 }) System.IO.File.Move(File, File + ".old", true); }
        catch (IOException) { }
    }

    public static void Info(string message)
    {
        lock (Gate)
        {
            try { System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}"); }
            catch (IOException) { }
        }
    }
}

/// JSON files, written atomically. The key names match the Mac app's files, so a
/// dictionary.json copied from a Mac loads as is.
public static class JsonFile
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static T Read<T>(string path) where T : new()
    {
        if (!File.Exists(path)) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            // Never overwrite a file we could not read: set it aside and start fresh.
            var aside = path + ".unreadable";
            Log.Info($"Could not read {path} ({error.Message}); kept as {aside}");
            try { File.Move(path, aside, true); } catch (IOException) { }
            return new T();
        }
    }

    public static void Write<T>(string path, T value)
    {
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
            File.Move(temp, path, true);
        }
        catch (IOException error)
        {
            Log.Info($"Could not save {path}: {error.Message}");
        }
    }
}

public enum HotkeyChoice { LeftAlt, RightCtrl, RightAlt, CapsLock }

public enum CleanupLevel { None, Light }

public enum HistoryRetention { Forever, Day, Never }

public sealed class Settings
{
    public HotkeyChoice Hotkey { get; set; } = HotkeyChoice.LeftAlt;
    /// Empty means the Windows default input device.
    public string MicDeviceId { get; set; } = "";
    public CleanupLevel CleanupLevel { get; set; } = CleanupLevel.Light;
    public bool SpokenPunctuation { get; set; } = true;
    public bool MuteWhileDictating { get; set; } = true;
    public bool SoundFeedback { get; set; } = true;
    public bool SilenceAutoStop { get; set; } = true;
    public double SilenceSeconds { get; set; } = 2.5;
    public HistoryRetention HistoryRetention { get; set; } = HistoryRetention.Forever;

    private static string FilePath => Path.Combine(AppPaths.Data, "settings.json");

    public static Settings Load() => JsonFile.Read<Settings>(FilePath);

    public void Save() => JsonFile.Write(FilePath, this);

    public static string Label(HotkeyChoice key) => key switch
    {
        HotkeyChoice.RightCtrl => "Right Ctrl",
        HotkeyChoice.RightAlt => "Right Alt",
        HotkeyChoice.CapsLock => "Caps Lock",
        _ => "Left Alt",
    };
}

public sealed class DictionaryTerm
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// The correct spelling to produce, for example "Rojo".
    public string Canonical { get; set; } = "";
    /// Misrecognitions to replace, matched whole-word and case-insensitively.
    public List<string> Aliases { get; set; } = [];
}

public sealed class Snippet
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// Spoken trigger, matched against the whole utterance ("insert my email").
    public string Trigger { get; set; } = "";
    public string Expansion { get; set; } = "";
}

/// Personal dictionary and snippets, in dictionary.json.
public sealed class DictionaryStore
{
    public sealed class FileModel
    {
        public List<DictionaryTerm> Terms { get; set; } = [];
        public List<Snippet> Snippets { get; set; } = [];
        /// What this version does not use (the Mac app's transforms) is written back untouched.
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    private readonly string path;
    private FileModel model;

    public DictionaryStore(string? directory = null)
    {
        path = Path.Combine(directory ?? AppPaths.Data, "dictionary.json");
        model = JsonFile.Read<FileModel>(path);
    }

    public List<DictionaryTerm> Terms => model.Terms;
    public List<Snippet> Snippets => model.Snippets;

    /// A fix was learned from the user's typing.
    public event Action? Changed;

    public void Save() => JsonFile.Write(path, model);

    /// Record a fix the user made by hand: `heard` now always becomes `corrected`.
    public void Learn(string heard, string corrected)
    {
        foreach (var term in Terms)
            term.Aliases.RemoveAll(alias => string.Equals(alias, heard, StringComparison.OrdinalIgnoreCase));
        if (Terms.Find(term => term.Canonical == corrected) is { } known) known.Aliases.Add(heard);
        else Terms.Add(new DictionaryTerm { Canonical = corrected, Aliases = [heard] });
        Save();
        Changed?.Invoke();
    }

    /// Snippets match the whole utterance; dictionary aliases are replaced inside it.
    public static string Apply(string text, IEnumerable<DictionaryTerm> terms, IEnumerable<Snippet> snippets)
    {
        var normalized = RulesCleaner.NormalizedPhrase(text);
        foreach (var snippet in snippets)
        {
            if (snippet.Trigger.Length > 0 && normalized == RulesCleaner.NormalizedPhrase(snippet.Trigger))
                return snippet.Expansion;
        }
        foreach (var term in terms)
        {
            foreach (var alias in term.Aliases.Where(alias => alias.Length > 0))
            {
                text = Regex.Replace(
                    text, @"\b" + Regex.Escape(alias) + @"\b", _ => term.Canonical, RegexOptions.IgnoreCase);
            }
        }
        return text;
    }
}

public sealed class HistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime Date { get; set; } = DateTime.Now;
    public string RawText { get; set; } = "";
    public string FinalText { get; set; } = "";
    public string? AppName { get; set; }
    /// "paste", "typed", or "history-only:<reason>".
    public string Outcome { get; set; } = "";
    /// Seconds of audio.
    public double? Duration { get; set; }
}

/// Every dictation is saved here, whether or not it could be inserted.
public sealed class HistoryStore
{
    private const int Cap = 1000;
    private readonly string path;

    public List<HistoryEntry> Entries { get; private set; }
    public event Action? Changed;

    public HistoryStore(string? directory = null)
    {
        path = Path.Combine(directory ?? AppPaths.Data, "history.json");
        Entries = JsonFile.Read<List<HistoryEntry>>(path);
    }

    public void Add(HistoryEntry entry, HistoryRetention retention)
    {
        if (retention == HistoryRetention.Never) return;
        Entries.Insert(0, entry);
        if (retention == HistoryRetention.Day) Entries.RemoveAll(old => old.Date < DateTime.Now.AddDays(-1));
        if (Entries.Count > Cap) Entries.RemoveRange(Cap, Entries.Count - Cap);
        Save();
    }

    public void Clear()
    {
        Entries.Clear();
        Save();
    }

    private void Save()
    {
        JsonFile.Write(path, Entries);
        Changed?.Invoke();
    }

    // shortcut: the Home numbers are computed from history, so they forget what
    // falls off the 1,000 entry cap; add the Mac's per-day stats.json if that matters.
    public int WordsSince(DateTime start) =>
        Entries.Where(entry => entry.Date >= start).Sum(entry => Text.Words(entry.FinalText).Length);

    /// Null until there are 10 seconds of timed speech to average over.
    public int? WordsPerMinute
    {
        get
        {
            var timed = Entries.Where(entry => entry.Duration > 0).ToList();
            var seconds = timed.Sum(entry => entry.Duration ?? 0);
            if (seconds < 10) return null;
            return (int)Math.Round(timed.Sum(entry => Text.Words(entry.FinalText).Length) / (seconds / 60));
        }
    }

    /// Days in a row with a dictation, ending today (or yesterday, until today has one).
    public int DayStreak()
    {
        var days = Entries.Select(entry => entry.Date.Date).ToHashSet();
        var day = days.Contains(DateTime.Today) ? DateTime.Today : DateTime.Today.AddDays(-1);
        var streak = 0;
        for (; days.Contains(day); day = day.AddDays(-1)) streak++;
        return streak;
    }
}
