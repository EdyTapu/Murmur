using System.Runtime.InteropServices;

namespace Murmur;

public readonly record struct Correction(string Heard, string Corrected);

/// Learns dictionary entries from the user's own fixes: after a dictation is
/// inserted, the text field is watched, and a misheard word the user retypes
/// becomes an alias for the right spelling.
public static class CorrectionLearner
{
    /// The spelling fixes that turned `baseline` (the field right after the
    /// dictation landed) into `current`, limited to words of `inserted`.
    /// Rewrites, ordinary-word swaps and edits elsewhere in the field are ignored.
    public static List<Correction> Corrections(
        string inserted, string baseline, string current, Func<string, bool> isKnownWord)
    {
        int prefix = 0, shorter = Math.Min(baseline.Length, current.Length);
        while (prefix < shorter && baseline[prefix] == current[prefix]) prefix++;
        var suffix = 0;
        while (suffix < shorter - prefix && baseline[^(suffix + 1)] == current[^(suffix + 1)]) suffix++;
        // Grow the changed span to whole words.
        while (prefix > 0 && !char.IsWhiteSpace(baseline[prefix - 1])) prefix--;
        while (suffix > 0 && !char.IsWhiteSpace(baseline[^suffix])) suffix--;

        var oldWords = Text.Words(baseline[prefix..^suffix]);
        var newWords = Text.Words(current[prefix..^suffix]);
        // A span this large is a rewrite (or a cleared field), not a spelling fix.
        if (oldWords.Length > 40 || newWords.Length > 40) return [];

        // Punctuation typed next to a word is not a change to the word.
        bool Same(int i, int j) => Text.TrimPunctuation(oldWords[i]) == Text.TrimPunctuation(newWords[j]);
        // Longest common subsequence: the words outside it were removed or added.
        var common = new int[oldWords.Length + 1, newWords.Length + 1];
        for (var i = oldWords.Length - 1; i >= 0; i--)
            for (var j = newWords.Length - 1; j >= 0; j--)
                common[i, j] = Same(i, j) ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        HashSet<int> removed = [], added = [];
        for (int i = 0, j = 0; i < oldWords.Length || j < newWords.Length;)
        {
            if (i < oldWords.Length && j < newWords.Length && Same(i, j)) { i++; j++; }
            else if (j == newWords.Length || (i < oldWords.Length && common[i + 1, j] >= common[i, j + 1])) removed.Add(i++);
            else added.Add(j++);
        }

        var dictated = inserted.ToLowerInvariant();
        List<Correction> found = [];
        for (int i = 0, j = 0; i < oldWords.Length || j < newWords.Length;)
        {
            List<string> heardWords = [], correctedWords = [];
            while (removed.Contains(i)) heardWords.Add(oldWords[i++]);
            while (added.Contains(j)) correctedWords.Add(newWords[j++]);
            if (heardWords.Count == 0 && correctedWords.Count == 0)
            {
                i++;
                j++;
                continue;
            }
            if (heardWords.Count is < 1 or > 3 || correctedWords.Count is < 1 or > 3) continue;
            var heard = Text.TrimPunctuation(string.Join(' ', heardWords));
            var corrected = Text.TrimPunctuation(string.Join(' ', correctedWords));
            if (heard.Length > 0 && corrected.Length > 0 && heard != corrected
                && dictated.Contains(heard.ToLowerInvariant())
                // Only names and jargon are worth remembering, and a plain word
                // must never become an alias: "their" → "there" would then
                // rewrite every "their".
                && !correctedWords.All(isKnownWord)
                && !(heardWords.Count == 1 && isKnownWord(heard))
                && SoundsAlike(heard, corrected))
                found.Add(new Correction(heard, corrected));
        }
        return found;
    }

    /// A misrecognition resembles what was said; a reworded phrase does not.
    public static bool SoundsAlike(string a, string b)
    {
        var x = a.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        var y = b.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return x.Length > 0 && y.Length > 0 && Distance(x, y) * 2 <= Math.Max(x.Length, y.Length);
    }

    /// Levenshtein distance, two rows.
    private static int Distance(char[] x, char[] y)
    {
        var previous = Enumerable.Range(0, y.Length + 1).ToArray();
        for (var r = 0; r < x.Length; r++)
        {
            var row = new int[y.Length + 1];
            row[0] = r + 1;
            for (var c = 0; c < y.Length; c++)
                row[c + 1] = Math.Min(previous[c] + (x[r] == y[c] ? 0 : 1), Math.Min(previous[c + 1] + 1, row[c] + 1));
            previous = row;
        }
        return previous[y.Length];
    }
}

/// Polls the text field a dictation was inserted into and reports the
/// corrections the user made there. Works wherever the field's text is
/// readable; elsewhere (terminals, games) it silently does nothing.
public sealed class CorrectionWatcher
{
    /// Raised on a background thread.
    public event Action<List<Correction>>? Learned;

    private CancellationTokenSource? cancel;

    /// Start watching a field. Call right after a successful insertion.
    /// <param name="read">The field's text now, or null when it cannot be read. Called off the UI thread.</param>
    public void Watch(string inserted, Func<string?> read, Func<string, bool>? isKnownWord = null)
    {
        Stop();
        var target = inserted.Trim();
        if (target.Length == 0) return;
        var stop = (cancel = new CancellationTokenSource()).Token;
        isKnownWord ??= Spelling.IsKnownWord;

        _ = Task.Run(async () =>
        {
            // A paste lands a moment after the keys are sent.
            string? baseline = null;
            for (var attempt = 0; attempt < 4 && !stop.IsCancellationRequested; attempt++)
            {
                baseline = read();
                if (baseline?.Contains(target) == true) break;
                await Task.Delay(250);
            }
            if (baseline == null || baseline.Length >= 200_000 || !baseline.Contains(target))
            {
                Log.Info("Not watching for corrections: the field " + (baseline == null ? "cannot be read" : "does not show the dictation"));
                return;
            }

            List<Correction> candidate = [], reported = [];
            var stablePolls = 0;
            // 60 s is enough to fix a word; watching longer risks reading unrelated edits.
            for (var poll = 0; poll < 240; poll++)
            {
                try { await Task.Delay(250, stop); }
                catch (OperationCanceledException) { break; }
                // An emptied field means the message was sent; what was there last stands.
                if (read() is not { } current || string.IsNullOrWhiteSpace(current)) break;
                var found = CorrectionLearner.Corrections(target, baseline, current, isKnownWord);
                // A half-typed word ("Robl" on the way to "Roblox") never settles, so it is never learned.
                stablePolls = found.SequenceEqual(candidate) ? stablePolls + 1 : 0;
                candidate = found;
                if (stablePolls >= 6 && !candidate.SequenceEqual(reported))
                {
                    Learned?.Invoke(candidate.Except(reported).ToList());
                    reported = candidate;
                }
            }
            // Sent or superseded: a fix that had settled for half a second counts.
            if (stablePolls >= 2 && !candidate.SequenceEqual(reported))
                Learned?.Invoke(candidate.Except(reported).ToList());
        });
    }

    /// End the current watch; a fix that had settled is still reported.
    public void Stop()
    {
        cancel?.Cancel();
        cancel = null;
    }
}

/// Windows' own spell checker, to tell an ordinary word from a name.
public static class Spelling
{
    private static readonly Lazy<ISpellChecker?> Checker = new(() =>
    {
        try
        {
            var factory = (ISpellCheckerFactory)new SpellCheckerFactory();
            // The speech model only writes English.
            foreach (var language in new[] { "en-US", "en-GB" })
                if (factory.IsSupported(language)) return factory.CreateSpellChecker(language);
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            Log.Info("Spell checker unavailable: " + error.Message);
        }
        return null;
    });

    public static bool Available => Checker.Value != null;

    /// Without a spell checker every word counts as known, so nothing is learned:
    /// learning ordinary words would corrupt later dictations.
    public static bool IsKnownWord(string word)
    {
        if (Checker.Value is not { } checker) return true;
        try
        {
            lock (checker) return checker.Check(word).Next(out _) != 0;
        }
        catch (COMException)
        {
            return true;
        }
    }

    [ComImport, Guid("7AB36653-1796-484B-BDFA-E74F1DB7C1DC")]
    private class SpellCheckerFactory;

    [ComImport, Guid("8E018A9D-2415-4677-BF08-794EA61F94BB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellCheckerFactory
    {
        [return: MarshalAs(UnmanagedType.IUnknown)] object SupportedLanguages();
        [return: MarshalAs(UnmanagedType.Bool)] bool IsSupported([MarshalAs(UnmanagedType.LPWStr)] string language);
        ISpellChecker CreateSpellChecker([MarshalAs(UnmanagedType.LPWStr)] string language);
    }

    // Only the leading methods of each interface are declared; the rest are never called.
    [ComImport, Guid("B6FD0B71-E2BC-4653-8D05-F197E412770B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellChecker
    {
        [return: MarshalAs(UnmanagedType.LPWStr)] string LanguageTag();
        ISpellingErrors Check([MarshalAs(UnmanagedType.LPWStr)] string text);
    }

    [ComImport, Guid("803E3BD4-2828-4410-8290-418D1D73C762"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISpellingErrors
    {
        /// 0 with an error, 1 when there are no more.
        [PreserveSig] int Next([MarshalAs(UnmanagedType.IUnknown)] out object? error);
    }
}
