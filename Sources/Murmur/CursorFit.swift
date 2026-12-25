import Foundation
import NaturalLanguage

/// Fits a dictation into the text already around the cursor: spacing, the
/// first word's capital and the final period. Pure functions, so testable.
enum CursorFit {
    struct Surroundings: Equatable {
        var before: String
        var after: String
    }

    /// `keep` holds spellings that must not be lowercased (dictionary terms, snippets, names on screen).
    static func fit(
        _ text: String, into around: Surroundings, keep: [String] = [], isKnownWord: (String) -> Bool
    ) -> String {
        guard !text.isEmpty else { return text }
        var text = text
        let continues = isMidSentence(around.before)

        if continues, !keep.contains(where: { !$0.isEmpty && text.hasPrefix($0) }) {
            let word = firstWord(of: text)
            if !alwaysCapitalized(word, isKnownWord: isKnownWord), !isTaggedName(word, startOf: text, after: around.before) {
                text = text.prefix(1).lowercased() + text.dropFirst()
            }
        }

        let restOfLine = around.after.prefix { !$0.isNewline }
        if let next = restOfLine.first(where: { !$0.isWhitespace }), hasPlainFinalPeriod(text) {
            let word = firstWord(of: restOfLine.drop { $0.isWhitespace })
            // "I", a name or a number is written the same inside a sentence, so
            // only an unfinished sentence before the cursor says it goes on.
            let neutral = next.isNumber || "-–—&(".contains(next)
                || (next.isUppercase && alwaysCapitalized(word, isKnownWord: isKnownWord))
            if ",.;:!?)]".contains(next) || next.isLowercase || (continues && neutral) { text.removeLast() }
        }

        if let last = around.before.last, let first = text.first, !last.isWhitespace, !first.isWhitespace,
            !",.;:!?)]}”’".contains(first), !"([{“‘/\\@#-—".contains(last), !endsWithOpeningQuote(around.before) {
            text = " " + text
        }
        if let next = around.after.first, let last = text.last, !last.isWhitespace {
            let quoted = "\"'".contains(next) && around.after.dropFirst().first?.isLetter == true
            if next.isLetter || next.isNumber || "([{“‘@#$&".contains(next) || quoted { text += " " }
        }
        return text
    }

    /// True when the line before the cursor is a sentence that has not ended.
    static func isMidSentence(_ before: String) -> Bool {
        var line = currentLine(before)
        // A bullet, a list number or a shell prompt is not the start of a sentence.
        guard line.contains(where: \.isLetter) else { return false }
        while line.last?.isWhitespace == true { line.removeLast() }
        // Look through closing quotes and brackets; an opening quote starts fresh.
        while let last = line.last, "\"'”’)]}*_`".contains(last) {
            line.removeLast()
            if line.last?.isWhitespace != false { return false }
        }
        guard let last = line.last else { return false }
        return last.isLetter || last.isNumber || ",;&/+-–—(".contains(last)
    }

    private static func currentLine(_ before: String) -> Substring {
        before.lastIndex(where: \.isNewline).map { before[before.index(after: $0)...] } ?? before[...]
    }

    private static func endsWithOpeningQuote(_ before: String) -> Bool {
        guard let last = before.last, "\"'`".contains(last) else { return false }
        guard let previous = before.dropLast().last else { return true }
        return previous.isWhitespace || "([{".contains(previous)
    }

    /// Ends in one period that closes the sentence, not "..." or "p.m.".
    private static func hasPlainFinalPeriod(_ text: String) -> Bool {
        guard text.last == ".", let word = text.split(whereSeparator: \.isWhitespace).last else { return false }
        return word.count > 1 && !word.dropLast().contains(".")
    }

    private static func firstWord(of text: some StringProtocol) -> String {
        String(text.prefix { $0.isLetter || $0.isNumber || $0 == "'" || $0 == "’" }).replacingOccurrences(of: "’", with: "'")
    }

    // shortcut: names the spell checker also accepts in lowercase, extend it (or the user's dictionary) when one is missed.
    private static let names: Set<String> = ["Claude", "Google", "English"]

    /// "I", acronyms and names: words that carry a capital anywhere in a sentence.
    private static func alwaysCapitalized(_ word: String, isKnownWord: (String) -> Bool) -> Bool {
        if word.isEmpty || word == "I" || word.hasPrefix("I'") { return true }
        if word.dropFirst().contains(where: { $0.isUppercase || $0.isNumber }) { return true }
        let base = word.hasSuffix("'s") ? String(word.dropLast(2)) : word
        return names.contains(base) || !isKnownWord(word.lowercased())
    }

    /// Names that are ordinary words too ("Grace"), judged from the sentence they land in.
    private static func isTaggedName(_ word: String, startOf text: String, after before: String) -> Bool {
        let lead = String(currentLine(before).suffix(300)) + (before.last?.isWhitespace == false ? " " : "")
        let sentence = lead + text
        let tagger = NLTagger(tagSchemes: [.nameType])
        tagger.string = sentence
        let start = sentence.index(sentence.startIndex, offsetBy: lead.count)
        let tag = tagger.tag(at: start, unit: .word, scheme: .nameType).0
        return tag == .personalName || tag == .placeName || tag == .organizationName
    }

    /// Put back the paragraph breaks Chromium leaves out of its text-marker
    /// strings, by walking the field's `value` past the same characters from
    /// both ends. `atLineStart` and `atLineEnd` say which side of a break the
    /// cursor is on. Nil when they disagree, so a guess never edits the dictation.
    static func align(
        before: String, after: String, value: String, atLineStart: Bool, atLineEnd: Bool
    ) -> Surroundings? {
        let characters = Array(value)
        guard let head = prefix(of: characters, spelling: before, pastBreaks: atLineStart),
            let tail = prefix(of: characters.reversed(), spelling: String(after.reversed()), pastBreaks: atLineEnd)
        else { return nil }
        return Surroundings(before: String(head), after: String(tail.reversed()))
    }

    /// The start of `value` that spells `text` when line breaks are ignored.
    private static func prefix(of value: [Character], spelling text: String, pastBreaks: Bool) -> ArraySlice<Character>? {
        var index = 0
        for character in text where !character.isNewline {
            while index < value.count, value[index].isNewline { index += 1 }
            guard index < value.count, value[index] == character else { return nil }
            index += 1
        }
        if pastBreaks { while index < value.count, value[index].isNewline { index += 1 } }
        return value[..<index]
    }
}
