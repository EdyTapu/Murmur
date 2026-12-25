using System.Runtime.InteropServices;

namespace Murmur;

/// Watches the dictation key with a low-level keyboard hook.
///
/// The hook lives on its own thread: Windows silently removes a hook whose
/// thread takes too long to answer, and the UI thread stalls at exactly the
/// wrong moments (model warm-up, opening the microphone).
///
/// Right Ctrl, Right Alt and Caps Lock are swallowed, so they belong to Murmur
/// alone. That is what keeps Caps Lock from toggling.
///
/// Left Alt is shared: apps still get it, so Alt+Tab and every other shortcut
/// work as before. Another key or a mouse button during the hold is reported
/// as a chord, which tells the app the press was a shortcut, not a dictation.
public sealed class HotkeyMonitor : IDisposable
{
    /// All three are raised on the hook thread; keep handlers to a dispatcher post.
    public event Action? KeyDown;
    public event Action? KeyUp;
    /// The shared key was joined by another key or a mouse button. At most once a press.
    public event Action? Chord;

    private volatile int key = Native.VK_LMENU;
    private volatile bool shared = true;
    private readonly Native.HookProc callback, mouseCallback;  // held so the GC cannot collect the delegates
    private IntPtr hook, mouseHook;
    private uint threadId;
    private volatile bool isDown;
    private bool chorded;
    private long lastDownAt;

    public HotkeyMonitor()
    {
        callback = OnKey;
        mouseCallback = OnMouse;
        var ready = new ManualResetEventSlim();
        new Thread(() =>
        {
            threadId = Native.GetCurrentThreadId();
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, callback, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) Log.Info("Keyboard hook failed: error " + Marshal.GetLastWin32Error());
            ready.Set();
            while (Native.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            Native.UnhookWindowsHookEx(hook);
        }) { IsBackground = true, Name = "Murmur hotkey" }.Start();
        ready.Wait();
    }

    public bool IsInstalled => hook != IntPtr.Zero;

    /// Apps see this key too, so it can still be part of a shortcut.
    public bool IsShared => shared;

    public bool IsHeld => isDown;

    public void Use(HotkeyChoice choice)
    {
        key = choice switch
        {
            HotkeyChoice.RightCtrl => Native.VK_RCONTROL,
            HotkeyChoice.RightAlt => Native.VK_RMENU,
            HotkeyChoice.CapsLock => Native.VK_CAPITAL,
            _ => Native.VK_LMENU,
        };
        shared = choice == HotkeyChoice.LeftAlt;
    }

    private IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0) return Native.CallNextHookEx(hook, code, wParam, lParam);
        var data = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
        // Murmur's own keys: the paste, and the release sent below.
        if (data.dwExtraInfo == Native.OwnInput) return Native.CallNextHookEx(hook, code, wParam, lParam);

        var message = (int)wParam;
        var down = message is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
        if (data.vkCode != key)
        {
            if (down) JoinChord();
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }

        if (down)
        {
            var now = Environment.TickCount64;
            // A held key repeats many times a second. A "down" long after the
            // last one is a new press whose release we never saw.
            if (isDown && now - lastDownAt > 1500) Release();
            lastDownAt = now;
            if (!isDown)
            {
                isDown = true;
                chorded = false;
                KeyDown?.Invoke();
                if (shared)
                {
                    // Clicks and the wheel make a shortcut too (Alt+click, Alt+drag).
                    mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseCallback, Native.GetModuleHandle(null), 0);
                    // Ctrl+Alt or Shift+Alt: already a shortcut.
                    if (new[] { Native.VK_CONTROL, Native.VK_SHIFT, Native.VK_LWIN, Native.VK_RWIN }
                        .Any(modifier => Native.GetAsyncKeyState(modifier) < 0)) JoinChord();
                }
            }
        }
        else if (isDown)
        {
            var alone = shared && !chorded;
            Release();
            // Alt pressed and released alone moves the focus to the window's menu
            // bar. So the app gets an unassigned key first, then the release.
            if (alone && Native.Send(
                    Native.Key(Native.VK_UNASSIGNED, up: false), Native.Key(Native.VK_UNASSIGNED, up: true),
                    Native.Key((ushort)key, up: true, (ushort)Native.MapVirtualKey((uint)key, 0))))
                return 1;
        }
        return shared ? Native.CallNextHookEx(hook, code, wParam, lParam) : 1;
    }

    private IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (int)wParam != Native.WM_MOUSEMOVE) JoinChord();
        return Native.CallNextHookEx(mouseHook, code, wParam, lParam);
    }

    private void JoinChord()
    {
        if (!shared || !isDown || chorded) return;
        chorded = true;
        Chord?.Invoke();
    }

    private void Release()
    {
        if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
        mouseHook = IntPtr.Zero;
        if (!isDown) return;
        isDown = false;
        KeyUp?.Invoke();
    }

    public void Dispose() => Native.PostThreadMessage(threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
}
