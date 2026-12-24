using System.Runtime.InteropServices;

namespace Murmur;

/// Watches the dictation key with a low-level keyboard hook.
///
/// The hook lives on its own thread: Windows silently removes a hook whose
/// thread takes too long to answer, and the UI thread stalls at exactly the
/// wrong moments (model warm-up, opening the microphone).
///
/// The key is swallowed, so it belongs to Murmur alone. That is what keeps
/// Caps Lock from toggling and a lone Right Alt from opening a window's menu.
public sealed class HotkeyMonitor : IDisposable
{
    /// Both are raised on the hook thread; keep handlers to a dispatcher post.
    public event Action? KeyDown;
    public event Action? KeyUp;

    private volatile int key = Native.VK_RCONTROL;
    private readonly Native.HookProc callback;  // held so the GC cannot collect the delegate
    private IntPtr hook;
    private uint threadId;
    private bool isDown;
    private long lastDownAt;

    public HotkeyMonitor()
    {
        callback = OnKey;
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

    public void Use(HotkeyChoice choice) => key = choice switch
    {
        HotkeyChoice.RightAlt => Native.VK_RMENU,
        HotkeyChoice.CapsLock => Native.VK_CAPITAL,
        _ => Native.VK_RCONTROL,
    };

    private IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code < 0 || Marshal.ReadInt32(lParam) != key)
            return Native.CallNextHookEx(hook, code, wParam, lParam);

        var message = (int)wParam;
        if (message is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN)
        {
            var now = Environment.TickCount64;
            // A held key repeats many times a second. A "down" long after the
            // last one is a new press whose release we never saw.
            if (isDown && now - lastDownAt > 1500) Release();
            lastDownAt = now;
            if (!isDown)
            {
                isDown = true;
                KeyDown?.Invoke();
            }
        }
        else if (message is Native.WM_KEYUP or Native.WM_SYSKEYUP)
        {
            Release();
        }
        return 1;
    }

    private void Release()
    {
        if (!isDown) return;
        isDown = false;
        KeyUp?.Invoke();
    }

    public void Dispose() => Native.PostThreadMessage(threadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
}
