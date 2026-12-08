using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace VoiceInput.Core;

public enum WatchFailure
{
    None,
    NoField,
    Secure,
    Unreadable,
    NotFound,
}

/// <summary>How a pasted stretch of text ended up; <see cref="Final"/> is the last version seen in the field.</summary>
public sealed record WatchOutcome(string App, string Pasted, string Final, bool Translated, WatchFailure Failure);

/// <summary>
/// After a paste, follows the pasted stretch of the focused field through UI Automation until the user moves on, so that
/// <see cref="CorrectionLearner"/> can see what they fixed. Only that stretch is kept, only in memory, and password fields
/// are never read. Everything runs in the background: an app that stops answering can't hold up dictation.
/// </summary>
public sealed class FieldWatch
{
    private const int MaxLength = 40000;
    private const int AnchorLength = 12;
    private const int MaxRetries = 5;
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(0.4);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(0.4);
    private static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan MaxWatch = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(2);

    private sealed class Tracking
    {
        public required string Pasted { get; init; }
        public required uint ProcessId { get; init; }
        public required string App { get; init; }
        public required bool Translated { get; init; }
        public required DateTime Started { get; init; }
        public string Latest { get; set; } = "";
        public string FieldId { get; set; } = "";
        public string Front { get; set; } = "";
        public string Back { get; set; } = "";
        public bool Located { get; set; }
        public int Retries { get; set; }
        public bool Done { get; set; }
    }

    private sealed record Reading(WatchFailure Failure, string Text = "", string FieldId = "", int? Caret = null);

    private readonly object gate = new();
    private Tracking? current;
    /// <summary>A UI Automation call that hasn't come back; no new watch starts until it has.</summary>
    private Task? stuck;

    /// <summary>Raised on a background thread.</summary>
    public event Action<WatchOutcome>? Finished;

    public void Start(string pasted, IntPtr window, string app, bool translated)
    {
        Stop();
        if (stuck is { IsCompleted: false }) return;
        Native.GetWindowThreadProcessId(window, out var processId);
        if (processId == Environment.ProcessId) return;
        var pastedText = Normalize(pasted);
        var tracking = new Tracking
        {
            Pasted = pastedText,
            ProcessId = processId,
            App = app,
            Translated = translated,
            Started = DateTime.UtcNow,
            Latest = pastedText,
        };
        lock (gate) current = tracking;
        _ = Task.Run(() => FollowAsync(tracking));
    }

    /// <summary>Ends the current watch, if any, with the last version it saw.</summary>
    public void Stop()
    {
        Tracking? tracking;
        lock (gate) tracking = current;
        if (tracking != null) Finish(tracking, WatchFailure.NotFound);
    }

    private async Task FollowAsync(Tracking tracking)
    {
        await Task.Delay(StartDelay);
        while (!tracking.Done)
        {
            var poll = Task.Run(() => Poll(tracking));
            if (await Task.WhenAny(poll, Task.Delay(CallLimit)) != poll)
            {
                stuck = poll;
                DebugLog.Write($"field watch: {tracking.App} didn't answer within {CallLimit.TotalSeconds:0} s");
                Finish(tracking, WatchFailure.Unreadable);
                return;
            }
            await Task.Delay(tracking.Located ? PollDelay : RetryDelay);
        }
    }

    private void Poll(Tracking tracking)
    {
        try
        {
            if (tracking.Done) return;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out var foreground);
            // The focused element's own process won't do: Teams' text box lives in a WebView2 process, not in Teams.
            if (foreground != tracking.ProcessId)
            {
                Finish(tracking, WatchFailure.NoField);
                return;
            }
            var reading = Read(wantCaret: !tracking.Located, expected: tracking.Located ? tracking.Latest : tracking.Pasted);
            if (!tracking.Located) Locate(tracking, reading);
            else Update(tracking, reading);
        }
        catch (Exception ex)
        {
            DebugLog.Write("field watch failed: " + ex.GetType().Name);
            Finish(tracking, WatchFailure.Unreadable);
        }
    }

    /// <summary>Asks only for what it needs: Chromium builds more of its accessibility tree the more properties a client uses.</summary>
    private static Reading Read(bool wantCaret, string expected)
    {
        AutomationElement? element;
        try
        {
            element = AutomationElement.FocusedElement;
        }
        catch (Exception)
        {
            return new Reading(WatchFailure.NoField);
        }
        if (element == null) return new Reading(WatchFailure.NoField);

        try
        {
            if ((bool)element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty)) return new Reading(WatchFailure.Secure);
            var fieldId = string.Join(".", element.GetRuntimeId());
            string? text = null;
            int? caret = null;
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var textObject))
            {
                var pattern = (TextPattern)textObject;
                // Read a small paragraph window around the caret first so long Microsoft Word documents
                // don't exceed MaxLength (40,000 chars) or time out reading the entire DocumentRange.
                if (TryReadLocalWindow(pattern, wantCaret, expected, out var localText, out var localCaret))
                {
                    text = localText;
                    caret = localCaret;
                }
                else
                {
                    text = pattern.DocumentRange.GetText(MaxLength + 1);
                    if (wantCaret) caret = CaretOffset(pattern);
                }
            }
            // Only as a fallback: Chromium cuts ValuePattern off at a few thousand characters.
            if (string.IsNullOrEmpty(text) && element.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObject))
            {
                text = ((ValuePattern)valueObject).Current.Value;
            }
            if (text == null || text.Length > MaxLength) return new Reading(WatchFailure.Unreadable);
            return new Reading(WatchFailure.None, text, fieldId, caret);
        }
        catch (Exception)
        {
            return new Reading(WatchFailure.Unreadable);
        }
    }

    private static bool TryReadLocalWindow(TextPattern pattern, bool wantCaret, string expected, out string text, out int? caret)
    {
        text = "";
        caret = null;
        try
        {
            var selection = pattern.GetSelection();
            if (selection.Length == 0) return false;
            var window = selection[0].Clone();
            window.ExpandToEnclosingUnit(TextUnit.Paragraph);
            // Include one neighbouring paragraph on each side in case the paste spanned a line break.
            window.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Paragraph, -1);
            window.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Paragraph, 1);
            var local = window.GetText(MaxLength + 1);
            if (string.IsNullOrEmpty(local) || local.Length > MaxLength) return false;
            // When first locating, require the local window to actually contain the pasted text (otherwise fall back to DocumentRange).
            if (wantCaret && expected.Length >= 2 && !Normalize(local).Contains(expected, StringComparison.Ordinal)) return false;
            text = local;
            if (wantCaret)
            {
                var before = window.Clone();
                before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection[0], TextPatternRangeEndpoint.End);
                caret = Normalize(before.GetText(MaxLength + 1)).Length;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static int? CaretOffset(TextPattern pattern)
    {
        try
        {
            var selection = pattern.GetSelection();
            if (selection.Length == 0) return null;
            var before = pattern.DocumentRange.Clone();
            before.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection[0], TextPatternRangeEndpoint.End);
            return Normalize(before.GetText(MaxLength + 1)).Length;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Locate(Tracking tracking, Reading reading)
    {
        if (reading.Failure == WatchFailure.Secure)
        {
            Finish(tracking, WatchFailure.Secure);
            return;
        }
        var failure = reading.Failure;
        if (failure == WatchFailure.None)
        {
            var field = Normalize(reading.Text);
            if (FindPasted(field, tracking.Pasted, reading.Caret) is { } start)
            {
                var end = start + tracking.Pasted.Length;
                var frontStart = Math.Max(0, start - AnchorLength);
                tracking.Front = field[frontStart..start];
                tracking.Back = field.Substring(end, Math.Min(AnchorLength, field.Length - end));
                tracking.FieldId = reading.FieldId;
                tracking.Located = true;
                return;
            }
            failure = WatchFailure.NotFound;
        }
        // Chromium builds its accessibility tree on first contact, so the first reads can come back empty.
        if (++tracking.Retries > MaxRetries) Finish(tracking, failure);
    }

    /// <summary>Right before the caret if it is there; otherwise the only occurrence, the one nearest the caret, or the last.</summary>
    private static int? FindPasted(string field, string pasted, int? caret)
    {
        if (pasted.Length == 0) return null;
        if (caret is int position && position >= pasted.Length && position <= field.Length
            && string.CompareOrdinal(field, position - pasted.Length, pasted, 0, pasted.Length) == 0)
        {
            return position - pasted.Length;
        }
        var hits = new List<int>();
        for (var i = field.IndexOf(pasted, StringComparison.Ordinal); i >= 0; i = field.IndexOf(pasted, i + 1, StringComparison.Ordinal)) hits.Add(i);
        if (hits.Count == 0) return null;
        if (hits.Count == 1) return hits[0];
        return caret is int near ? hits.OrderBy(hit => Math.Abs(hit + pasted.Length - near)).First() : hits[^1];
    }

    private void Update(Tracking tracking, Reading reading)
    {
        if (reading.Failure != WatchFailure.None
            || reading.FieldId != tracking.FieldId
            || IsBlank(reading.Text)
            || DateTime.UtcNow - tracking.Started >= MaxWatch)
        {
            Finish(tracking, WatchFailure.None);
            return;
        }

        var field = Normalize(reading.Text);
        var start = 0;
        if (tracking.Front.Length > 0)
        {
            var first = field.IndexOf(tracking.Front, StringComparison.Ordinal);
            if (first < 0 || field.IndexOf(tracking.Front, first + 1, StringComparison.Ordinal) >= 0) return;
            start = first + tracking.Front.Length;
        }
        var end = field.Length;
        if (tracking.Back.Length > 0)
        {
            end = field.IndexOf(tracking.Back, start, StringComparison.Ordinal);
            if (end < 0) return;
        }
        tracking.Latest = field[start..end];
    }

    private void Finish(Tracking tracking, WatchFailure failure)
    {
        lock (gate)
        {
            if (tracking.Done) return;
            tracking.Done = true;
            if (current == tracking) current = null;
        }
        Finished?.Invoke(new WatchOutcome(tracking.App, tracking.Pasted, tracking.Latest, tracking.Translated, tracking.Located ? WatchFailure.None : failure));
    }

    private static string Normalize(string text) => text.Replace(' ', ' ').Replace("\r", "");

    /// <summary>An emptied field doesn't read as "": a plain text box gives U+FFFC and Claude's editor gives a line break.</summary>
    private static bool IsBlank(string text) => text.All(c => char.IsWhiteSpace(c) || c is '￼' or '​' or '﻿');
}
