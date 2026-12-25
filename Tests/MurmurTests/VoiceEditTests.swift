import Foundation
import Testing

@testable import Murmur

@Suite struct VoiceEditTests {
    private let text = "Let's meet on Tuesday. Tuesday works, and I really want to go to lunch."

    @Test func changesWords() {
        #expect(VoiceEdit.apply("Change Tuesday to Wednesday.", to: text)
            == "Let's meet on Wednesday. Wednesday works, and I really want to go to lunch.")
        #expect(VoiceEdit.apply("replace \"lunch\" with dinner", to: text)?.hasSuffix("go to dinner.") == true)
        // The old and new wording may contain "to" themselves.
        #expect(VoiceEdit.apply("Change go to lunch to go to dinner.", to: text)?.hasSuffix("want to go to dinner.") == true)
        #expect(VoiceEdit.apply("change meet to talk", to: "Meet me. We meet at 5.") == "Talk me. We talk at 5.")
        #expect(VoiceEdit.apply("change art to music", to: "I will start.") == nil)
    }

    @Test func deletesWords() {
        #expect(VoiceEdit.apply("Delete the word really.", to: text)?.contains("and I want to go") == true)
        #expect(VoiceEdit.apply("remove works", to: text)?.contains("Tuesday, and") == true)
        #expect(VoiceEdit.apply("Delete that.", to: text) == "")
    }

    @Test func leavesTheRestToTheModel() {
        #expect(VoiceEdit.apply("Make it more formal.", to: text) == nil)
        #expect(VoiceEdit.apply("Change Friday to Monday.", to: text) == nil)
        #expect(VoiceEdit.needsText("Change Friday to Monday."))
        #expect(!VoiceEdit.needsText("Make it shorter."))
        #expect(VoiceEdit.asksForNewText("Write a thank-you note"))
        #expect(!VoiceEdit.asksForNewText("Write it more formally"))
    }

    @Test func locatesTheDictationInAField() {
        let value = "Hi. See\u{A0}you.\n\nHi. See you. Bye"
        #expect(VoiceEdit.locate("Hi. See you.", in: value) == NSRange(location: 14, length: 12))
        #expect(VoiceEdit.locate("Hi. See you.", in: value, before: 13) == NSRange(location: 0, length: 12))
        #expect(VoiceEdit.locate("See you.\nHi.", in: value) == NSRange(location: 4, length: 13))
        #expect(VoiceEdit.locate("Hello", in: value) == nil)
    }

    @Test func whisperBoostRaisesQuietAudioOnly() {
        let wave = (0..<16_000).map { sinf(Float($0) * 0.1) }
        let rms = { (s: [Float]) in (s.reduce(0) { $0 + $1 * $1 } / Float(s.count)).squareRoot() }
        #expect(abs(rms(Transcriber.boosted(wave.map { $0 * 0.002 })) - 0.08) < 0.01)
        #expect(rms(Transcriber.boosted(wave.map { $0 * 0.5 })) < 0.36)
        #expect(Transcriber.boosted([Float](repeating: 0, count: 10)) == [Float](repeating: 0, count: 10))
    }
}
