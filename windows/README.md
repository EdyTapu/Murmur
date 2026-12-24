# Murmur for Windows

The Windows port of Murmur: hold a key, speak, and cleaned-up text is typed into whatever app has focus.
All speech-to-text runs on your PC, so audio never leaves it.

It is a native C# (WPF) app that follows the Mac app's design piece by piece.
The cleanup rules are a line-for-line port with the same tests, and it runs the same speech model (NVIDIA Parakeet Unified 0.6B).

## Requirements

- Windows 10 or 11, 64-bit.
- The .NET 8 SDK to build it (the .NET 8 Desktop Runtime is enough to run it).
- A microphone.
- About 1 GB of free disk space, and an internet connection for the first launch.
  Murmur downloads the speech model (about 500 MB) once, then works offline.

## Build and run

From this folder:

```
dotnet publish src/Murmur -c Release -o app
app\Murmur.exe
```

Murmur shows its dashboard and sits in the notification area (the icons beside the clock).
Closing the dashboard keeps it running; use "Quit Murmur" in the tray icon's menu to stop it.
Turn on "Launch Murmur when I sign in" in Settings to have it start with Windows.

To update, quit Murmur, `git pull`, and run the publish command again.
Your data is kept.

## Using it

- **Hold Left Alt** and speak, then release to insert the text.
- **Quick-tap Left Alt** for hands-free dictation, and tap again or go silent to stop.
- Say **"scratch that"** to cancel a dictation.
- The text goes to whichever app is in front when you stop.
- **Retype a word Murmur got wrong** and it learns the spelling.
  Fix a misheard name in the text field within a minute of dictating it, and Murmur adds it to the dictionary and writes it correctly from then on.
  Only names and jargon are learned, never ordinary words, and only in fields whose text Windows lets Murmur read (not terminals).

Left Alt keeps working in shortcuts.
Alt+Tab, Alt+F4, Alt+click and every other combination behave as before, because a dictation only starts once Left Alt has been held alone for a quarter of a second.
The one thing it no longer does is open a window's menu bar when pressed alone; Right Alt and F10 still do that.

The dictation key can be changed to Right Ctrl, Right Alt or Caps Lock in Settings.
Those keys start recording the instant they go down, and stop doing anything else while Murmur runs.

Cleanup, code words ("snake case user id"), spoken punctuation, lists, the personal dictionary and snippets work as on the Mac.
`dictionary.json` uses the Mac app's format, so you can copy yours across.

## What is different from the Mac app

Not ported yet:

- Medium cleanup, Command Mode and Transforms.
  They use Apple Intelligence, which has no built-in Windows equivalent.
- Head control.
- Reading names from the app on screen.
- The scratchpad, the always-visible idle pill, the activity heatmap, the sync folder, and recordable extra shortcuts.
- Ranked microphones and the Bluetooth headset rule.
  Windows has one microphone setting: the Windows default, or one you pick.

Windows specifics:

- Murmur cannot type into, or see its key in, a window that runs as administrator (an elevated terminal, Task Manager).
  Windows blocks that for any app that is not itself elevated.
  The dictation is still saved in History and copied to the clipboard.
- Text is pasted with Ctrl+V.
  WezTerm, Alacritty and kitty get Ctrl+Shift+V, and mintty gets Shift+Insert.
- Password fields are refused, as on the Mac.
- The dictation bar appears on the primary screen.

## Privacy

Audio is processed on this PC and is never saved or uploaded.
The only network traffic is the one-time model download from the sherpa-onnx project's GitHub releases.
Everything Murmur stores is in the `data` folder beside `Murmur.exe`: the speech model, `history.json`, `dictionary.json`, `settings.json` and `murmur.log`.

## Troubleshooting

- **"No microphone found" or "Couldn't start the microphone":** plug one in, then check Windows Settings > Privacy & security > Microphone > "Let desktop apps access your microphone".
- **"No sound detected":** the chosen microphone is delivering silence.
  Pick another one in Murmur's Settings; virtual devices (VR headsets, game streaming) are often the Windows default.
- **Holding the key does nothing in one window:** that window runs as administrator, see above.
- **A retyped word was not learned:** the fix has to stay put for a second and a half, the new spelling must be a word the Windows spell checker does not know, and it must sound like what was heard.
  `data\murmur.log` says so when a field's text could not be read.
- **Anything else:** `data\murmur.log` records each dictation and every error.

## Development

```
dotnet test                                    # unit tests
$env:MURMUR_DATA = "$pwd\app\data"; dotnet test   # PowerShell: also runs the real speech model
app\Murmur.exe --dictate-wav recording.wav     # run a recording through the whole pipeline into the focused window
```

- `src/Murmur/Core` holds the parts with no UI: the cleanup rules (`Cleanup.cs`), the JSON stores, and the transcriber.
- `AppController.cs` is the coordinator: hotkey, record, transcribe, clean, insert, history.
- `HotkeyMonitor.cs` is a low-level keyboard hook on its own thread; `InsertionEngine.cs` pastes and restores the clipboard.
- `Hud.xaml` is the dictation bar and `MainWindow.xaml` the dashboard.

Speech recognition is provided by [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) and the Parakeet model, and audio capture by [NAudio](https://github.com/naudio/NAudio); they carry their own licenses.
