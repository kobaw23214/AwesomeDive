using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Text;

namespace Pogo.WindowsClient;

// Keep complete messages in memory for the lifetime of one live dialogue.
// Text and chat coordinates are never exported to the event or receipt log.
internal sealed record DiveLine(bool Mine, string Text)
{
    public override string ToString() => Mine ? "User message" : "Agent message";
}

internal sealed class DiveHistory
{
    internal const int MessageLimit = 1 << 20;
    internal const int SessionLimit = 16 << 20;
    private readonly ObservableCollection<DiveLine> lines = [];
    internal IReadOnlyList<DiveLine> Lines => lines;
    internal bool Incomplete { get; private set; }
    internal long LastIndex => index;
    private int bytes;
    private StringBuilder? building;
    private int buildingBytes;
    private string? role;
    private long index, part;

    private void ResetDraft()
    {
        building = null;
        buildingBytes = 0;
        role = null;
        part = 0;
    }

    internal void Clear()
    {
        lines.Clear();
        bytes = 0;
        index = 0;
        Incomplete = false;
        ResetDraft();
    }

    internal void Append(DiveFragment next)
    {
        if (next.Index < index) return;
        if (next.Index > index)
        {
            if (building != null || next.Index != index + 1) Incomplete = true;
            ResetDraft();
            index = next.Index;
            building = new StringBuilder();
            role = next.Role;
        }
        // Finished or rejected indices cannot be revived by late parts.
        if (building == null || next.Part <= part) return;
        int size = Encoding.UTF8.GetByteCount(next.Text);
        if (next.Role != role || next.Part != part + 1 ||
            buildingBytes + size > MessageLimit || bytes + buildingBytes + size > SessionLimit)
        {
            Incomplete = true;
            ResetDraft();
            return;
        }
        part = next.Part;
        buildingBytes += size;
        building.Append(next.Text);
        if (!next.Last) return;
        lines.Add(new DiveLine(role == "user", building.ToString()));
        bytes += buildingBytes;
        ResetDraft();
    }
}

// Pointer coordinates and the top centre of the mark are in virtual-desktop
// pixels. Keep the grab offset in DIPs when crossing to a different DPI.
internal sealed class DiveDrag(Point press, Point origin, double initialScale, double minX, double minY)
{
    internal bool Moved { get; private set; }

    internal Point? Move(Point cursor, double scale)
    {
        if (!Moved && Math.Abs(cursor.X-press.X) < minX*initialScale &&
            Math.Abs(cursor.Y-press.Y) < minY*initialScale) return null;
        Moved = true;
        return new Point(cursor.X + (int)Math.Round((origin.X-press.X)*scale/initialScale),
                         cursor.Y + (int)Math.Round((origin.Y-press.Y)*scale/initialScale));
    }
}

// Two bounded previews, independent of the full chronological history.
// Only a new user submission advances the stack. Assistant deltas and
// history fragments can arrive at very different rates.
internal sealed class DiveOverlayState
{
    internal readonly record struct Preview(long Number, string User, string Agent, DiveLine? Source)
    {
        internal bool Visible => User.Length + Agent.Length > 0;
        public override string ToString() => $"Dive preview #{Number}";
    }

    private struct Line
    {
        private int? fingerprint;
        private long deadline;
        private string? text;
        internal readonly string Text => text ?? "";

        internal readonly bool Matches(string next) =>
            fingerprint == (next.Length == 0 ? null : next.GetHashCode(StringComparison.Ordinal));

        internal void Set(string next, long now, bool fresh)
        {
            if (!fresh && Matches(next)) return;
            fingerprint = next.Length == 0 ? null : next.GetHashCode(StringComparison.Ordinal);
            text = next;
            deadline = now + 12000;
        }

        internal void Hide() => text = null;
        internal void Expire(long now)
        {
            if (now >= deadline) Hide();
        }
    }

    private struct Turn
    {
        internal long Number;
        internal Line User, Agent;
        internal bool HasUserEntry;
        internal DiveLine? Source;

        internal readonly Preview Snapshot => new(Number, User.Text, Agent.Text, Source);

        internal void Expire(long now)
        {
            User.Expire(now);
            Agent.Expire(now);
            if (Agent.Text.Length == 0) Source = null;
        }
    }

    // The latest preview may run ahead of the history queue. A delayed
    // fragment for a different message must never restart the visible one.
    private static bool MatchesPreview(string text, string preview)
    {
        if (preview.Length == 0) return false;
        if (text == preview) return true;
        // Compare the bounded, whitespace-folded prefix without splitting
        // a potentially megabyte-long Markdown answer into temporary strings.
        bool clipped = preview.EndsWith('…') && Encoding.UTF8.GetByteCount(preview) >= 396;
        int n = clipped ? preview.Length - 1 : preview.Length, at = 0;
        bool space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) { space = at > 0; continue; }
            if (space && (at == n || preview[at++] != ' ')) return false;
            if (at == n || preview[at++] != c) return false;
            if (clipped && at == n) return true;
            space = false;
        }
        return at == n;
    }

    internal static bool Advances(Preview prior, Preview latest, Preview previous) =>
        prior.Visible && previous.Visible && latest.Visible &&
        previous.Number == prior.Number && latest.Number > prior.Number;

    // A frozen view can only be a previously visible private preview.
    // Interactive desktop control continues to require a full hide.
    internal const uint ExcludeFromCapture = 0x11;
    internal static bool MayFreeze(bool visible, bool interactive, bool reviewing, bool moving,
        bool installed, uint affinity) => visible && interactive && !reviewing && !moving &&
        installed && affinity == ExcludeFromCapture;

    internal DiveHistory History { get; } = new();
    internal int Generation { get; private set; }
    internal static bool CanDrag(bool activityOnly, bool inTask, bool paused) => !activityOnly && (!inTask || paused);
    internal bool CanReview(bool inTask, bool paused) => Phase is not (null or "working") && (!inTask || paused) &&
        (History.Lines.Count != 0 || History.Incomplete);
    internal bool ShowPending(string text, bool reviewing) => Phase != null && !reviewing &&
        text.Length != 0 && text != Latest.Agent && text != Previous.Agent;

    internal string Status(bool inTask, bool paused, bool writable) =>
        paused ? "已暂停" : inTask ? (writable ? "操作中" : "只读中") : Phase switch
        {
            "listening" => "正在听", "speaking" => "正在识别", "talking" => "正在播报",
            "muted" => "已静音", "working" => "处理中", "paused" => "已暂停", _ => ""
        };

    private Turn latest, previous;
    // Only visible time counts against preview expiry. Do not freeze the
    // session heartbeat itself; losing a peer must still clear private text.
    private long hiddenDuration;
    private long? hiddenSince;
    private long ReadingTime(long now) => (hiddenSince ?? now) - hiddenDuration;
    internal void Reading(bool visible, long now)
    {
        if (!visible) hiddenSince ??= now;
        else if (hiddenSince is long start)
        {
            hiddenDuration += Math.Max(0, now-start);
            hiddenSince = null;
        }
    }
    private string? dialogue;
    private long deadline;
    private long? listeningAt;
    internal string? Phase { get; private set; }
    internal Preview Latest => latest.Snapshot;
    internal Preview Previous => previous.Snapshot;
    internal string User => latest.User.Text;
    internal string Agent => latest.Agent.Text;

    // Wake for a pending badge change without polling at speech cadence.
    internal const int RefreshMs = 200;
    internal int NextRefreshMs(long now) => listeningAt is long due
        ? (int)Math.Clamp(due-now, 1, RefreshMs) : RefreshMs;

    internal void Update(DiveDisplay frame, long now)
    {
        if (frame.Phase == "off" || frame.Dialogue != dialogue) Clear();
        if (frame.Phase == "off") return;
        dialogue = frame.Dialogue;
        deadline = now + 15000;
        // A barge-in can arrive as talking -> listening -> speaking. Coalesce
        // only the brief return to listening. Speech, mute and control changes
        // take effect immediately, as do transcript and heartbeat updates.
        if (frame.Phase == "listening" && Phase is "speaking" or "talking")
            listeningAt ??= now + 120;
        else
        {
            listeningAt = null;
            Phase = frame.Phase;
        }
        var fresh = frame.Entry is { Part: 1 } entry && entry.Index > History.LastIndex ? entry : null;
        int count = History.Lines.Count;
        if (frame.Entry != null) History.Append(frame.Entry);
        if (frame.UserText.Length + frame.AgentText.Length == 0)
        {
            latest = previous = default;
            return;
        }
        // A repeated prompt with a new history index is a new turn too.
        // For older peers and coalesced updates the snapshot may arrive
        // first; attach its eventual history index without pushing it twice.
        bool submitted = fresh is { Role: "user" } && MatchesPreview(fresh.Text, frame.UserText);
        bool next = frame.UserText.Length != 0 &&
            (!latest.User.Matches(frame.UserText) || submitted && latest.HasUserEntry);
        if (next)
        {
            previous = latest;
            latest.Number++;
            latest.HasUserEntry = false;
            latest.Source = null;
            // Never copy an unchanged old answer onto a new question.
            // An actual identical answer has its own history entry.
            if (submitted && latest.Agent.Matches(frame.AgentText))
                latest.Agent.Hide();
        }
        latest.HasUserEntry |= submitted;
        bool answered = fresh is { Role: "assistant" } && MatchesPreview(fresh.Text, frame.AgentText);
        latest.User.Set(frame.UserText, ReadingTime(now), submitted);
        if (!latest.Agent.Matches(frame.AgentText)) latest.Source = null;
        latest.Agent.Set(frame.AgentText, ReadingTime(now), answered);
        if (count != History.Lines.Count && History.Lines[^1] is { Mine: false } reply &&
            MatchesPreview(reply.Text, latest.Agent.Text)) latest.Source = reply;
    }

    internal void Clear()
    {
        listeningAt = null;
        Phase = dialogue = null;
        Generation++;
        History.Clear();
        latest = previous = default;
    }

    internal void Expire(long now)
    {
        if (Phase == null) return;
        if (now >= deadline) { Clear(); return; }
        if (listeningAt is long due && now >= due)
        {
            Phase = "listening";
            listeningAt = null;
        }
        latest.Expire(ReadingTime(now));
        previous.Expire(ReadingTime(now));
    }

    // Only the monitor and DPI can affect text scale. Use the full two-turn
    // and history envelopes when choosing a side; the actual window remains
    // tightly cropped to the current content for capture and hit testing.
    internal static double Fit(Size work, double dpi, bool local)
    {
        double maxWidth = local ? 380 : 520;
        // Reserve the local notice even while empty so a decision cannot
        // make existing bubbles change size on a short or high-DPI screen.
        double maxHeight = local ? 604 : 510;
        return Math.Min(1, Math.Min(work.Width / (maxWidth * dpi), work.Height / (maxHeight * dpi)));
    }

    internal static Rectangle Beside(Rectangle work, Rectangle icon, Size desired, double scale, out bool left)
    {
        int w = Math.Clamp(desired.Width, 1, work.Width);
        int h = Math.Clamp(desired.Height, 1, work.Height);
        int gap = (int)Math.Round(8 * scale);
        int reserve = Math.Min(work.Width, (int)Math.Ceiling(380 * scale));
        bool right = work.Right - icon.Right >= reserve + gap;
        left = !right && icon.Left - work.Left >= reserve + gap;
        int x = icon.Right + gap, y = icon.Top;
        if (left) x = icon.Left - gap - w;
        else if (!right)
        {
            // A small work area may not have a full column on either side.
            x = Math.Clamp(icon.Left, work.Left, work.Right - reserve);
            y = work.Bottom - icon.Bottom >= icon.Top - work.Top ? icon.Bottom + gap : icon.Top - h - gap;
        }
        return new Rectangle(Math.Clamp(x, work.Left, work.Right - w),
            Math.Clamp(y, work.Top, work.Bottom - h), w, h);
    }

    // Do not chase the pointer. A label is optional when it cannot fit
    // without hiding the very controls the guide is supposed to explain.
    internal static Rectangle? GuideCaption(Rectangle work, Rectangle target, Size size,
        IReadOnlyList<Rectangle> occupied)
    {
        if (size.Width <= 0 || size.Height <= 0 || size.Width > work.Width || size.Height > work.Height)
            return null;
        int center = Math.Clamp(target.Left + (target.Width-size.Width)/2, work.Left, work.Right-size.Width);
        int y = Math.Clamp(target.Top + (target.Height-size.Height)/2, work.Top, work.Bottom-size.Height);
        const int gap = 8;
        foreach (var origin in new Point[] { new(center,target.Bottom+gap),
            new(center,target.Top-gap-size.Height), new(target.Right+gap,y), new(target.Left-gap-size.Width,y) })
        {
            var candidate = new Rectangle(origin,size);
            if (!work.Contains(candidate)) continue;
            bool blocked = false;
            foreach (var box in occupied)
                if (box.IntersectsWith(candidate)) { blocked=true; break; }
            if (!blocked) return candidate;
        }
        return null;
    }

    internal static Rectangle? AvoidGuides(Rectangle work, Rectangle icon, Rectangle preferred,
        IReadOnlyList<Rectangle> guides)
    {
        if (guides.Count == 0) return preferred;
        bool Fits(Rectangle option)
        {
            if (!work.Contains(option) || option.IntersectsWith(icon)) return false;
            foreach (var guide in guides)
                if (guide.IntersectsWith(option)) return false;
            return true;
        }
        if (Fits(preferred)) return preferred;
        int w = preferred.Width, h = preferred.Height;
        Rectangle? best = null;
        long distance = long.MaxValue;
        void Consider(int x,int y)
        {
            var candidate = new Rectangle(x,y,w,h);
            long dx = x-preferred.X, dy = y-preferred.Y, score=dx*dx+dy*dy;
            if (score >= distance || !Fits(candidate)) return;
            best = candidate;
            distance = score;
        }
        Consider(icon.Left-8-w, preferred.Top);
        Consider(icon.Right+8, preferred.Top);
        foreach (var guide in guides)
        {
            Consider(preferred.Left,guide.Top-8-h);
            Consider(preferred.Left,guide.Bottom+8);
            Consider(guide.Left-8-w,preferred.Top);
            Consider(guide.Right+8,preferred.Top);
        }
        Consider(work.Left,work.Top);
        Consider(work.Right-w,work.Top);
        Consider(work.Left,work.Bottom-h);
        Consider(work.Right-w,work.Bottom-h);
        return best;
    }

    // Work area, target and pointer are all virtual-desktop physical pixels.
    // Only a running task's click-through indicator should dodge the pointer.
    internal static Rectangle Place(Rectangle work, Rectangle target, Size desired, Point pointer, int gap,
        int anchorWidth = 0, Point? pin = null)
    {
        int w = Math.Clamp(desired.Width, 1, Math.Max(1,work.Width));
        int h = Math.Clamp(desired.Height, 1, Math.Max(1,work.Height));
        gap = Math.Max(0, Math.Min(gap, Math.Min(work.Width-w,work.Height-h)/2));
        int left = work.Left+gap, right = work.Right-w-gap;
        int top = work.Top+gap, bottom = work.Bottom-h-gap;
        // The mark stays put while idle, even before Dive has any history.
        // Clamp the whole row when a new preview or the history opens.
        if (anchorWidth > 0)
        {
            var position = pin ?? new Point(work.Left + work.Width/2, top);
            return new Rectangle(Math.Clamp(position.X-anchorWidth/2, left, right),
                Math.Clamp(position.Y, top, bottom), w, h);
        }
        target = Rectangle.Intersect(work, target);
        if (target.Width <= 0 || target.Height <= 0) target = work;
        int x = Math.Clamp(target.Left + (target.Width-w)/2, left, right);
        int y = Math.Clamp(target.Top, top, bottom);
        if (target.Top-h-gap >= top) y = target.Top-h-gap;
        else if (target.Right+gap <= right) x = target.Right+gap;
        else if (target.Left-w-gap >= left) x = target.Left-w-gap;
        else if (target.Bottom+gap <= bottom) y = target.Bottom+gap;
        else y = top;
        var box = new Rectangle(x,y,w,h);
        if (Rectangle.Inflate(box, gap*2, gap*2).Contains(pointer))
        {
            box.Y = pointer.Y < work.Top + work.Height/2 ? bottom : top;
            if (Rectangle.Inflate(box, gap, gap).Contains(pointer))
                box.X = pointer.X < work.Left + work.Width/2 ? right : left;
        }
        return box;
    }
}
