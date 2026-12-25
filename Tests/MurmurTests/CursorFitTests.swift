import Testing

@testable import Murmur

@Suite struct CursorFitTests {
    /// `|` marks the cursor in the field; returns the field after dictating `said`.
    private func fit(_ said: String, _ field: String, keep: [String] = []) -> String {
        let parts = field.split(separator: "|", omittingEmptySubsequences: false).map(String.init)
        let known: (String) -> Bool = { !["edy", "london", "monday", "optml"].contains($0) }
        let text = CursorFit.fit(said, into: .init(before: parts[0], after: parts[1]), keep: keep, isKnownWord: known)
        return parts[0] + text + parts[1]
    }

    @Test func fitsInTheMiddleOfASentence() {
        #expect(fit("To the store.", "I went | yesterday.") == "I went to the store yesterday.")
        #expect(fit("To the store.", "I went| yesterday.") == "I went to the store yesterday.")
        #expect(fit("To the store.", "I went |yesterday.") == "I went to the store yesterday.")
        #expect(fit("With my brother.", "I went |, then left.") == "I went with my brother, then left.")
        #expect(fit("The docs.", "Read this (|) first") == "Read this (the docs) first")
        #expect(fit("Really?", "It is |, I think") == "It is really?, I think")
    }

    @Test func finishesOrStartsASentence() {
        #expect(fit("Because it rained.", "I stayed home |") == "I stayed home because it rained.")
        #expect(fit("Then we left.", "It rained.|") == "It rained. Then we left.")
        #expect(fit("We left.", "It rained. |Then we slept.") == "It rained. We left. Then we slept.")
        #expect(fit("When it rains.", "|i stay home") == "When it rains i stay home")
        #expect(fit("Hello there.", "|") == "Hello there.")
    }

    @Test func aNewLineStartsFresh() {
        #expect(fit("Thanks for coming.", "Hi Mark,\n|") == "Hi Mark,\nThanks for coming.")
        #expect(fit("Buy milk.", "- |\nthe next line") == "- Buy milk.\nthe next line")
        #expect(fit("Buy milk.", "1. |") == "1. Buy milk.")
        #expect(fit("List the files.", "❯ |") == "❯ List the files.")
    }

    @Test func keepsNamesAndTheWordI() {
        #expect(fit("I'm late.", "He said |") == "He said I'm late.")
        #expect(fit("Edy is here.", "I think |") == "I think Edy is here.")
        #expect(fit("NASA called.", "I heard |") == "I heard NASA called.")
        #expect(fit("Claude's answer.", "I liked |") == "I liked Claude's answer.")
        #expect(fit("Lift Buddy card.", "Fix the |", keep: ["Lift Buddy"]) == "Fix the Lift Buddy card.")
        // The rest of the sentence starting with a name or "I" does not make it a new one.
        #expect(fit("The city of.", "I went to | London") == "I went to the city of London")
        #expect(fit("Maybe.", "I think | I should") == "I think maybe I should")
        #expect(fit("It rained.", "|I stayed home") == "It rained. I stayed home")
    }

    @Test func leavesOtherPunctuationAlone() {
        #expect(fit("Around 5 p.m.", "Meet me | tomorrow") == "Meet me around 5 p.m. tomorrow")
        #expect(fit("Hello.", "He said \"|\"") == "He said \"Hello.\"")
        #expect(fit("One.\n", "I have | here") == "I have one.\n here")
    }

    /// What Electron reports for two paragraphs: markers without the break.
    @Test func restoresParagraphBreaksChromiumDrops() {
        let value = "Hi Mark\nhow are you\n"
        func at(_ before: String, _ after: String, start: Bool, end: Bool) -> CursorFit.Surroundings? {
            CursorFit.align(before: before, after: after, value: value, atLineStart: start, atLineEnd: end)
        }
        #expect(at("Hi Mark", "how are you\n", start: false, end: true) == .init(before: "Hi Mark", after: "\nhow are you\n"))
        #expect(at("Hi Mark", "how are you\n", start: true, end: false) == .init(before: "Hi Mark\n", after: "how are you\n"))
        #expect(at("Hi Markhow ", "are you\n", start: false, end: false) == .init(before: "Hi Mark\nhow ", after: "are you\n"))
        #expect(at("Something else", "", start: false, end: false) == nil)
    }
}
