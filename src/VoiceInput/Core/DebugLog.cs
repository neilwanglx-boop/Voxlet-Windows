using System;
using System.IO;

namespace VoiceInput.Core;

/// <summary>Optional trace for diagnosing the dictation flow: set VOXLET_DEBUG=1, read %APPDATA%\Voxlet\debug.log.</summary>
public static class DebugLog
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("VOXLET_DEBUG") == "1";
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        if (!Enabled) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Settings.DataDirectory);
                File.AppendAllText(Path.Combine(Settings.DataDirectory, "debug.log"), $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
        }
    }
}
