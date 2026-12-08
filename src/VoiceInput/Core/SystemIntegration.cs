using System;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace VoiceInput.Core;

/// <summary>Starts the app at sign-in through the per-user Run key (no admin rights needed).</summary>
public static class LaunchAtLogin
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "Voxlet.Windows";
    public const string BackgroundArgument = "--background";

    public static bool IsEnabled => ReadStartupState() == true;

    /// <summary>True when an existing startup entry is disabled by Windows.</summary>
    public static bool DisabledBySystem => ReadStartupState() == false;

    private static bool? ReadStartupState()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is not string) return null;
            // Task Manager leaves the Run entry in place and records its disabled flag here.
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return approved?.GetValue(ValueName) is not byte[] flags || flags.Length == 0 || (flags[0] & 1) == 0;
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.Security.SecurityException) { return null; }
    }

    public static void Set(bool enabled)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the program's path");
            run.SetValue(ValueName, $"\"{exe}\" {BackgroundArgument}");
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        else
        {
            run.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}

/// <summary>Windows' microphone privacy switches (Settings → Privacy &amp; security → Microphone).</summary>
public static class MicrophonePrivacy
{
    private const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";

    /// <summary>False when either "Microphone access" or "Let desktop apps access your microphone" is off.</summary>
    public static bool Allowed
    {
        get
        {
            if (Denied(Registry.LocalMachine, Store)) return false;
            if (Denied(Registry.CurrentUser, Store)) return false;
            if (Denied(Registry.CurrentUser, Store + @"\NonPackaged")) return false;
            return true;
        }
    }

    private static bool Denied(RegistryKey root, string path)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void OpenSettings() => Shell.Open("ms-settings:privacy-microphone");
}

public static class Shell
{
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }

    public static void Reveal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
        }
    }
}

public static class Format
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public static string Duration(double seconds)
    {
        var (amount, unit) = DurationParts(seconds);
        return $"{amount} {unit}";
    }

    /// <summary>"45" + "sec", "8" + "min", "1.5" + "hr".</summary>
    public static (string Amount, string Unit) DurationParts(double seconds)
    {
        if (seconds < 60) return (((int)seconds).ToString(English), "sec");
        if (seconds < 3600) return (((int)(seconds / 60)).ToString(English), "min");
        return ((seconds / 3600).ToString("0.0", English), "hr");
    }

    public static string Time(DateTime date) => date.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Day(DateTime date)
    {
        var today = DateTime.Today;
        if (date.Date == today) return "Today";
        if (date.Date == today.AddDays(-1)) return "Yesterday";
        var format = date.Year == today.Year ? "dddd, MMMM d" : "dddd, MMMM d, yyyy";
        return date.ToString(format, English);
    }

    public static string Elapsed(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    public static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

