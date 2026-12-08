using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace VoiceInput.Core;

/// <summary>
/// Watches one key system-wide for hold-to-talk, through a low-level keyboard hook.
/// The hotkey itself is swallowed, so a lone Alt press never opens an app's menu bar.
/// If another key is pressed while it is held, the hotkey is replayed first so shortcuts like Alt+Tab still work.
/// The hook lives on its own thread: Windows silently removes a low-level hook whose thread is too busy to answer,
/// so it must never wait on the UI.
/// </summary>
public sealed class HotkeyHook : IDisposable
{
    /// <summary>Tags our own synthetic key events so the hook lets them through untouched.</summary>
    public static readonly UIntPtr InjectionMarker = new(0x56494E50); // "VINP"

    private const uint WM_QUIT = 0x0012;

    private readonly Native.LowLevelKeyboardProc callback;
    private IntPtr hook;
    private Thread? thread;
    private uint threadId;
    private bool hotkeyDown;
    private bool comboMode;
    private volatile int hotkey = (int)HotkeyChoice.RightAlt;

    public HotkeyChoice Hotkey
    {
        get => (HotkeyChoice)hotkey;
        set => hotkey = (int)value;
    }

    /// <summary>Raised on the hook thread; handlers must only hand work off (e.g. Dispatcher.InvokeAsync).</summary>
    public event Action? Pressed;
    public event Action? Released;
    /// <summary>Another key went down (virtual-key code).</summary>
    public event Action<int>? OtherKey;

    /// <summary>While true, Esc is swallowed (it cancels dictation instead of reaching the app). Read on the hook thread.</summary>
    public volatile bool SwallowEscape;

    public HotkeyHook()
    {
        callback = HookProc;
    }

    public void Install()
    {
        if (thread != null) return;
        using var ready = new ManualResetEventSlim();
        Exception? failure = null;
        thread = new Thread(() =>
        {
            threadId = GetCurrentThreadId();
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, callback, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) failure = new InvalidOperationException($"Couldn't listen for the shortcut (error {Marshal.GetLastWin32Error()})");
            ready.Set();
            if (hook == IntPtr.Zero) return;
            // The hook is serviced by this thread's message loop.
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        })
        {
            IsBackground = true,
            Name = "KeyboardHook",
            Priority = ThreadPriority.Highest,
        };
        thread.Start();
        ready.Wait();
        if (failure != null)
        {
            thread = null;
            throw failure;
        }
    }

    public void Uninstall()
    {
        if (thread == null) return;
        PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(1000);
        thread = null;
        hotkeyDown = false;
        comboMode = false;
    }

    public void Dispose() => Uninstall();

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var key = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
            if (key.dwExtraInfo != InjectionMarker && Handle(key, (int)wParam)) return (IntPtr)1;
        }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    /// <summary>Returns true to swallow the event.</summary>
    private bool Handle(Native.KBDLLHOOKSTRUCT key, int message)
    {
        var down = message is Native.WM_KEYDOWN or Native.WM_SYSKEYDOWN;
        var up = message is Native.WM_KEYUP or Native.WM_SYSKEYUP;
        var vk = (int)key.vkCode;
        var choice = Hotkey;

        if (vk == Hotkeys.VirtualKey(choice))
        {
            if (down)
            {
                if (hotkeyDown) return !comboMode; // auto-repeat
                hotkeyDown = true;
                comboMode = false;
                Pressed?.Invoke();
                return true;
            }
            if (up)
            {
                if (!hotkeyDown) return false;
                hotkeyDown = false;
                if (comboMode)
                {
                    comboMode = false;
                    // The app saw our replayed key-down; let it see the matching key-up.
                    return !Hotkeys.IsModifier(choice);
                }
                Released?.Invoke();
                return true;
            }
            return false;
        }

        // AltGr layouts send a fake left Ctrl alongside right Alt; it isn't a real second key.
        if (vk == Native.VK_LCONTROL && key.scanCode == 0x21D) return false;
        if (!down) return false;

        if (hotkeyDown && !comboMode)
        {
            comboMode = true;
            OtherKey?.Invoke(vk);
            if (Hotkeys.IsModifier(choice))
            {
                // Replay hotkey-down, then this key, so the shortcut arrives in the right order.
                var hotkeyVk = (ushort)Hotkeys.VirtualKey(choice);
                Native.Send(
                    Native.Key(hotkeyVk, up: false, InjectionMarker, extended: true),
                    Native.Key((ushort)vk, up: false, InjectionMarker, extended: (key.flags & Native.LLKHF_EXTENDED) != 0));
                return true;
            }
            return false;
        }

        OtherKey?.Invoke(vk);
        return vk == Native.VK_ESCAPE && SwallowEscape;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Native.POINT pt;
    }

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
