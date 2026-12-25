import AppKit
import ApplicationServices
import Carbon
import Foundation
import os

struct TargetContext: Sendable {
    var appName: String?
    var appBundleID: String?
    var appPID: pid_t?
    var secureInputActive: Bool
    var category: AppCategory { AppCategory.categorize(bundleID: appBundleID) }
}

enum InsertionMethod: String, Sendable {
    case ax
    case paste
    case appleScript
    case none
}

struct InsertionOutcome: Sendable {
    var success: Bool
    var method: InsertionMethod
    var reason: String?

    var historyLabel: String {
        success ? method.rawValue : "history-only:\(reason ?? "failed")"
    }
}

/// Inserts text into the focused field of the frontmost app using a
/// three-tier fallback: direct Accessibility insertion, clipboard+Cmd+V
/// (with pasteboard snapshot/restore), then AppleScript keystroke.
@MainActor
final class InsertionEngine {
    private let log = Logger(subsystem: "com.alessio.murmur", category: "insert")

    /// Marker type so clipboard managers ignore our transient pasteboard write.
    private static let concealedType = NSPasteboard.PasteboardType("org.nspasteboard.ConcealedType")

    // MARK: - Context capture

    func captureContext() -> TargetContext {
        let app = NSWorkspace.shared.frontmostApplication
        return TargetContext(
            appName: app?.localizedName,
            appBundleID: app?.bundleIdentifier,
            appPID: app?.processIdentifier,
            secureInputActive: IsSecureEventInputEnabled()
        )
    }

    // MARK: - Selection

    /// The text selected in the frontmost app, or nil when nothing is.
    func selectedText() async -> String? {
        if let element = focusedElement() {
            var ref: CFTypeRef?
            if AXUIElementCopyAttributeValue(element, kAXSelectedTextAttribute as CFString, &ref) == .success,
                let text = ref as? String {
                // The app answered: an empty answer means nothing is selected.
                // (Copying then would grab the whole line in some editors.)
                return text.isEmpty ? nil : text
            }
        }
        // Apps that hide their selection from Accessibility: copy it instead,
        // leaving the clipboard as it was.
        guard !IsSecureEventInputEnabled() else { return nil }
        let pasteboard = NSPasteboard.general
        let saved = snapshotPasteboard(pasteboard)
        let before = pasteboard.changeCount
        guard postCommandKey(8) else { return nil }
        try? await Task.sleep(for: .milliseconds(150))
        let copied = pasteboard.changeCount != before ? pasteboard.string(forType: .string) : nil
        restorePasteboard(pasteboard, items: saved)
        return copied
    }

    // MARK: - Insertion

    func insert(_ text: String, context: TargetContext) async -> InsertionOutcome {
        guard !text.isEmpty else {
            return InsertionOutcome(success: false, method: .none, reason: "empty")
        }
        if IsSecureEventInputEnabled() {
            return InsertionOutcome(success: false, method: .none, reason: "secure-input")
        }
        guard AXIsProcessTrusted() else {
            return InsertionOutcome(success: false, method: .none, reason: "no-accessibility")
        }

        if Prefs.preferAXInsertion, insertViaAX(text) {
            return InsertionOutcome(success: true, method: .ax)
        }
        if await insertViaPaste(text) {
            return InsertionOutcome(success: true, method: .paste)
        }
        if await insertViaAppleScript(text) {
            return InsertionOutcome(success: true, method: .appleScript)
        }
        return InsertionOutcome(success: false, method: .none, reason: "all-tiers-failed")
    }

    // MARK: Tier 1 - direct AX insertion

    /// Insert by setting kAXSelectedText on the focused element.
    /// Only attempted when the field's value is readable, so success can be
    /// VERIFIED by re-reading - otherwise a silent AX failure followed by a
    /// paste would double-insert.
    private func insertViaAX(_ text: String) -> Bool {
        guard let element = focusedElement() else { return false }

        // Never type into ourselves.
        var pid: pid_t = 0
        AXUIElementGetPid(element, &pid)
        if pid == ProcessInfo.processInfo.processIdentifier { return false }

        // Selected-text insertion must be settable.
        var settable = DarwinBoolean(false)
        AXUIElementIsAttributeSettable(element, kAXSelectedTextAttribute as CFString, &settable)
        guard settable.boolValue else { return false }

        // Value must be readable BEFORE, so we can verify AFTER.
        guard let before = stringValue(of: element) else { return false }
        // Skip huge documents; verification would be unreliable/expensive.
        guard before.utf16.count < 200_000 else { return false }

        let setErr = AXUIElementSetAttributeValue(
            element, kAXSelectedTextAttribute as CFString, text as CFTypeRef)
        guard setErr == .success else { return false }

        guard let after = stringValue(of: element), after != before, after.contains(text) else {
            log.info("AX insertion unverified; falling back to paste")
            return false
        }
        return true
    }

    func focusedElement() -> AXUIElement? {
        var focusedRef: CFTypeRef?
        let focusErr = AXUIElementCopyAttributeValue(
            AXUIElementCreateSystemWide(), kAXFocusedUIElementAttribute as CFString, &focusedRef)
        guard focusErr == .success, let focusedRef,
            CFGetTypeID(focusedRef) == AXUIElementGetTypeID()
        else { return nil }
        return (focusedRef as! AXUIElement)
    }

    func stringValue(of element: AXUIElement) -> String? {
        var valueRef: CFTypeRef?
        let err = AXUIElementCopyAttributeValue(element, kAXValueAttribute as CFString, &valueRef)
        guard err == .success else { return nil }
        return valueRef as? String
    }

    // MARK: - Text around the cursor

    /// The focused element of one app. Unlike `focusedElement()` it gives up
    /// quickly on a hung app, and it switches on Accessibility in Electron
    /// apps, which hide their text fields until something asks.
    func focusedField(pid: pid_t) -> AXUIElement? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.2)
        if (attribute(app, "AXManualAccessibility") as? Bool) == false {
            AXUIElementSetAttributeValue(app, "AXManualAccessibility" as CFString, kCFBooleanTrue)
        }
        guard let focused = attribute(app, kAXFocusedUIElementAttribute),
            CFGetTypeID(focused) == AXUIElementGetTypeID()
        else { return nil }
        let element = focused as! AXUIElement
        AXUIElementSetMessagingTimeout(element, 0.2)
        return element
    }

    /// The text on both sides of the cursor (or selection) in `field`, or nil
    /// when the app does not say reliably.
    func surroundings(of field: AXUIElement) -> CursorFit.Surroundings? {
        guard let value = stringValue(of: field), value.utf16.count < 200_000 else { return nil }
        // An empty field may report its placeholder as its value.
        if !value.isEmpty, value == attribute(field, kAXPlaceholderValueAttribute) as? String { return nil }
        if let selection = markerRange(attribute(field, "AXSelectedTextMarkerRange")) {
            return webSurroundings(of: field, value: value, selection: selection)
        }

        guard let ref = attribute(field, kAXSelectedTextRangeAttribute), CFGetTypeID(ref) == AXValueGetTypeID()
        else { return nil }
        var range = CFRange()
        let text = value as NSString
        guard AXValueGetValue(ref as! AXValue, .cfRange, &range),
            range.location >= 0, range.length >= 0, range.location + range.length <= text.length
        else { return nil }
        return .init(
            before: text.substring(to: range.location), after: text.substring(from: range.location + range.length))
    }

    /// Select `text` in `field`, the occurrence closest before the cursor.
    /// True only when the app confirms exactly that text is selected; the
    /// selection is put back otherwise, so nothing else can be overwritten.
    func select(_ text: String, in field: AXUIElement) async -> Bool {
        let cursor = surroundings(of: field)?.before.utf16.count
        guard let value = stringValue(of: field), value.utf16.count < 200_000,
            let found = VoiceEdit.locate(text, in: value, before: cursor ?? .max)
        else { return false }
        func flat(_ s: String) -> String { s.filter { !$0.isNewline }.replacingOccurrences(of: "\u{A0}", with: " ") }

        let original = attribute(field, kAXSelectedTextRangeAttribute)
        var current = CFRange()
        if let original, CFGetTypeID(original) == AXValueGetTypeID() {
            AXValueGetValue(original as! AXValue, .cfRange, &current)
        }
        // Chromium counts positions without the paragraph breaks its value
        // contains; the cursor's own position tells which way this field counts.
        let withBreaks = CFRange(location: found.location, length: found.length)
        let withoutBreaks = CFRange(
            location: flat((value as NSString).substring(to: found.location)).utf16.count, length: flat(text).utf16.count)
        let skipsBreaks = cursor.map { $0 != current.location } ?? false
        for var range in skipsBreaks ? [withoutBreaks, withBreaks] : [withBreaks, withoutBreaks] {
            guard let target = AXValueCreate(.cfRange, &range),
                AXUIElementSetAttributeValue(field, kAXSelectedTextRangeAttribute as CFString, target) == .success
            else { continue }
            // Web apps apply it a moment later, more so on a busy Mac.
            for _ in 0..<20 {
                if let selected = attribute(field, kAXSelectedTextAttribute) as? String, flat(selected) == flat(text) {
                    return true
                }
                try? await Task.sleep(for: .milliseconds(50))
            }
        }
        if let original { AXUIElementSetAttributeValue(field, kAXSelectedTextRangeAttribute as CFString, original) }
        return false
    }

    /// Delete the current selection.
    func deleteSelection() -> Bool { postKey(51) }

    /// Web text (Safari, Chromium, Electron) through text markers. Chromium's
    /// plain selection range skips paragraph breaks that its value contains,
    /// so in a chat composer it points at the wrong character.
    private func webSurroundings(
        of field: AXUIElement, value: String, selection: AXTextMarkerRange
    ) -> CursorFit.Surroundings? {
        func string(_ from: AXTextMarker, _ to: AXTextMarker) -> String? {
            attribute(field, "AXStringForTextMarkerRange", AXTextMarkerRangeCreate(nil, from, to)) as? String
        }
        func line(_ marker: AXTextMarker) -> AXTextMarkerRange? {
            markerRange(attribute(field, "AXLineTextMarkerRangeForTextMarker", marker))
        }
        let start = AXTextMarkerRangeCopyStartMarker(selection), end = AXTextMarkerRangeCopyEndMarker(selection)
        guard let all = markerRange(attribute(field, "AXTextMarkerRangeForUIElement", field)),
            let before = string(AXTextMarkerRangeCopyStartMarker(all), start),
            let after = string(end, AXTextMarkerRangeCopyEndMarker(all)),
            let firstLine = line(start), let lastLine = line(end),
            let lineBefore = string(AXTextMarkerRangeCopyStartMarker(firstLine), start),
            let lineAfter = string(end, AXTextMarkerRangeCopyEndMarker(lastLine))
        else { return nil }
        return CursorFit.align(
            before: before, after: after, value: value,
            atLineStart: lineBefore.allSatisfy(\.isNewline), atLineEnd: lineAfter.allSatisfy(\.isNewline))
    }

    private func markerRange(_ ref: CFTypeRef?) -> AXTextMarkerRange? {
        guard let ref, CFGetTypeID(ref) == AXTextMarkerRangeGetTypeID() else { return nil }
        return (ref as! AXTextMarkerRange)
    }

    private func attribute(_ element: AXUIElement, _ name: String, _ parameter: CFTypeRef? = nil) -> CFTypeRef? {
        var ref: CFTypeRef?
        let error = parameter.map { AXUIElementCopyParameterizedAttributeValue(element, name as CFString, $0, &ref) }
            ?? AXUIElementCopyAttributeValue(element, name as CFString, &ref)
        return error == .success ? ref : nil
    }

    // MARK: Tier 2 - clipboard + Cmd+V

    private func insertViaPaste(_ text: String) async -> Bool {
        let pasteboard = NSPasteboard.general
        let saved = snapshotPasteboard(pasteboard)

        pasteboard.clearContents()
        pasteboard.setString(text, forType: .string)
        pasteboard.setString("", forType: Self.concealedType)

        guard postCommandKey(9) else {
            restorePasteboard(pasteboard, items: saved)
            return false
        }

        // Give the target app time to consume the paste before restoring.
        let delay = Prefs.clipboardRestoreDelay
        try? await Task.sleep(for: .milliseconds(Int(delay * 1000)))
        restorePasteboard(pasteboard, items: saved)
        return true
    }

    private func snapshotPasteboard(_ pasteboard: NSPasteboard) -> [[NSPasteboard.PasteboardType: Data]] {
        (pasteboard.pasteboardItems ?? []).map { item in
            var record: [NSPasteboard.PasteboardType: Data] = [:]
            for type in item.types {
                if let data = item.data(forType: type) {
                    record[type] = data
                }
            }
            return record
        }
    }

    private func restorePasteboard(
        _ pasteboard: NSPasteboard, items: [[NSPasteboard.PasteboardType: Data]]
    ) {
        pasteboard.clearContents()
        guard !items.isEmpty else { return }
        let restored = items.map { record -> NSPasteboardItem in
            let item = NSPasteboardItem()
            for (type, data) in record {
                item.setData(data, forType: type)
            }
            return item
        }
        pasteboard.writeObjects(restored)
    }

    /// Press ⌘ + the key with this virtual key code (9 = V, 8 = C).
    private func postCommandKey(_ key: CGKeyCode) -> Bool { postKey(key, flags: .maskCommand) }

    private func postKey(_ key: CGKeyCode, flags: CGEventFlags = []) -> Bool {
        guard let source = CGEventSource(stateID: .combinedSessionState) else { return false }
        guard
            let keyDown = CGEvent(keyboardEventSource: source, virtualKey: key, keyDown: true),
            let keyUp = CGEvent(keyboardEventSource: source, virtualKey: key, keyDown: false)
        else { return false }
        keyDown.flags = flags
        keyUp.flags = flags
        keyDown.post(tap: .cghidEventTap)
        keyUp.post(tap: .cghidEventTap)
        return true
    }

    // MARK: Tier 3 - AppleScript keystroke

    private func insertViaAppleScript(_ text: String) async -> Bool {
        // Types the text directly (no clipboard) via System Events.
        let escaped = text
            .replacingOccurrences(of: "\\", with: "\\\\")
            .replacingOccurrences(of: "\"", with: "\\\"")
        let script = "tell application \"System Events\" to keystroke \"\(escaped)\""
        guard let appleScript = NSAppleScript(source: script) else { return false }
        var error: NSDictionary?
        appleScript.executeAndReturnError(&error)
        if let error {
            log.warning("AppleScript insertion failed: \(error, privacy: .public)")
            return false
        }
        return true
    }
}
