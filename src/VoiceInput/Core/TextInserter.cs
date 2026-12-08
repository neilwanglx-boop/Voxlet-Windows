using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VoiceInput.Core;

/// <summary>Types text into whatever app has focus by pasting it, then puts the old clipboard back.</summary>
public static class TextInserter
{
    private const uint CF_UNICODETEXT = 13;
    private static readonly uint ExcludeFromMonitoring = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CanIncludeInHistory = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint CanUploadToCloud = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");

    /// <summary>
    /// Pastes <paramref name="text"/> into the foreground app. Returns false if the paste keystroke could not be sent
    /// (e.g. the target runs as administrator); the text is then left on the clipboard.
    /// Must be called on a UI thread; the clipboard is restored about a second later on the same thread.
    /// </summary>
    public static bool Insert(string text, IntPtr owner)
    {
        var saved = ClipboardSnapshot.Capture(owner);
        DebugLog.Write($"insert: owner={owner} saved={(saved == null ? "null" : saved.Count + " formats")} foreground={Native.GetForegroundWindow()}");
        if (!SetText(text, owner, transient: true))
        {
            DebugLog.Write($"insert: SetText failed, error {Marshal.GetLastWin32Error()}");
            return false;
        }
        var sequence = Native.GetClipboardSequenceNumber();

        var sent = Native.Send(
            Native.Key(Native.VK_CONTROL, up: false, HotkeyHook.InjectionMarker),
            Native.Key(Native.VK_V, up: false, HotkeyHook.InjectionMarker),
            Native.Key(Native.VK_V, up: true, HotkeyHook.InjectionMarker),
            Native.Key(Native.VK_CONTROL, up: true, HotkeyHook.InjectionMarker));
        DebugLog.Write($"insert: SendInput sent {sent}/4, error {Marshal.GetLastWin32Error()}, clipboard seq {sequence}");
        if (sent != 4) return false;

        _ = RestoreLater(saved, sequence, owner);
        return true;
    }

    /// <summary>Puts text on the clipboard for the user to paste themselves.</summary>
    public static bool Copy(string text, IntPtr owner) => SetText(text, owner, transient: false);

    private static async Task RestoreLater(List<(uint Format, byte[] Data)>? saved, uint sequence, IntPtr owner)
    {
        // Apps read the clipboard when they process Ctrl+V, which can lag behind a busy UI thread.
        await Task.Delay(1000);
        // Leave the clipboard alone if the user copied something in the meantime.
        DebugLog.Write($"restore: saved={saved?.Count} seq now {Native.GetClipboardSequenceNumber()} vs {sequence}");
        if (saved == null || Native.GetClipboardSequenceNumber() != sequence) return;
        if (!Open(owner)) return;
        try
        {
            Native.EmptyClipboard();
            foreach (var (format, data) in saved) SetData(format, data);
            // The original copy is already in Win+V history; don't add it a second time.
            if (saved.Count > 0) MarkTransient();
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    private static bool SetText(string text, IntPtr owner, bool transient)
    {
        if (!Open(owner))
        {
            DebugLog.Write($"clipboard: OpenClipboard failed, error {Marshal.GetLastWin32Error()}");
            return false;
        }
        try
        {
            var emptied = Native.EmptyClipboard();
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            var set = SetData(CF_UNICODETEXT, bytes);
            DebugLog.Write($"clipboard: emptied={emptied} set={set} error {Marshal.GetLastWin32Error()}");
            if (!set) return false;
            if (transient) MarkTransient();
            return true;
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    /// <summary>Keeps the temporary entry out of clipboard history, cloud sync and clipboard managers.</summary>
    private static void MarkTransient()
    {
        var zero = BitConverter.GetBytes(0);
        SetData(ExcludeFromMonitoring, zero);
        SetData(CanIncludeInHistory, zero);
        SetData(CanUploadToCloud, zero);
    }

    private static bool SetData(uint format, byte[] data)
    {
        var handle = Native.GlobalAlloc(Native.GMEM_MOVEABLE, (UIntPtr)Math.Max(1, data.Length));
        if (handle == IntPtr.Zero) return false;
        var pointer = Native.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            Native.GlobalFree(handle);
            return false;
        }
        Marshal.Copy(data, 0, pointer, data.Length);
        Native.GlobalUnlock(handle);
        if (Native.SetClipboardData(format, handle) != IntPtr.Zero) return true;
        Native.GlobalFree(handle);
        return false;
    }

    /// <summary>Another app may hold the clipboard for a moment; retry briefly.</summary>
    internal static bool Open(IntPtr owner)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (Native.OpenClipboard(owner)) return true;
            Thread.Sleep(15);
        }
        return false;
    }
}

/// <summary>Copies every memory-backed clipboard format so it can be put back after the paste.</summary>
internal static class ClipboardSnapshot
{
    private const long MaxBytes = 64L * 1024 * 1024;

    public static List<(uint Format, byte[] Data)>? Capture(IntPtr owner)
    {
        if (!TextInserter.Open(owner)) return null;
        try
        {
            var formats = new List<(uint, byte[])>();
            long total = 0;
            var clock = Stopwatch.StartNew();
            uint format = 0;
            while ((format = Native.EnumClipboardFormats(format)) != 0)
            {
                if (IsHandleFormat(format)) continue;
                var handle = Native.GetClipboardData(format);
                if (handle == IntPtr.Zero) continue;
                var size = (long)(ulong)Native.GlobalSize(handle);
                if (size <= 0 || total + size > MaxBytes) continue;
                var pointer = Native.GlobalLock(handle);
                if (pointer == IntPtr.Zero) continue;
                try
                {
                    var bytes = new byte[size];
                    Marshal.Copy(pointer, bytes, 0, (int)size);
                    formats.Add((format, bytes));
                    total += size;
                }
                finally
                {
                    Native.GlobalUnlock(handle);
                }
                // Some apps render big formats on demand; don't hold dictation hostage to that.
                if (clock.ElapsedMilliseconds > 500) break;
            }
            return formats;
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    /// <summary>GDI handles (bitmaps, metafiles, palettes) aren't plain memory; their DIB/text equivalents are kept instead.</summary>
    private static bool IsHandleFormat(uint format) =>
        format is 2 or 3 or 9 or 14 or 0x80 or 0x82 or 0x83 or 0x8E || (format >= 0x300 && format <= 0x3FF);
}

/// <summary>Facts about the app in front: its name for the history list, and whether we may type into it.</summary>
public static class ForegroundApp
{
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;

    private static readonly int? OwnIntegrity = IntegrityLevel(GetCurrentProcess());

    /// <summary>
    /// Windows silently drops synthetic keystrokes aimed at a process with a higher integrity level
    /// (e.g. one run as administrator), and SendInput still reports success. Check before pasting.
    /// </summary>
    public static bool CanTypeInto(IntPtr window)
    {
        if (window == IntPtr.Zero || OwnIntegrity == null) return true;
        Native.GetWindowThreadProcessId(window, out var pid);
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return true;
        try
        {
            var target = IntegrityLevel(process);
            return target == null || target <= OwnIntegrity;
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }

    /// <summary>The mandatory-label RID (0x2000 medium, 0x3000 high …), or null if it can't be read.</summary>
    private static int? IntegrityLevel(IntPtr process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return null;
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var size);
            if (size <= 0) return null;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, size, out _)) return null;
                var sid = Marshal.ReadIntPtr(buffer); // TOKEN_MANDATORY_LABEL.Label.Sid
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static string? Name(IntPtr window)
    {
        try
        {
            if (window == IntPtr.Zero) return null;
            Native.GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId) return "Voxlet";
            var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                var builder = new StringBuilder(1024);
                var size = (uint)builder.Capacity;
                if (!Native.QueryFullProcessImageName(process, 0, builder, ref size)) return null;
                var path = builder.ToString();
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                return string.IsNullOrEmpty(description) ? Path.GetFileNameWithoutExtension(path) : description;
            }
            finally
            {
                Native.CloseHandle(process);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }
}
