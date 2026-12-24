using System.Text.RegularExpressions;

namespace Murmur;

// Port of RulesCleaner.swift and SpokenFormatting.swift. The patterns and their
// order are the Mac app's; keep the two in step when a rule changes.

/// Deterministic, zero-latency cleanup applied to every transcript.
public static class RulesCleaner
{
    /// <param name="Cancelled">The utterance was a "scratch that" style cancel.</param>
    /// <param name="TrailingNewlines">Line breaks asked for with a trailing "new line" / "new paragraph".</param>
    public readonly record struct Output(string Text, bool Cancelled = false, int TrailingNewlines = 0);

    private static readonly Regex Filler = new(
        @"(?<![\w'])(?:um+|uh+|uhm+|erm+|mmm+|hmm+)(?![\w'])[,.]?", RegexOptions.IgnoreCase);

    private static readonly HashSet<string> CancelPhrases =
        ["scratch that", "cancel", "cancel that", "never mind", "nevermind"];

    public static Output Clean(string raw, bool removeFillers = true, bool spokenPunctuation = true)
    {
        var text = raw.Trim();
        if (text.Length == 0) return new Output("");

        // A whole utterance that is a cancel, or one that ends in "scratch that".
        var phrase = NormalizedPhrase(text);
        if (CancelPhrases.Contains(phrase) || phrase.EndsWith(" scratch that"))
            return new Output("", Cancelled: true);

        text = Backtrack.Apply(text);
        if (removeFillers) text = Filler.Replace(text, "");
        text = CodeCase.Apply(text);
        if (spokenPunctuation) text = SpokenPunctuation.Apply(text);

        var trailingNewlines = 0;
        while (true)
        {
            var norm = NormalizedPhrase(text);
            if (norm == "new paragraph" || norm.EndsWith(" new paragraph"))
                trailingNewlines = Math.Max(trailingNewlines, 2);
            else if (norm == "new line" || norm.EndsWith(" new line"))
                trailingNewlines = Math.Max(trailingNewlines, 1);
            else
                break;
            text = string.Join(" ", Text.Words(text).SkipLast(2));
        }

        // Lists go last: they add line breaks that whitespace repair would flatten.
        return new Output(ListFormatter.Apply(RepairWhitespace(text)), false, trailingNewlines);
    }

    /// Lowercase, punctuation to spaces, whitespace collapsed: for phrase matching.
    public static string NormalizedPhrase(string s) =>
        string.Join(" ", Text.Words(new string(
            s.ToLowerInvariant().Select(c => char.IsPunctuation(c) ? ' ' : c).ToArray())));

    /// Collapse the gaps removals leave behind and capitalize the first letter.
    public static string RepairWhitespace(string s)
    {
        s = Regex.Replace(s, @"\s{2,}", " ");
        s = Regex.Replace(s, @"\s+([,.!?;:])", "$1");
        s = Regex.Replace(s, @"^[\s,.;:]+", "");
        s = Regex.Replace(s, @"([,.!?;:]){2,}", "$1");
        return Text.CapitalizedFirst(s.Trim());
    }
}

internal static class Text
{
    public static string[] Words(string s) =>
        s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public static string TrimPunctuation(string s)
    {
        int start = 0, end = s.Length;
        while (start < end && char.IsPunctuation(s[start])) start++;
        while (end > start && char.IsPunctuation(s[end - 1])) end--;
        return s[start..end];
    }

    public static string Bare(string word) => TrimPunctuation(word.ToLowerInvariant());

    public static string CapitalizedFirst(string s) =>
        s.Length > 0 && char.IsLower(s[0]) ? char.ToUpperInvariant(s[0]) + s[1..] : s;
}

/// Keeps only the corrected version when the speaker changes their mind:
/// "at 2, actually 3" becomes "at 3".
public static class Backtrack
{
    // Parakeet writes spoken numbers as digits. "actually" only counts between two numbers.
    private const string Number = @"\d[\d:.]*";

    private static readonly Regex NumberFix = new(
        @"\b" + Number + @"(?:\s?[ap]\.?m\.?)?,?\s+actually,?\s+(?:make (?:it|that)\s+)?(" + Number + ")",
        RegexOptions.IgnoreCase);

    // A correction follows a pause, which Parakeet writes as punctuation. Without
    // it these are ordinary words: "is there no wait time", "don't scratch that itch".
    private static readonly Regex Marker = new(
        @"\s*[,;.?!…-]+\s*(scratch that|no,? wait|wait,? no|or rather)\b[,;:.]?\s*", RegexOptions.IgnoreCase);

    private static readonly Regex SentenceBreak = new(@"[.!?]\s+");
    private static readonly Regex SentenceEnd = new(@"[.!?](\s|$)");

    public static string Apply(string text)
    {
        text = NumberFix.Replace(text, "$1");
        // Each pass resolves the first marker; a handful is plenty for one dictation.
        for (var pass = 0; pass < 5; pass++)
        {
            var match = Marker.Match(text);
            if (!match.Success) break;
            var before = text[..match.Index];
            var after = text[(match.Index + match.Length)..];
            // Nothing to correct, or nothing to correct it with: leave the words alone.
            if (before.Length == 0 || after.Length == 0) break;

            // Only the sentence being corrected is in scope.
            var breaks = SentenceBreak.Matches(before);
            var sentenceStart = breaks.Count > 0 ? breaks[^1].Index + breaks[^1].Length : 0;
            var scope = Text.Words(before[sentenceStart..]);
            var end = SentenceEnd.Match(after);
            var correction = Text.Words(end.Success ? after[..end.Index] : after);

            var keep = 0;
            if (!match.Groups[1].Value.StartsWith("scratch", StringComparison.OrdinalIgnoreCase)
                && correction.Length > 0)
            {
                // "send it to John, no wait, send it to Jane": restart where the
                // correction's first word was last said. Otherwise swap the same
                // number of trailing words: "Tuesday, no wait, Wednesday".
                if (correction.Length > 1)
                {
                    var first = Text.Bare(correction[0]);
                    var index = Array.FindLastIndex(scope, word => Text.Bare(word) == first);
                    keep = index >= 0 ? index : Math.Max(0, scope.Length - correction.Length);
                }
                else
                {
                    keep = Math.Max(0, scope.Length - 1);
                }
            }
            var head = (before[..sentenceStart] + string.Join(" ", scope.Take(keep))).Trim();
            text = head.Length == 0 ? Text.CapitalizedFirst(after) : head + " " + after;
        }
        return text;
    }
}

/// "Hello comma? How are you question mark?" becomes "Hello, how are you?"
public static class SpokenPunctuation
{
    // Parakeet adds its own mark after a spoken one ("comma?"), so each pattern
    // swallows punctuation on both sides.
    // "period", "colon" and "full stop" are deliberately absent: they end ordinary
    // sentences ("a difficult period.") and Parakeet punctuates sentence ends itself.
    // shortcut: "comma" only counts when a pause follows, so "add a comma." still
    // loses the word; upgrade to an LLM pass if that bites.
    private static readonly (Regex Pattern, string Mark)[] Marks =
    [
        (Spoken("question mark", @"\b[,.?!]?"), "?"),
        (Spoken("exclamation (?:point|mark)", @"\b[,.?!]?"), "!"),
        (Spoken("semicolon", @"\b[,.?!]?"), ";"),
        (Spoken("close (?:parenthesis|paren)", @"\b[,.?!]?"), ")"),
        (Spoken("(?:close|end) quote", @"\b[,.?!]?"), "\u201D"),
        (Spoken("open (?:parenthesis|paren)", @"\b[,.?!]?\s*"), " ("),
        (Spoken("open quote", @"\b[,.?!]?\s*"), " \u201C"),
        (Spoken("comma", @"\b(?:[,.?!]|\s*$)"), ","),
    ];

    private static readonly Regex SentenceStart = new(@"([.?!]\s+)(\p{Ll})");

    private static Regex Spoken(string words, string tail) =>
        new(@"\s*[,.?!]?\s*\b" + words + tail, RegexOptions.IgnoreCase);

    public static string Apply(string text)
    {
        foreach (var (pattern, mark) in Marks) text = pattern.Replace(text, _ => mark);
        // A mark we just placed may have started a new sentence.
        text = SentenceStart.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant());
        return text.Trim(' ', '\t');
    }
}

/// "One, buy milk. Two, call mom." becomes a numbered list;
/// "bullet point apples bullet point bread" becomes a bulleted list.
public static class ListFormatter
{
    private static readonly string[] NumberWords =
        ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    private static readonly string NumberPattern = @"(\d{1,2}|" + string.Join("|", NumberWords) + ")";

    // "number one, buy milk" anywhere, or "One, buy milk" opening a sentence. The
    // pause after the number makes it a list marker: "my number one priority" and
    // "one apple and two pears" are just words.
    private static readonly Regex Numbered = new(
        @"(?:\bnumber\s+" + NumberPattern + @"[,.:]\s+|(?:^|(?<=[.!?:])\s+)" + NumberPattern + @"[,.:]\s+)",
        RegexOptions.IgnoreCase);

    // Not after a word that makes it a noun ("the first bullet point is...").
    private static readonly Regex Bullet = new(
        @"\s*(?<!\b(?:the|a|an|this|that|each|every|first|second|third|last|next|one|another|my|your|our)\s)\bbullet(?:\s+point)?\b[,.:]?\s+",
        RegexOptions.IgnoreCase);

    public static string Apply(string text)
    {
        var numbered = Numbered.Matches(text);
        var values = numbered.Select(match =>
        {
            var token = (match.Groups[1].Success ? match.Groups[1] : match.Groups[2]).Value.ToLowerInvariant();
            return int.TryParse(token, out var n) ? n : Array.IndexOf(NumberWords, token) + 1;
        });
        // Only a run that counts 1, 2, 3... is a list.
        if (numbered.Count >= 2 && values.SequenceEqual(Enumerable.Range(1, numbered.Count)))
            return Build(text, numbered, index => $"{index + 1}. ");
        var bullets = Bullet.Matches(text);
        return bullets.Count >= 2 ? Build(text, bullets, _ => "- ") : text;
    }

    private static string Build(string text, MatchCollection markers, Func<int, string> prefix)
    {
        var lines = new List<string>();
        var intro = text[..markers[0].Index].Trim(' ', '\t');
        if (intro.Length > 0) lines.Add(char.IsPunctuation(intro[^1]) ? intro : intro + ":");
        for (var i = 0; i < markers.Count; i++)
        {
            var start = markers[i].Index + markers[i].Length;
            var end = i + 1 < markers.Count ? markers[i + 1].Index : text.Length;
            lines.Add(prefix(i) + Text.CapitalizedFirst(text[start..end].Trim(' ', ',', '.', ';')));
        }
        return string.Join("\n", lines);
    }
}

/// Spoken casing commands: "snake case user id" becomes "user_id".
public static class CodeCase
{
    private static readonly Regex Command = new(
        @"\b(snake|camel|pascal|kebab|constant)[ -]?case\b[,:]?\s+", RegexOptions.IgnoreCase);

    // Words that end the identifier: "snake case user id to 5" names user_id, not user_id_to_5.
    private static readonly HashSet<string> StopWords =
        ["to", "is", "equals", "and", "or", "in", "for", "with", "from", "of", "as", "then", "the", "a"];

    private static readonly Regex Token = new(@"[\p{L}\p{N}]+");
    private static readonly Regex AlreadyCased = new(@"\p{Ll}\p{Lu}");

    public static string Apply(string text)
    {
        // Right to left, so earlier matches stay valid as later ones are rewritten.
        foreach (var match in Command.Matches(text).Reverse())
        {
            var parts = new List<string>();
            var end = match.Index + match.Length;
            for (var token = Token.Match(text, end); token.Success && parts.Count < 4; token = token.NextMatch())
            {
                // Punctuation between words ends the identifier, and so does a stop
                // word: "use snake case for the column names" names nothing.
                if (!string.IsNullOrWhiteSpace(text[end..token.Index])) break;
                if (StopWords.Contains(token.Value.ToLowerInvariant())) break;
                parts.Add(token.Value);
                end = token.Index + token.Length;
            }
            if (parts.Count == 0) continue;

            string identifier;
            // Already cased by the recognizer ("camelcase getUsername"): keep it.
            if (parts.Count == 1 && AlreadyCased.IsMatch(parts[0]))
            {
                identifier = parts[0];
            }
            else
            {
                var lower = parts.Select(part => part.ToLowerInvariant()).ToList();
                static string Cap(string word) => char.ToUpperInvariant(word[0]) + word[1..];
                identifier = match.Groups[1].Value.ToLowerInvariant() switch
                {
                    "snake" => string.Join("_", lower),
                    "kebab" => string.Join("-", lower),
                    "constant" => string.Join("_", lower).ToUpperInvariant(),
                    "pascal" => string.Concat(lower.Select(Cap)),
                    _ => lower[0] + string.Concat(lower.Skip(1).Select(Cap)),
                };
            }
            text = text[..match.Index] + identifier + text[end..];
        }
        return text;
    }
}
