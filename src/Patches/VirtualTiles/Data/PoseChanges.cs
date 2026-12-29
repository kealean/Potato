using System;
using System.Runtime.CompilerServices;
using static Potato.Scalar;

namespace Potato;

internal readonly struct PoseStamp
{
    internal readonly int Revision, Attempt, CurrentId;
    internal readonly double Song, Clock;
    internal readonly float Unity;

    internal PoseStamp(int revision, int attempt, int currentId, double song, double clock, float unity)
    {
        Revision = revision;
        Attempt = attempt;
        CurrentId = currentId;
        Song = song;
        Clock = clock;
        Unity = unity;
    }
}

internal sealed partial class VirtualFloorStore
{
    internal PoseStamp StampPose(double song) =>
        new(Revision, AttemptVersion, currentId, song, Clock(song), unityTime);

    // Activated ranges that can still move, or that a recent stamp has not seen.
    private struct Running
    {
        internal int Lo, Hi, Stride, Serial;
        internal double Song, End;
        // Moves nothing, and scales to at most Size at once.
        internal bool Still;
        internal float Size;
        internal int Styles;
    }

    private readonly RefList<Running> running = new();

    // One block of 32 tiles after a full scan at Song: no animation starts before Next, and every started one ends by Busy.
    private struct Quiet
    {
        internal int Block, Epoch, Recolored;
        internal uint Tint;
        internal double Song, Next, Busy;
        internal bool Painted;
    }

    private readonly Quiet[] quiet = new Quiet[1024];
    private double pruned = double.NegativeInfinity, nextPrune = double.NegativeInfinity;
    private float longest, scrubSpan;
    private int activated = -1, stable, recolored, poseCacheFrames = -1;
    private int runningGen, poseCacheRunningGen = -1, poseCacheSeen, poseCacheActiveCount, poseCacheActiveLo, poseCacheActiveHi;
    private double poseCacheScrub = double.NaN, poseCacheSinceSong, poseCacheSinceClock, poseCacheSettled;
    private bool linked, pulsing, poseCacheSinceOk, poseCacheStreams, poseCacheLinkedFail;
    private Running[] poseCacheActive = Array.Empty<Running>();

    private static bool Pulses(TrackColorType mode) => mode is not (TrackColorType.Single or TrackColorType.Stripes);

    private void IndexPoseChanges()
    {
        linked = pulsing = false;
        foreach (var a in animations) linked |= a.In == TrackAnimationType.Extend || a.Out == TrackAnimationType2.Retract;
        foreach (var p in paints) pulsing |= Pulses(p.Mode);
        foreach (var r in ranges.Values)
            pulsing |= r.Descriptor.Type == ADOFAI.LevelEventType.RecolorTrack && Pulses(r.Paint.Mode);
        // shortcut: more than 65,536 ranges live within one second grow this list; raise the cap if a chart does that.
        int capacity = Math.Min(journal.Capacity, 65536);
        if (running.Capacity < capacity) running.Capacity = capacity;
        if (poseCacheActive.Length < running.Capacity) poseCacheActive = new Running[running.Capacity];
    }

    private void ClearRunning()
    {
        running.Clear();
        pruned = nextPrune = double.NegativeInfinity;
        scrubSpan = 0;
        recolored = 0;
        poseCacheFrames = -1;
        runningGen++;
        poseCacheRunningGen = -1;
    }

    private void TrackActivation(Range range, double song, double clock, bool scrub, bool complete)
    {
        // Any other revision change since the last activation invalidates older stamps.
        if (Revision != activated) stable = Revision;
        activated = ++Revision;
        var d = range.Descriptor;
        bool recolor = d.Type == ADOFAI.LevelEventType.RecolorTrack;
        if (recolor) recolored = serial;
        double end = clock + range.Duration;
        if (scrub)
        {
            // A scrub also restarts the tile's older tweens. Stamps never span the seek, so finished work needs no entry.
            scrubSpan = Math.Max(scrubSpan, range.Duration);
            if (complete) return;
            end = clock + Math.Max(scrubSpan, longest);
        }
        float size = 0;
        if ((range.Writes & ScalesX) != 0 && !recolor) size = Abs(d.Scale.x);
        if ((range.Writes & ScalesY) != 0 && !recolor) size = Math.Max(size, Abs(d.Scale.y));
        running.Add(new Running { Lo = d.Lo, Hi = d.Hi, Stride = recolor && scrub ? 1 : d.Stride, Serial = serial,
            Song = song, End = Math.Max(end, Clock(frameSong)), Size = size,
            Styles = (range.Writes & 64 << PaintShift) != 0 ? 1 << (int)range.Paint.Style : 0,
            Still = !scrub && (recolor || range.Duration == 0 && (range.Writes & (MovesX | MovesY)) == 0) });
        runningGen++;
    }

    private void PruneRunning()
    {
        if (running.Count == 0 || tweenTime < nextPrune) return;
        nextPrune = tweenTime + .25;
        pruned = tweenTime - .5;
        int write = 0, count = running.Count;
        var raw = running.Raw;
        for (int i = 0; i < count; i++)
            if (raw[i].End > pruned) raw[write++] = raw[i];
        if (write != count)
        {
            running.Trim(write);
            runningGen++;
        }
    }

    // Animation starts are final only for recorded frames. A paused or extrapolated time can still move them.
    private bool Recorded(double song, double clock)
    {
        if (song <= scrubTime) return true;
        int count = frames.Count;
        if (count == 0) return false;
        ref var last = ref frames[count - 1];
        if (last.Song == song && last.Clock == clock) return true;
        if (count > 1)
        {
            ref var prev = ref frames[count - 2];
            if (prev.Song == song && prev.Clock == clock) return true;
        }
        int lo = 0, hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            ref var f = ref frames[mid];
            if (f.Song < song || f.Song == song && f.Clock < clock) lo = mid + 1; else hi = mid;
        }
        return lo < count && frames[lo].Song == song && frames[lo].Clock == clock;
    }

    // False means every ID in the range must be evaluated.
    internal bool TryPoseChanges(in PoseStamp since, double song, int first, int end, Span<uint> dirty) =>
        TryPoseChanges(since, song, first, end, dirty, dirty, default, out _, out _);

    // A tile that is only in tint keeps its whole pose apart from Color, TopGlow and BottomGlow.
    internal bool TryPoseChanges(in PoseStamp since, double song, int first, int end, Span<uint> dirty, Span<uint> tint) =>
        TryPoseChanges(since, song, first, end, dirty, tint, default, out _, out _);

    // A tile that is in rest but not in dirty keeps its position, its scale stays below the larger of size and
    // the old one, and its style is the old one or one of the bits in styles.
    internal bool TryPoseChanges(in PoseStamp since, double song, int first, int end, Span<uint> dirty, Span<uint> tint,
        Span<uint> rest, out float size, out int styles)
    {
        size = 0;
        styles = 0;
        bool alias = dirty == tint;
        if (first < 0 || end <= first || end > Count || end - first > 256) throw new ArgumentOutOfRangeException(nameof(first));
        dirty = dirty.Slice(0, (end - first + 31) / 32);
        tint = tint.Slice(0, dirty.Length);
        if (!applied || capped || frames.Count == 0 || since.Attempt != AttemptVersion ||
            since.Revision < (Revision == activated ? stable : Revision) || since.Clock <= pruned ||
            song != frameSong || song < since.Song || unityTime < since.Unity) return false;
        double clock = tweenTime;
        if (clock < since.Clock || !Recorded(song, clock)) return false;
        bool hasStreams = streams.Count != 0;
        double settled;
        if (poseCacheFrames == frames.Count && poseCacheScrub == scrubTime &&
            poseCacheSinceSong == since.Song && poseCacheSinceClock == since.Clock && poseCacheStreams == hasStreams)
        {
            if (!poseCacheSinceOk) return false;
            settled = poseCacheSettled;
        }
        else
        {
            bool ok = Recorded(since.Song, since.Clock);
            settled = double.NegativeInfinity;
            if (ok && hasStreams)
            {
                double cutoff = since.Clock - .6;
                int lo = 0, hi = frames.Count;
                var frameRaw = frames.Raw;
                while (lo < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (frameRaw[mid].Clock <= cutoff) lo = mid + 1; else hi = mid;
                }
                if (lo != 0) settled = frameRaw[lo - 1].Song;
            }
            poseCacheFrames = frames.Count;
            poseCacheScrub = scrubTime;
            poseCacheSinceSong = since.Song;
            poseCacheSinceClock = since.Clock;
            poseCacheStreams = hasStreams;
            poseCacheSinceOk = ok;
            poseCacheSettled = settled;
            poseCacheRunningGen = -1;
            if (!ok) return false;
        }
        int seen = serial - (Revision - since.Revision);
        int rc = running.Count;
        if (rc != 0)
        {
            if (poseCacheRunningGen != runningGen || poseCacheSeen != seen)
            {
                poseCacheRunningGen = runningGen;
                poseCacheSeen = seen;
                poseCacheLinkedFail = false;
                var raw = running.Raw;
                // A late event can change where an already started Extend or Retract tile came from.
                if (linked && seen != serial)
                    for (int idx = 0; idx < rc; idx++)
                        if (raw[idx].Serial > seen && raw[idx].Song <= since.Song)
                        {
                            poseCacheLinkedFail = true;
                            return false;
                        }
                if (poseCacheActive.Length < rc) poseCacheActive = new Running[Math.Max(rc, poseCacheActive.Length * 2)];
                int activeCount = 0, lo = int.MaxValue, hi = int.MinValue;
                var act = poseCacheActive;
                for (int idx = 0; idx < rc; idx++)
                {
                    ref var r = ref raw[idx];
                    if (r.Serial <= seen && r.End <= since.Clock && r.Song <= since.Song) continue;
                    act[activeCount++] = r;
                    if (r.Lo < lo) lo = r.Lo;
                    if (r.Hi > hi) hi = r.Hi;
                }
                poseCacheActiveCount = activeCount;
                poseCacheActiveLo = lo;
                poseCacheActiveHi = hi;
            }
            else if (poseCacheLinkedFail) return false;
        }
        dirty.Clear();
        rest.Clear();
        if (!alias) tint.Clear();
        if (rc != 0 && poseCacheActiveCount != 0 && first <= poseCacheActiveHi && end > poseCacheActiveLo)
        {
            var act = poseCacheActive;
            for (int idx = 0, ac = poseCacheActiveCount; idx < ac; idx++)
            {
                ref var r = ref act[idx];
                if (r.Hi < first || r.Lo >= end) continue;
                var marks = dirty;
                if (r.Still && rest.Length != 0)
                {
                    marks = rest;
                    size = Math.Max(size, r.Size);
                    styles |= r.Styles;
                }
                if (r.Stride == 1)
                {
                    int loBit = (r.Lo > first ? r.Lo : first) - first;
                    int hiBit = (r.Hi < end - 1 ? r.Hi : end - 1) - first;
                    if (loBit <= hiBit) MarkRange(marks, loBit, hiBit);
                    continue;
                }
                int id = r.Lo >= first ? r.Lo : (int)(r.Lo + ((long)first - r.Lo + r.Stride - 1) / r.Stride * r.Stride);
                for (long i = id, last = Math.Min(r.Hi, end - 1); i <= last; i += r.Stride) Mark(marks, (int)i - first);
            }
        }
        int curLo = Math.Max(first, Math.Min(since.CurrentId, currentId) + 1);
        int curHi = Math.Min(end - 1, Math.Max(since.CurrentId, currentId));
        if (curLo <= curHi) MarkRange(dirty, curLo - first, curHi - first);
        if (!hasStreams && !pulsing) return true;

        int epoch = Revision - serial;
        for (int from = first; from < end;)
        {
            int block = from >> 5, stop = Math.Min(end, (block + 1) << 5);
            ref var q = ref quiet[block & (quiet.Length - 1)];
            bool known = q.Block == block + 1 && q.Epoch == epoch;
            bool still = known && q.Song <= since.Song && song < q.Next && q.Busy <= since.Clock;
            if (still && (!pulsing || q.Painted && q.Recolored == recolored))
            {
                uint bits = q.Tint >> (from & 31);
                if (stop - from < 32) bits &= (1u << (stop - from)) - 1;
                int word = (from - first) >> 5, shift = (from - first) & 31;
                tint[word] |= bits << shift;
                if (shift != 0 && bits >> (32 - shift) != 0) tint[word + 1] |= bits >> (32 - shift);
            }
            else Scan(ref q, still, from, stop, first, song, settled, seen, epoch, in since, dirty, tint);
            from = stop;
        }
        return true;
    }

    private void Scan(ref Quiet q, bool still, int from, int stop, int first, double song, double settled, int seen, int epoch,
        in PoseStamp since, Span<uint> dirty, Span<uint> tint)
    {
        int rec = recolored;
        int limit = seen < rec ? seen : rec;
        var page = rec != 0 ? channelPages[(from >> 5) & 255] : null;
        if (still && rec != 0)
        {
            uint fastPulses = 0;
            bool fastPainted = true;
            if (page == null)
            {
                fastPainted = false;
                int count = stop - from;
                fastPulses = count == 32 ? ~0u : ((1u << count) - 1u) << (from & 31);
            }
            else
            {
                for (int i = from; i < stop; i++)
                {
                    ref var last = ref page[i & 31];
                    if (last.Key != i + 1 || last.Epoch != epoch)
                    {
                        fastPainted = false;
                        fastPulses |= 1u << i;
                    }
                    else
                    {
                        if (last.Serial < rec) fastPainted = false;
                        if (last.Serial < limit || Pulses(last.Channels.Paint.Mode)) fastPulses |= 1u << i;
                    }
                }
            }
            if (fastPulses != 0) MergeBlock(tint, fastPulses, from, first);
            if ((from & 31) == 0 && stop == Math.Min(Count, (from | 31) + 1))
            {
                q.Tint = fastPulses;
                q.Painted = fastPainted;
                q.Recolored = rec;
            }
            return;
        }

        double next = double.PositiveInfinity, busy = since.Clock;
        uint pulses = 0, dirtyBits = 0;
        bool painted = true;
        bool missingPage = pulsing && rec != 0 && page == null;
        if (missingPage)
        {
            painted = false;
            int count = stop - from;
            pulses = count == 32 ? ~0u : ((1u << count) - 1u) << (from & 31);
        }
        int run = RunAt(from), runCount = runs.Count, tileCount = Count;
        var runRaw = runs.Raw;
        int runEnd = run + 1 < runCount ? runRaw[run + 1].First : int.MaxValue;
        ref var a = ref runRaw[run];
        var anim = animations[a.Animation];
        bool hasIn = anim.In != TrackAnimationType.None;
        bool hasOut = anim.Out != TrackAnimationType2.None;
        bool hasAnim = !still && (hasIn || hasOut);
        bool basePulses = pulsing && rec == 0 && Pulses(paints[a.Paint].Mode);
        bool checkPage = pulsing && rec != 0 && page != null;
        bool vertical = anim.In is TrackAnimationType.Drop or TrackAnimationType.Rise;
        float denom = anim.Enabled ? anim.Reference : anim.Previous;
        float cachedSpeed = float.NaN, appearShift = 0, disappearShift = 0, inDur = 0, outDur = 0;
        for (int i = from; i < stop;)
        {
            if (i >= runEnd)
            {
                do { run++; } while (run + 1 < runCount && runRaw[run + 1].First <= i);
                runEnd = run + 1 < runCount ? runRaw[run + 1].First : int.MaxValue;
                a = ref runRaw[run];
                anim = animations[a.Animation];
                hasIn = anim.In != TrackAnimationType.None;
                hasOut = anim.Out != TrackAnimationType2.None;
                hasAnim = !still && (hasIn || hasOut);
                basePulses = pulsing && rec == 0 && Pulses(paints[a.Paint].Mode);
                vertical = anim.In is TrackAnimationType.Drop or TrackAnimationType.Rise;
                denom = anim.Enabled ? anim.Reference : anim.Previous;
                cachedSpeed = float.NaN;
            }
            if (!hasAnim && !checkPage)
            {
                int chunkEnd = stop < runEnd ? stop : runEnd;
                if (basePulses)
                {
                    int cnt = chunkEnd - i;
                    pulses |= cnt == 32 ? ~0u : ((1u << cnt) - 1u) << (i & 31);
                }
                i = chunkEnd;
                continue;
            }
            if (hasAnim)
            {
                float sp = speed[i];
                if (sp != cachedSpeed)
                {
                    cachedSpeed = sp;
                    float c = 60f / (bpm * sp);
                    float factor = sp / denom;
                    float ahead = anim.Ahead * factor;
                    float normal = Math.Min(c / songPitch * .5f, .5f);
                    appearShift = (vertical ? ahead * 2f : ahead) * c;
                    disappearShift = anim.Behind * factor * c;
                    if (vertical) { float fall = c / songPitch * ahead; inDur = float.IsNaN(fall) ? 0f : fall; }
                    else inDur = normal;
                    outDur = normal;
                }
                bool moves = false;
                if (hasIn)
                {
                    float ap = (float)entryTime[i] - appearShift;
                    moves = Moves(ap > 0f ? ap : 0f, inDur, song, settled, in since, ref next, ref busy);
                }
                if (hasOut)
                {
                    float dp = i + 1 < tileCount ? (float)entryTime[i + 1] + disappearShift : float.PositiveInfinity;
                    moves |= Moves(float.IsNaN(dp) ? 0f : dp, outDur, song, settled, in since, ref next, ref busy);
                }
                if (moves) dirtyBits |= 1u << i;
            }
            if (basePulses) pulses |= 1u << i;
            else if (checkPage)
            {
                ref var last = ref page[i & 31];
                if (last.Key != i + 1 || last.Epoch != epoch)
                {
                    painted = false;
                    pulses |= 1u << i;
                }
                else
                {
                    if (last.Serial < rec) painted = false;
                    if (last.Serial < limit || Pulses(last.Channels.Paint.Mode)) pulses |= 1u << i;
                }
            }
            i++;
        }
        if (dirtyBits != 0) MergeBlock(dirty, dirtyBits, from, first);
        uint tintBits = pulses & ~dirtyBits;
        if (tintBits != 0) MergeBlock(tint, tintBits, from, first);
        if ((from & 31) != 0 || stop != Math.Min(Count, (from | 31) + 1)) return;
        if (!still)
        {
            q.Block = (from >> 5) + 1;
            q.Epoch = epoch;
            q.Song = song;
            q.Next = next;
            q.Busy = busy;
        }
        q.Tint = pulses;
        q.Painted = painted;
        q.Recolored = rec;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Moves(float threshold, float duration, double song, double settled, in PoseStamp since, ref double next, ref double busy)
    {
        if (threshold > song) { next = Math.Min(next, threshold); return false; }
        if (threshold <= settled && duration <= .5f) return false;
        double over = AnimationStart(threshold, ref duration) + duration;
        busy = Math.Max(busy, over);
        return threshold > since.Song || over > since.Clock;
    }

    private static void MergeBlock(Span<uint> dst, uint bits, int from, int first)
    {
        bits >>= from & 31;
        int off = from - first, word = off >> 5, shift = off & 31;
        dst[word] |= bits << shift;
        if (shift != 0 && (bits >> (32 - shift)) != 0) dst[word + 1] |= bits >> (32 - shift);
    }

    private static void MarkRange(Span<uint> bits, int lo, int hi)
    {
        int w0 = lo >> 5, w1 = hi >> 5;
        uint firstMask = ~0u << (lo & 31);
        uint lastMask = ~0u >> (31 - (hi & 31));
        if (w0 == w1) { bits[w0] |= firstMask & lastMask; return; }
        bits[w0] |= firstMask;
        for (int w = w0 + 1; w < w1; w++) bits[w] = ~0u;
        bits[w1] |= lastMask;
    }

    private static void Mark(Span<uint> dirty, int bit) => dirty[bit >> 5] |= 1u << bit;
}
