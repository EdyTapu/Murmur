using System.IO;

namespace Murmur.Tests;

// Ported from the Mac app's CleanupTests.swift and FormattingTests.swift.
// Inputs are real Parakeet transcripts of the spoken phrases.

public class RulesCleanerTests
{
    [Fact]
    public void RemovesFillers()
    {
        var output = RulesCleaner.Clean("Um, let's meet at, uh, 3pm.");
        Assert.Contains(output.Text, new[] { "Let's meet at, 3pm.", "Let's meet at 3pm." });
        Assert.False(output.Cancelled);
    }

    [Fact]
    public void KeepsFillersWhenDisabled() =>
        Assert.Contains("um", RulesCleaner.Clean("Um, hello there.", removeFillers: false).Text.ToLowerInvariant());

    [Fact]
    public void DoesNotEatWordsContainingFillerLetters()
    {
        var text = RulesCleaner.Clean("The umbrella and the hummingbird hummed.").Text;
        Assert.Contains("umbrella", text);
        Assert.Contains("hummingbird", text);
    }

    [Fact]
    public void ScratchThatCancels()
    {
        Assert.True(RulesCleaner.Clean("Scratch that.").Cancelled);
        Assert.True(RulesCleaner.Clean("send the report tomorrow scratch that").Cancelled);
        Assert.False(RulesCleaner.Clean("Don't scratch that itch again please folks.").Cancelled);
    }

    [Fact]
    public void TrailingNewLineCommand()
    {
        var line = RulesCleaner.Clean("Here is the first item new line");
        Assert.Equal("Here is the first item", line.Text);
        Assert.Equal(1, line.TrailingNewlines);
        Assert.Equal(2, RulesCleaner.Clean("Done with this thought. New paragraph").TrailingNewlines);
    }

    [Fact]
    public void CapitalizesFirstLetter() => Assert.Equal("Hello world.", RulesCleaner.Clean("hello world.").Text);

    [Fact]
    public void EmptyInput()
    {
        var output = RulesCleaner.Clean("   ");
        Assert.Equal("", output.Text);
        Assert.False(output.Cancelled);
    }

    [Fact]
    public void RepairsPunctuationGaps() =>
        Assert.Equal("Hello, world.", RulesCleaner.RepairWhitespace("hello , world  ."));

    [Fact]
    public void FullPassOnRealTranscripts()
    {
        var list = RulesCleaner.Clean("Um, I need three things. One, buy milk. Two, call mom. Three, email Sam.");
        Assert.Equal("I need three things.\n1. Buy milk\n2. Call mom\n3. Email Sam", list.Text);
        var fix = RulesCleaner.Clean("Send the report tomorrow. Scratch that. Send it on Friday");
        Assert.Equal("Send it on Friday", fix.Text);
        Assert.False(fix.Cancelled);
    }
}

public class BacktrackTests
{
    [Theory]
    [InlineData("Let's meet at 2, actually 3 on Friday.", "Let's meet at 3 on Friday.")]
    [InlineData("Send it to John? No, wait, send it to Jane", "Send it to Jane")]
    [InlineData("I'll bring the red one, or rather the blue one.", "I'll bring the blue one.")]
    [InlineData("Let's meet Tuesday, no wait, Wednesday", "Let's meet Wednesday")]
    [InlineData("Hi Sam. Send the report tomorrow. Scratch that. Send it on Friday", "Hi Sam. Send it on Friday")]
    public void KeepsOnlyTheCorrection(string spoken, string expected) =>
        Assert.Equal(expected, Backtrack.Apply(spoken));

    [Theory]
    [InlineData("That's actually a good idea.")]
    [InlineData("No wait")]
    [InlineData("I actually have 3 dogs and 2 cats.")]
    [InlineData("That's not what I meant. Let's try again.")]
    [InlineData("Sorry, I meant to call you yesterday.")]
    [InlineData("But actually no one came to the party.")]
    [InlineData("Is there no wait time at the restaurant?")]
    [InlineData("That was a good one. Actually, one more thing.")]
    [InlineData("Don't scratch that itch again please folks.")]
    public void LeavesOrdinarySpeechAlone(string text) => Assert.Equal(text, Backtrack.Apply(text));
}

public class SpokenPunctuationTests
{
    [Theory]
    [InlineData("Hello comma? How are you question mark? I am fine.", "Hello, How are you? I am fine.")]
    [InlineData(
        "He said open quote hello there close quote and left exclamation point.",
        "He said \u201Chello there\u201D and left!")]
    [InlineData("Open parenthesis, maybe close parenthesis semicolon done.", "(maybe); done.")]
    public void ReplacesSpokenMarks(string spoken, string expected) =>
        Assert.Equal(expected, SpokenPunctuation.Apply(spoken));

    [Theory]
    [InlineData("The Victorian period was long and the colon is an organ.")]
    [InlineData("It was a difficult period.")]
    [InlineData("The car came to a full stop.")]
    public void LeavesTheWordsAloneInProse(string prose) => Assert.Equal(prose, SpokenPunctuation.Apply(prose));
}

public class ListFormatterTests
{
    [Theory]
    [InlineData(
        "I need three things. One, buy milk. Two, call mom. Three, email Sam.",
        "I need three things.\n1. Buy milk\n2. Call mom\n3. Email Sam")]
    [InlineData(
        "My to-do list is number one, buy milk number two, call mom number three, email Sam.",
        "My to-do list is:\n1. Buy milk\n2. Call mom\n3. Email Sam")]
    [InlineData(
        "Shopping list bullet point apples bullet point bananas bullet point bread",
        "Shopping list:\n- Apples\n- Bananas\n- Bread")]
    public void FormatsLists(string spoken, string expected) => Assert.Equal(expected, ListFormatter.Apply(spoken));

    [Theory]
    [InlineData("I have one apple and two pears.")]
    [InlineData("One, I never said that.")]
    [InlineData("Chapter two, verse one.")]
    [InlineData("My number one priority is shipping and my number two priority is hiring.")]
    [InlineData("The first bullet point is short and the second bullet point is long.")]
    public void NumbersInProseAreNotLists(string text) => Assert.Equal(text, ListFormatter.Apply(text));
}

public class CodeCaseTests
{
    [Theory]
    [InlineData("Set Snake Case User ID to 5.", "Set user_id to 5.")]
    [InlineData("call camel case get user name, then stop", "call getUserName, then stop")]
    [InlineData("The function is called camelcase getUsername", "The function is called getUsername")]
    [InlineData("constant case max retries", "MAX_RETRIES")]
    [InlineData("a suitcase for the trip", "a suitcase for the trip")]
    [InlineData("Please use snake case for the column names.", "Please use snake case for the column names.")]
    [InlineData("We should use camel case for variables.", "We should use camel case for variables.")]
    public void CasingCommands(string spoken, string expected) => Assert.Equal(expected, CodeCase.Apply(spoken));
}

public class DictionaryTests
{
    [Fact]
    public void ReplacesAliases()
    {
        DictionaryTerm[] terms =
        [
            new() { Canonical = "Rojo", Aliases = ["row joe", "roho"] },
            new() { Canonical = "Luau", Aliases = ["loo out"] },
        ];
        Assert.Equal(
            "I synced Rojo and wrote some Luau code.",
            DictionaryStore.Apply("I synced row joe and wrote some loo out code.", terms, []));
    }

    [Fact]
    public void AliasMatchIsWholeWord()
    {
        DictionaryTerm[] terms = [new() { Canonical = "Git", Aliases = ["get"] }];
        Assert.Equal("Together we Git things done.", DictionaryStore.Apply("Together we get things done.", terms, []));
    }

    [Fact]
    public void ACanonicalIsInsertedLiterally()
    {
        DictionaryTerm[] terms = [new() { Canonical = "$1 Store", Aliases = ["dollar store"] }];
        Assert.Equal("the $1 Store", DictionaryStore.Apply("the dollar store", terms, []));
    }

    [Fact]
    public void SnippetTriggersOnWholeUtterance()
    {
        Snippet[] snippets = [new() { Trigger = "insert my email", Expansion = "me@example.com" }];
        Assert.Equal("me@example.com", DictionaryStore.Apply("Insert my email.", [], snippets));
        Assert.NotEqual("me@example.com", DictionaryStore.Apply("Please insert my email into the doc.", [], snippets));
    }
}

public class StoreTests
{
    private static string TempDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "murmur-test-" + Guid.NewGuid())).FullName;

    [Fact]
    public void HistoryRoundTripsAndCounts()
    {
        var dir = TempDir();
        var store = new HistoryStore(dir);
        store.Add(new HistoryEntry { RawText = "raw", FinalText = "one two three", Duration = 6 }, HistoryRetention.Forever);
        store.Add(new HistoryEntry { FinalText = "four five", Date = DateTime.Now.AddDays(-1), Duration = 6 }, HistoryRetention.Forever);
        store.Add(new HistoryEntry { FinalText = "never stored" }, HistoryRetention.Never);

        var reloaded = new HistoryStore(dir);
        Assert.Equal(2, reloaded.Entries.Count);
        Assert.Equal("one two three", reloaded.Entries[1].FinalText);
        Assert.Equal(5, reloaded.WordsSince(DateTime.Today.AddDays(-6)));
        Assert.Equal(25, reloaded.WordsPerMinute);  // 5 words in 12 s
        Assert.Equal(2, reloaded.DayStreak());
    }

    [Fact]
    public void AMacDictionaryLoadsAndKeepsWhatWindowsDoesNotUse()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, "dictionary.json");
        File.WriteAllText(file,
            """{"transforms":[{"name":"Polish","id":"11111111-2222-3333-4444-555555555555","prompt":"Fix it."}],"snippets":[],"terms":[{"aliases":["loo out"],"canonical":"Luau","id":"AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"}]}""");

        var store = new DictionaryStore(dir);
        Assert.Equal("Luau", store.Terms.Single().Canonical);
        store.Terms.Add(new DictionaryTerm { Canonical = "Rojo", Aliases = ["row joe"] });
        store.Save();

        Assert.Contains("\"Polish\"", File.ReadAllText(file));
        Assert.Equal(2, new DictionaryStore(dir).Terms.Count);
    }

    [Fact]
    public void ADamagedFileIsSetAsideNotOverwritten()
    {
        var dir = TempDir();
        var file = Path.Combine(dir, "dictionary.json");
        File.WriteAllText(file, "half-synced {");

        var store = new DictionaryStore(dir);
        store.Terms.Add(new DictionaryTerm { Canonical = "Rojo" });
        store.Save();

        Assert.Equal("half-synced {", File.ReadAllText(file + ".unreadable"));
    }
}
