using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Pogo.WindowsClient;

// Bounded, content-free diagnostics for the most recent local authorization.
// No window names, identities, input events, key codes, cursor data or text.
internal sealed class GrantTrace
{
    internal enum Step { Waiting, Declined, Focusing, Settling, Active, Reading, Observed, Acting, Verified, Unconfirmed, NotExecuted, Paused, Resumed }
    internal enum EndCode { Ended, FocusChanged, AreaChanged, Locked, LocalStop, Timeout, TargetChanged, Unavailable, Cancelled }
    private readonly long start = Stopwatch.GetTimestamp();
    private long? granted;
    private Step stage;
    private bool closed;
    private long viewRevision;
    private int visualObservations;
    private TimeSpan queue, describe, capture, encode, audit;
    private int fusionPolls, fusionKept, fusionReads, forcedReads, uiaEvents, priorTiles;
    private int overviewCount, zoomCount;
    internal void Zoomed() { lock (this) if (!closed) zoomCount++; }
    internal enum ScreenStage { Read, Window, Focus, Frame, Describe, Audit, Ready, Target,
        Keyboard, Hit, Patch, Intent, Dispatch, Launch, Activate, Inspect, Receipt }
    private ScreenStage? desktopStep;
    internal enum ReadIssue { Open, Poll, Copy, Encode, Timeout, ProtectedContent }
    internal enum FocusState { Missing, Changed, Stable, Sensitive, Timeout }
    private ReadIssue? readIssue;
    private int captureFailures, maskedWindows, inputExcludedWindows, unboundFrames;
    private string? foregroundStatus;
    private FocusState? focusStatus;
    internal void ReadFailure(ReadIssue issue)
    {
        lock (this)
        {
            if (closed) return;
            readIssue=issue;
            if (issue is ReadIssue.Open or ReadIssue.Poll or ReadIssue.Copy) captureFailures++;
        }
    }
    internal void Surface(WindowStatus status, bool changed, FocusState focus, int masked, int inputExcluded)
    {
        lock (this)
        {
            if (closed) return;
            foregroundStatus=changed ? "Changed" : status.ToString();
            focusStatus=focus;
            maskedWindows=masked;
            inputExcludedWindows=inputExcluded;
            if (changed || status!=WindowStatus.Allowed) unboundFrames++;
        }
    }
    private int permittedPrograms, permittedWindows, pointHints, taken, inputs;
    private bool keyboard;
    internal void Screen(ScreenStage stage)
    {
        lock (this)
        {
            if (closed) return;
            desktopStep = stage;
            if (stage == ScreenStage.Dispatch) inputs++;
        }
    }
    internal void Offers(int apps,int targets,int hints,bool key)
    {
        lock (this)
        {
            if (closed) return;
            permittedPrograms = apps;
            permittedWindows = targets;
            pointHints = hints;
            keyboard = key;
            taken++;
        }
    }
    internal void Overview() { lock (this) if (!closed) overviewCount++; }
    private bool uiaReady;
    private int valueFocusGaps;
    private string? valueFocusLoss;
    internal void ValueGap() { lock (this) if (!closed) valueFocusGaps++; }
    internal void ValueFocusLost(string kind) { lock (this) if (!closed) valueFocusLoss = kind; }
    private string? foregroundReceipt;
    internal void Activation(string value) { lock (this) if (!closed) foregroundReceipt = value; }
    internal void Fusion(DesktopReport frame, bool available, bool kept, bool read, bool forced)
    {
        lock (this)
        {
            if (closed) return;
            fusionPolls++;
            if (kept) fusionKept++;
            if (read) fusionReads++;
            if (forced) forcedReads++;
            uiaReady |= available;
            uiaEvents += (int)frame.Events;
            priorTiles += (int)frame.Prior;
        }
    }

    internal void Changed(long revision)
    {
        lock (this) if (!closed && revision > viewRevision) viewRevision = revision;
    }

    internal void Visual(RealtimeCapture.Timing timing)
    {
        lock (this)
        {
            if (closed) return;
            ++visualObservations;
            queue += timing.Queue;
            describe += timing.Describe;
            capture += timing.Capture;
            encode += timing.Encode;
            audit += timing.Audit;
        }
    }

    internal void At(Step next)
    {
        lock (this)
        {
            if (closed) return;
            stage = next;
            if (next == Step.Active) granted = Stopwatch.GetTimestamp();
        }
    }

    internal void Finish(EndCode reason)
    {
        byte[] data;
        lock (this)
        {
            if (closed) return;
            closed = true;
            long now = Stopwatch.GetTimestamp();
            data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                at_utc = DateTimeOffset.UtcNow,
                stage = stage.ToString(), reason = reason.ToString(),
                desktop_step=desktopStep?.ToString(), desktop_frames=taken, desktop_inputs=inputs,
                desktop_foreground=foregroundStatus, desktop_focus=focusStatus?.ToString(),
                screen_reason=readIssue?.ToString(), capture_failures=captureFailures,
                masked_windows=maskedWindows, input_excluded_windows=inputExcludedWindows, unbound_views=unboundFrames,
                program_count=permittedPrograms, target_count=permittedWindows, hint_count=pointHints, keyboard,
                view_revision = viewRevision, visual_observations = visualObservations,
                frame_queue_ms = (long)queue.TotalMilliseconds, frame_describe_ms = (long)describe.TotalMilliseconds,
                frame_capture_ms = (long)capture.TotalMilliseconds, frame_encode_ms = (long)encode.TotalMilliseconds,
                frame_audit_ms = (long)audit.TotalMilliseconds,
                overview_frames = overviewCount, zoom_frames = zoomCount,
                desktop_polls = fusionPolls, desktop_selected = fusionKept, window_reads = fusionReads,
                forced_reads = forcedReads, uia_ready = uiaReady, uia_events = uiaEvents, prior_tiles = priorTiles,
                foreground_result = foregroundReceipt,
                value_focus_gaps = valueFocusGaps, value_focus_loss = valueFocusLoss,
                elapsed_ms = (long)Stopwatch.GetElapsedTime(start, now).TotalMilliseconds,
                active_ms = granted.HasValue ? (long)Stopwatch.GetElapsedTime(granted.Value, now).TotalMilliseconds : -1
            });
        }
        // Never delay a stop frame or UI feedback on file I/O.
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            string? temp = null;
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pogo", "Connect");
                Directory.CreateDirectory(dir);
                temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllBytes(temp, data);
                File.Move(temp, Path.Combine(dir, "last-grant.json"), true);
            }
            catch { /* Diagnostics MUST NOT affect access decisions. */ }
            finally { if (temp != null) try { File.Delete(temp); } catch { } }
        });
    }
}
