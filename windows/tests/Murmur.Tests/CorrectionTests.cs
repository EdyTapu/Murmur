using System.IO;

namespace Murmur.Tests;

// Ported from the Mac app's CorrectionLearnerTests, DictionaryLearnTests and CorrectionWatcherTests.

public class CorrectionLearnerTests
{
    private static readonly HashSet<string> Known =
    [
        "push", "it", "to", "their", "there", "the", "meeting", "tonight", "tomorrow", "row", "joe", "see", "you",
        "whisper", "flow", "and", "more",
    ];

    internal static bool IsKnown(string word) => Known.Contains(Text.Bare(word));

    private static List<Correction> Fixes(string inserted, string after, string? before = null) =>
        CorrectionLearner.Corrections(inserted, before ?? inserted, after, IsKnown);

    [Fact]
    public void LearnsARetypedName()
    {
        Assert.Equal(
            [new Correction("rowjoe.dev", "rojo.dev")],
            Fixes("Push it to rowjoe.dev.", after: "Push it to rojo.dev."));
    }

    [Fact]
    public void LearnsInsideALargerFieldAndSeveralFixesAtOnce()
    {
        Assert.Equal(
            [new Correction("row joe", "Rojo"), new Correction("whisper flow", "Wispr Flow")],
            Fixes(
                "row joe and whisper flow", before: "Notes: row joe and whisper flow\nmore",
                after: "Notes: Rojo and Wispr Flow\nmore, typed later"));
    }

    [Fact]
    public void IgnoresRewritesOrdinaryWordsAndUnrelatedEdits()
    {
        Assert.Empty(Fixes("See you tonight", after: "See you tomorrow"));
        Assert.Empty(Fixes("Push it to their", after: "Push it to there"));
        Assert.Empty(Fixes("the meeting", after: "Zoomcall"));
        // Fixing text that was never dictated teaches nothing.
        Assert.Empty(Fixes("See you tonight", before: "rowjoe.dev See you tonight", after: "rojo.dev See you tonight"));
        // Sending the message empties the field.
        Assert.Empty(Fixes("Push it to rowjoe.dev.", after: ""));
        Assert.Empty(Fixes("Push it to rowjoe.dev.", after: "Push it to rowjoe.dev. And more"));
    }

    [Fact]
    public void LearnedFixIsAppliedAndReplacesAnOlderOne()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "murmur-test-" + Guid.NewGuid())).FullName;
        var store = new DictionaryStore(dir);
        store.Learn("rowjoe.dev", "roejo.dev");
        store.Learn("rowjoe.dev", "rojo.dev");
        store.Learn("Row Joe.dev", "rojo.dev");
        Assert.Equal("Put it on rojo.dev now", DictionaryStore.Apply("Put it on rowjoe.dev now", store.Terms, []));
        Assert.Equal(["rowjoe.dev", "Row Joe.dev"], new DictionaryStore(dir).Terms[^1].Aliases);
    }

    [Fact]
    public void WindowsSpellCheckerTellsWordsFromNames()
    {
        if (!Spelling.Available) return;  // no English spell checker on this PC
        Assert.True(Spelling.IsKnownWord("there"));
        Assert.True(Spelling.IsKnownWord("Flow"));
        Assert.False(Spelling.IsKnownWord("Wispr"));
        Assert.False(Spelling.IsKnownWord("rojo.dev"));
    }
}

public class CorrectionWatcherTests
{
    /// Drives the real polling loop against a fake text field.
    private static (CorrectionWatcher Watcher, List<Correction> Learned) Watch(Func<string> field)
    {
        var watcher = new CorrectionWatcher();
        List<Correction> learned = [];
        watcher.Learned += fixes => { lock (learned) learned.AddRange(fixes); };
        watcher.Watch("Push it to rowjoe.dev.", field, CorrectionLearnerTests.IsKnown);
        return (watcher, learned);
    }

    [Fact]
    public async Task LearnsASettledFixWhenTheMessageIsSent()
    {
        var field = "Push it to rowjoe.dev.";
        var (watcher, learned) = Watch(() => Volatile.Read(ref field));
        await Task.Delay(100);  // the watcher has read the field as it was

        Volatile.Write(ref field, "Push it to rojo.dev.");
        await Task.Delay(1100);
        Volatile.Write(ref field, "");  // message sent
        await Task.Delay(500);
        lock (learned) Assert.Equal([new Correction("rowjoe.dev", "rojo.dev")], learned);
        watcher.Stop();
    }

    [Fact]
    public async Task NeverLearnsAHalfTypedWord()
    {
        var field = "Push it to rowjoe.dev.";
        var (watcher, learned) = Watch(() => Volatile.Read(ref field));
        await Task.Delay(100);

        // Still typing: each state lasts less than the settle time.
        foreach (var partial in new[] { "rowjoe.de", "rowjoe.d", "rojo.d" })
        {
            Volatile.Write(ref field, "Push it to " + partial);
            await Task.Delay(300);
        }
        Volatile.Write(ref field, "");
        await Task.Delay(500);
        lock (learned) Assert.Empty(learned);
        watcher.Stop();
    }
}
