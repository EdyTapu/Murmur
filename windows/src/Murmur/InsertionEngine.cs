using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace Murmur;

/// The app a dictation is going to.
public sealed record TargetContext(string? AppName, string ProcessName);

/// <param name="Label">"paste", "typed", or "history-only:reason" for the history.</param>
public readonly record struct InsertOutcome(bool Success, string Label);

/// Puts text into whatever has keyboard focus: paste, or type it if the
/// clipboard is unavailable. Refuses password fields.
public static class InsertionEngine
{
    public static TargetContext CaptureContext()
    {
        try
        {
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out var processId);
            using var process = Process.GetProcessById((int)processId);
            string? description = null;
            // The main module of an elevated or protected process cannot be read.
            try { description = process.MainModule?.FileVersionInfo.FileDescription; }
            catch (System.ComponentModel.Win32Exception) { }
            // Some apps describe themselves by file name ("Notepad.exe").
            if (description?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true) description = description[..^4];
            return new TargetContext(
                string.IsNullOrWhiteSpace(description) ? process.ProcessName : description, process.ProcessName);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return new TargetContext(null, "");  // no foreground window, or it just closed
        }
    }

    public static async Task<InsertOutcome> InsertAsync(string text, TargetContext context)
    {
        if (await FocusIsPasswordFieldAsync()) return new(false, "history-only:secure-field");

        IDataObject? previous;
        try
        {
            previous = Snapshot();
            SetClipboard(text, concealed: true);
        }
        catch (ExternalException error)
        {
            // Another app is holding the clipboard open. Typing needs no clipboard.
            Log.Info("Clipboard unavailable, typing instead: " + error.Message);
            return Type(text) ? new(true, "typed") : new(false, "history-only:blocked");
        }

        if (!Native.Send(PasteKeys(context.ProcessName)))
            return new(false, "history-only:blocked");

        // Give the app time to read the clipboard before the old contents return.
        await Task.Delay(350);
        try
        {
            // Only if it is still ours: the user may have copied something meanwhile.
            if (Clipboard.ContainsText() && Clipboard.GetText() == text)
            {
                if (previous != null) Clipboard.SetDataObject(previous, true);
                else Clipboard.Clear();
            }
        }
        catch (ExternalException error)
        {
            Log.Info("Could not restore the clipboard: " + error.Message);
        }
        return new(true, "paste");
    }

    /// Leave text on the clipboard, for when it could not be inserted.
    public static void CopyToClipboard(string text)
    {
        try { SetClipboard(text, concealed: false); }
        catch (ExternalException error) { Log.Info("Could not copy to the clipboard: " + error.Message); }
    }

    // Ctrl+V pastes almost everywhere. These terminals take it as a control character.
    private static Native.INPUT[] PasteKeys(string processName) => processName.ToLowerInvariant() switch
    {
        "wezterm-gui" or "alacritty" or "kitty" => Chord(Native.VK_V, Native.VK_CONTROL, Native.VK_SHIFT),
        "mintty" => Chord(Native.VK_INSERT, Native.VK_SHIFT),
        _ => Chord(Native.VK_V, Native.VK_CONTROL),
    };

    private static Native.INPUT[] Chord(ushort key, params ushort[] modifiers) =>
    [
        .. modifiers.Select(modifier => Native.Key(modifier, up: false)),
        Native.Key(key, up: false), Native.Key(key, up: true),
        .. modifiers.Reverse().Select(modifier => Native.Key(modifier, up: true)),
    ];

    // shortcut: a line break is typed as Enter, which sends the message in a chat
    // app. Only reached when the clipboard is locked; paste keeps line breaks as text.
    private static bool Type(string text) => Native.Send(text.Replace("\r\n", "\n").SelectMany(unit => unit == '\n'
        ? new[] { Native.Key(Native.VK_RETURN, up: false), Native.Key(Native.VK_RETURN, up: true) }
        : new[] { Native.Character(unit, up: false), Native.Character(unit, up: true) }).ToArray());

    private static IDataObject? Snapshot()
    {
        var current = Clipboard.GetDataObject();
        if (current == null) return null;
        var copy = new DataObject();
        var any = false;
        foreach (var format in current.GetFormats(false))
        {
            try
            {
                if (current.GetData(format, false) is { } data)
                {
                    copy.SetData(format, data);
                    any = true;
                }
            }
            catch (Exception error) when (error is ExternalException or OutOfMemoryException or NotSupportedException)
            {
                // A format its owner renders on demand and no longer can; skip it.
            }
        }
        return any ? copy : null;
    }

    private static void SetClipboard(string text, bool concealed)
    {
        var data = new DataObject();
        data.SetText(text);
        if (concealed)
        {
            // Keep the passing-through dictation out of Win+V history and cloud sync.
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
        }
        // The clipboard is a shared lock; another app may hold it for a moment.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, true);
                return;
            }
            catch (ExternalException) when (attempt < 4)
            {
                Thread.Sleep(30);
            }
        }
    }

    /// Reads the text of the field that has focus at the first call. It gives null
    /// where the text cannot be read (terminals, games). Call it off the UI thread.
    public static Func<string?> FocusedTextReader()
    {
        AutomationElement? field = null;
        return () =>
        {
            try
            {
                field ??= AutomationElement.FocusedElement;
                string? text = null;
                // A document's "value" can be something else (a web page's address), so its text comes first.
                if (field.TryGetCurrentPattern(TextPattern.Pattern, out var document))
                    text = ((TextPattern)document).DocumentRange.GetText(200_000);
                else if (field.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
                    text = ((ValuePattern)value).Current.Value;
                // Rich text boxes report a line break as a lone carriage return.
                return text?.Replace("\r\n", "\n").Replace('\r', '\n');
            }
            catch (Exception)
            {
                return null;  // the same many failures as the password check below
            }
        };
    }

    /// Asked over UI Automation, off the UI thread and with a time limit: some apps answer slowly.
    public static async Task<bool> FocusIsPasswordFieldAsync()
    {
        var query = Task.Run(() =>
        {
            try
            {
                return AutomationElement.FocusedElement?.Current.IsPassword ?? false;
            }
            catch (Exception)
            {
                // UI Automation fails in many ways (element gone, app not responding,
                // COM errors); none of them says "this is a password field".
                return false;
            }
        });
        return await Task.WhenAny(query, Task.Delay(300)) == query && query.Result;
    }
}
