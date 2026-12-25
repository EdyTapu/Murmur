import Foundation

/// Spoken fixes to the dictation that just landed: "change Tuesday to
/// Wednesday", "delete the word really", "delete that". Pure functions; any
/// other instruction goes to the on-device model.
enum VoiceEdit {
    private static let change = #"^(?:please\s+)?(?:change|replace|swap|switch)\s+"#
    private static let delete = #"^(?:please\s+)?(?:delete|remove|take\s+out)\s+"#

    /// The edited text, or nil when this is not a plain edit of words in `text`.
    static func apply(_ instruction: String, to text: String) -> String? {
        let command = instruction.trimmingCharacters(in: .whitespacesAndNewlines.union(CharacterSet(charactersIn: ".!?")))
        if let rest = strip(change, from: command) {
            // "change go to to went to": try every split, longest match first.
            let separators = matches(#"\s+(?:to|with|for|into)\s+"#, in: rest)
            for separator in separators.reversed() {
                let old = unquote(rest[..<separator.lowerBound]), new = unquote(rest[separator.upperBound...])
                if let edited = replace(old, with: new, in: text) { return edited }
            }
            return nil
        }
        if let rest = strip(delete, from: command) {
            if ["that", "it", "this", "everything", "all of it", "all of that"].contains(rest.lowercased()) { return "" }
            guard let edited = replace(unquote(rest[...]), with: "", in: text) else { return nil }
            return edited
                .replacingOccurrences(of: #"[ \t]{2,}"#, with: " ", options: .regularExpression)
                .replacingOccurrences(of: #"[ \t]+([,.!?;:])"#, with: "$1", options: .regularExpression)
                .trimmingCharacters(in: .whitespaces)
        }
        return nil
    }

    /// The last place `text` appears in `value`, however the field spells spaces
    /// and line breaks (web editors use no-break spaces and double breaks).
    static func locate(_ text: String, in value: String, before limit: Int = .max) -> NSRange? {
        let pattern = text.split(whereSeparator: \.isNewline)
            .map { line in
                line.split(separator: " ", omittingEmptySubsequences: false)
                    .map { NSRegularExpression.escapedPattern(for: String($0)) }.joined(separator: "[ \u{A0}]")
            }
            .joined(separator: #"\s*\n\s*"#)
        guard !pattern.isEmpty, let regex = try? NSRegularExpression(pattern: pattern) else { return nil }
        let found = regex.matches(in: value, range: NSRange(location: 0, length: value.utf16.count)).map(\.range)
        return found.last { $0.upperBound <= limit } ?? found.last
    }

    /// True for wording that only makes sense about text that already exists.
    static func needsText(_ instruction: String) -> Bool {
        strip(change, from: instruction) != nil || strip(delete, from: instruction) != nil
    }

    /// "Write a thank-you note" asks for new text; "write it more formally" does not.
    static func asksForNewText(_ instruction: String) -> Bool {
        instruction.range(
            of: #"^(?:please\s+)?(?:write|draft|compose|generate|create)\s+(?!(?:it|that|this)\b)"#,
            options: [.regularExpression, .caseInsensitive]) != nil
    }

    private static func replace(_ old: String, with new: String, in text: String) -> String? {
        guard !old.isEmpty else { return nil }
        let found = matches(#"(?<![\p{L}\p{N}])"# + NSRegularExpression.escapedPattern(for: old) + #"(?![\p{L}\p{N}])"#, in: text)
        guard !found.isEmpty else { return nil }
        var result = text
        for range in found.reversed() {
            // A word that opened a sentence keeps its capital.
            let opens = text[..<range.lowerBound].last { !$0.isWhitespace }.map { ".!?".contains($0) } ?? true
            let capital = opens && text[range].first?.isUppercase == true
            result.replaceSubrange(range, with: capital ? new.prefix(1).uppercased() + new.dropFirst() : new)
        }
        return result
    }

    private static func matches(_ pattern: String, in text: String) -> [Range<String.Index>] {
        guard let regex = try? NSRegularExpression(pattern: pattern, options: .caseInsensitive) else { return [] }
        return regex.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap { Range($0.range, in: text) }
    }

    private static func strip(_ pattern: String, from text: String) -> String? {
        text.range(of: pattern, options: [.regularExpression, .caseInsensitive]).map { String(text[$0.upperBound...]) }
    }

    /// Drop quotes the speech model adds, and a leading "the word".
    private static func unquote(_ text: Substring) -> String {
        text.replacingOccurrences(of: #"^the\s+words?\s+"#, with: "", options: [.regularExpression, .caseInsensitive])
            .trimmingCharacters(in: CharacterSet(charactersIn: " \"“”,"))
    }
}
