using System.Collections.Generic;
using ADOFAI;
using UnityEngine;

namespace Potato;

internal sealed partial class DecoStore
{
    // A native lookup affects every slot reachable through subsequent depth moves.
    // Only explicit native requests and invalidated assets can retire a component.
    private sealed class Group
    {
        internal bool Required, Images, Rows;
        internal int Barrier = -1;
    }

    // Native images and the batch runs around them take turns in the queues above FirstLayer. What stock draws before the images
    // of a depth goes below: particles, the screen copy for its blended images, and floor objects at FirstLayer itself.
    // A mask starts and ends in front of everything at the depths of its ends.
    internal const int MaskQueue = 2501, ParticleQueue = 2502, CopyQueue = 2503, FirstLayer = 2504, LastLayer = 2999;
    // Images whose own material can take one of these queues, and images with a blend mode. Both by source, native or not.
    private bool[] layered, blending;
    private int[] layers;

    internal bool Blends(int id) => blending != null && blending[id];

    internal int Queue(int id) => layers == null || layers[id] == 0 ? 3000 : FirstLayer + layers[id];

    private Group[] groups;
    internal Dictionary<int, HashSet<int>> Slots { get; private set; }
    internal int Publications { get; private set; }

    internal static long MemberKey(int id, int slot) => ((long)slot << 32) | (uint)id;

    private int[] ties;

    // Unity orders equal depths by the low 12 bits of the material instance ID, lowest first. IDs count
    // down as stock creates the rows: 76 per image row, 40 per text row, 36 per particle row, 652 per tile,
    // 644 per planet and 4 per new image file.
    // Stock's first ID changes with each session and reload, evenly over all values. Likely picks the order seen most often.
    // The prefab creates a blended row's material before its image loads, 2 below a normal row's place, and the row uses 74.
    internal int[] Ties => ties ??= RankTies();

    private int[] RankTies()
    {
        var keys = new int[Count];
        var blends = new bool[Count];
        var files = new HashSet<string>(System.StringComparer.Ordinal);
        int offset = 0;
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            var type = e?.eventType;
            bool image = type == LevelEventType.AddDecoration, particle = type == LevelEventType.AddParticle;
            bool blend = image && e.ContainsKey("blendMode") && BlendModeField.Get<DecorationBlendMode>(e) != DecorationBlendMode.None;
            blends[id] = blend;
            if (blend && id == 0) offset = 2;
            if (blend) keys[id] = (4096 - offset) & 4095;
            if ((image || particle) && DecorationImageField.Get<string>(e) is { Length: > 0 } file && files.Add(file) && (blend || id != 0)) offset += 4;
            if (!blend) keys[id] = (4094 - offset) & 4095;
            offset += blend ? 74 : image ? 76 : particle ? 36 : type == LevelEventType.AddText ? 40 :
                type != LevelEventType.AddObject ? 0 : ObjectTypeField.Get<ObjectDecorationType>(e) == ObjectDecorationType.Planet ? 644 : 652;
        }
        Settle(keys, blends);
        return keys;
    }

    // Only rows that share a depth have an order. So each set of rows that depths connect gets a first ID of its own. One for the
    // whole chart would give a few depths an order that stock seldom shows, because it suits the many rows of another.
    private void Settle(int[] keys, bool[] blends)
    {
        var parent = new int[Count];
        for (int i = 0; i < Count; i++) parent[i] = i;
        int Root(int id)
        {
            while (parent[id] != id) id = parent[id] = parent[parent[id]];
            return id;
        }
        var firsts = new Dictionary<int, int>();
        var depths = new Dictionary<int, List<int>>();
        void Meet(int key, int id)
        {
            if (firsts.TryAdd(key, id)) return;
            int first = firsts[key];
            parent[Root(id)] = Root(first);
            if (!depths.TryGetValue(key, out var rows)) depths.Add(key, rows = new() { first });
            rows.Add(id);
        }
        // Blended rows are drawn after all others of their depth.
        int Key(int slot, int id) => slot * 2 + (blends[id] ? 1 : 0);
        // Text and particles tie with no image.
        bool Ties(int id) => states[id].Source?.eventType is LevelEventType.AddDecoration or LevelEventType.AddObject;
        for (int id = 0; id < Count; id++)
        {
            if (!Ties(id)) continue;
            var e = states[id].Source;
            // Slots has the first depth of every row.
            if (Slots == null) Meet(Key(Slot(DepthField.Get<int>(e)), id), id);
            // Objects that take the order of their tile tie with the others there, whatever their own depths are.
            if (e.eventType == LevelEventType.AddObject && SyncFloorDepthField.Get<bool>(e)) Meet(~e.floor, id);
        }
        if (Slots != null) foreach (var slot in Slots) foreach (int id in slot.Value) if (Ties(id)) Meet(Key(slot.Key, id), id);

        var joined = new Dictionary<int, List<int[]>>();
        foreach (var rows in depths.Values)
        {
            var ids = rows.ToArray();
            System.Array.Sort(ids);
            int root = Root(ids[0]);
            if (!joined.TryGetValue(root, out var list)) joined.Add(root, list = new());
            list.Add(ids);
        }
        var shifts = new Dictionary<int, int>();
        var cost = new long[Half + 1];
        foreach (var pair in joined) shifts.Add(pair.Key, Likely(keys, pair.Value, cost));
        for (int id = 0; id < Count; id++)
        {
            int member = id;
            // The others follow the images of their first depth.
            if (!Ties(id) && (states[id].Source is not { } e || !firsts.TryGetValue(Key(Slot(DepthField.Get<int>(e)), id), out member))) continue;
            if (shifts.TryGetValue(Root(member), out int shift)) keys[id] = (keys[id] + shift) & 4095;
        }
    }

    private const int Half = 2048;

    // A pair of one depth is in the wrong order for the first IDs that put the wrap between its rows. Close rows seldom are, and
    // they tend to belong together, so a pair counts by how rarely stock parts it. Each row looks at the last rows of its depth.
    private static int Likely(int[] keys, List<int[]> sets, long[] cost)
    {
        const int Reach = 64;
        System.Array.Clear(cost, 0, cost.Length);
        foreach (var ids in sets)
            for (int n = 1; n < ids.Length; n++)
            {
                int key = keys[ids[n]];
                for (int i = n - 1; i >= 0 && i >= n - Reach; i--)
                {
                    // IDs count down: the shifts from one key's wrap up to the other's part them.
                    int last = keys[ids[i]], gap = (last - key) & 4095, from = gap < Half ? last : key;
                    if (gap > Half) gap = 4096 - gap;
                    if (gap == 0 || gap == Half) continue;
                    int begin = ((4096 - from) & 4095) >> 1, end = begin + (gap >> 1), weight = Half - gap;
                    cost[begin] += weight;
                    if (end <= Half) cost[end] -= weight;
                    else { cost[Half] -= weight; cost[0] += weight; cost[end - Half] -= weight; }
                }
            }
        long sum = 0, best = long.MaxValue;
        int shift = 0;
        for (int i = 0; i < Half; i++)
        {
            sum += cost[i];
            if (sum < best) (best, shift) = (sum, i * 2);
        }
        return shift;
    }

    // The lowest key is on top. Unity draws the blended rows of a depth after all normal ones, whatever their IDs are.
    // shortcut: on equal 12 bits the later row wins in stock, until it is re-enabled. Only blended rows follow that,
    // because Release43 pins the earlier row for normal ones. Use ~id for every row once that test changes.
    internal long TopKey(int id)
    {
        bool blend = states[id].Blend != DecorationBlendMode.None;
        return (blend ? 0 : 1L << 44) | (4095L - Ties[id]) << 32 | (uint)(blend ? ~id : id);
    }

    private readonly struct Interval
    {
        internal readonly int Id;
        internal readonly double Start, End;
        internal Interval(int id, double start, double end) => (Id, Start, End) = (id, start, end);
    }

    private static bool FreeOrder => given is { } known ? known.FreeOrder : Persistence.forceVisualSettings || GCS.practiceMode;

    private static bool NormalSpeed(bool scene) => given is { } known ? known.NormalSpeed : scnGame.instance?.levelData?.pitch == 100 &&
        (!scene || !GCS.speedTrialMode && GCS.currentSpeedTrial == 1 &&
            (!ADOBase.isLevelEditor || ADOBase.editor.playbackSpeed == 1));

    private static bool Planet(LevelEvent e) =>
        e.eventType == LevelEventType.AddObject && ObjectTypeField.Get<ObjectDecorationType>(e) == ObjectDecorationType.Planet;

    // Full-quality scheduled moves run in start-time order during playback and scrub.
    // Keep easing and interrupted lanes potentially drawable through the latest
    // possible completion. Equal-time boundaries overlap, independent of tie order.
    private Dictionary<int, List<Interval>> Windows(Manifest manifest, bool[] inert, bool[] blended, HashSet<int> crowded)
    {
        if (manifest.Timeline.Count == 0 || manager is not null && FreeOrder) return null;
        bool mixed = false;
        for (int i = 0; i < Count; i++) if (!inert[i] && Reasons[i] != Reject.None) { mixed = true; break; }
        if (!mixed) return null;
        var windows = new Dictionary<int, List<Interval>>();
        var slot = new int[Count];
        var start = new double[Count];
        var zero = new double[Count];
        var clear = new double[Count];
        var gone = new double[Count];
        const double Never = double.PositiveInfinity;
        // A seek just before the unscaled end can restart the entire tween.
        // Use this tighter bound only at ordinary, fixed 1x pitch.
        bool normal = NormalSpeed(manager is not null);
        var unknown = new bool[Count];
        for (int id = 0; id < Count; id++)
        {
            var e = states[id].Source;
            // The game switches a hidden planet off as a whole, with its particles. Its size and opacity prove nothing.
            bool planet = Reasons[id] == Reject.Object && Planet(e);
            unknown[id] = Reasons[id] != Reject.None && !planet;
            slot[id] = Slot(DepthField.Get<int>(e));
            start[id] = double.NegativeInfinity;
            var size = ScaleField.Get<Vector2>(e);
            zero[id] = !planet && (size.x == 0 || size.y == 0) ? start[id] : Never;
            clear[id] = !planet && OpacityField.Get<float>(e) == 0 ? start[id] : Never;
            gone[id] = e.visible ? Never : start[id];
        }
        void Add(int id, int key, double from, double to)
        {
            if (inert[id]) return;
            if (blended[id] && !crowded.Contains(key)) key |= BlendSlot;
            if (!windows.TryGetValue(key, out var list)) windows.Add(key, list = new());
            list.Add(new Interval(id, from, to));
        }
        void End(int id, double time)
        {
            double end = System.Math.Min(System.Math.Min(time, gone[id]), System.Math.Min(zero[id], clear[id]));
            if (start[id] < end) Add(id, slot[id], start[id], end);
        }
        int budget = 1_000_000;
        foreach (var (time, floor, _, source, duration) in manifest.Timeline)
        {
            var (e, native, depth) = manifest.Entries[source];
            bool scale = ScaleField.Used(e), opacity = OpacityField.Used(e), show = VisibleField.Used(e), mask = MaskingTypeField.Used(e);
            if (!scale && !opacity && !show && !mask && !depth.HasValue) continue;
            double complete = duration == 0 ? time : normal && duration > 0 ? time + duration * 2.001 + .01 : Never;
            var size = ScaleField.Get<Vector2>(e);
            bool hidden = size.x == 0 || size.y == 0;
            bool transparent = OpacityField.Get<float>(e) == 0;
            bool uncertain = native || floor == 0 || time <= 0 || e.GetBool("minVfxOnly");
            var ids = Resolve(TagField.Get<string>(e));
            if ((budget -= ids.Length) < 0) return null;
            foreach (int id in ids)
            {
                if (unknown[id]) continue;
                if (uncertain) { unknown[id] = true; continue; }
                var next = depth.HasValue ? Slot(depth.Value) : slot[id];
                End(id, time);
                bool planet = Reasons[id] != Reject.None;
                if (scale && !planet) zero[id] = hidden ? complete : Never;
                if (opacity && !planet) clear[id] = transparent ? (clear[id] <= time ? time : complete) : Never;
                if (show) gone[id] = VisibleField.Get<bool>(e) ? Never : time;
                // Stock's mask switch shows a hidden image.
                if (mask) gone[id] = Never;
                slot[id] = next;
                start[id] = time;
            }
        }
        for (int id = 0; id < Count; id++) if (!unknown[id]) End(id, double.PositiveInfinity);
        foreach (var pair in Slots)
            foreach (int id in pair.Value)
                if (unknown[id]) Add(id, pair.Key, double.NegativeInfinity, double.PositiveInfinity);
        return windows;
    }

    // Beyond the bits of Slot.
    private const int BlendSlot = 1 << 17;

    // Unity copies the screen before the images and objects of a depth and draws the blended rows after them,
    // so blended rows do not tie with those. A planet brings its own particles, so they tie at its depth.
    // The particle and text rows are inert here: NativeOrder draws them before and after all of these.
    // So is a planet that keeps the order of its prefab.
    private HashSet<int> Crowded(bool[] inert, bool[] blended)
    {
        var crowded = new HashSet<int>();
        foreach (var slot in Slots)
        {
            foreach (int id in slot.Value)
            {
                if (inert[id] || blended[id]) continue;
                if (!Planet(states[id].Source)) continue;
                crowded.Add(slot.Key);
                break;
            }
        }
        return crowded;
    }

    // A planet that shows only for a while, and the images of its depth that show with it. Those stay native, and all other rows of the
    // depth may join the batch. While the planet shows, stock's queue orders them with it. Otherwise they lie in their layers.
    private sealed class Guest
    {
        internal int Id;
        internal HashSet<int> Hosts;
    }

    private Guest[] guests;

    private Guest[] Guests(Dictionary<int, List<Interval>> windows, bool[] inert, bool[] blended)
    {
        const int Limit = 64;
        if (layered == null) return null;
        var visits = new Dictionary<int, List<(int Slot, Interval Shown)>>();
        foreach (var pair in windows)
            foreach (var shown in pair.Value)
            {
                if (Reasons[shown.Id] != Reject.Object || states[shown.Id].Source.visible || !Planet(states[shown.Id].Source)) continue;
                if (!visits.TryGetValue(shown.Id, out var list)) visits.Add(shown.Id, list = new());
                list.Add((pair.Key, shown));
            }
        if (visits.Count is 0 or > Limit) return null;
        var found = new List<Guest>();
        foreach (var visit in visits)
        {
            var hosts = new HashSet<int>();
            bool fits = true;
            foreach (var (slot, shown) in visit.Value)
            {
                fits &= !double.IsNegativeInfinity(shown.Start);
                if (!fits) break;
                foreach (var other in windows[slot])
                {
                    if (visits.ContainsKey(other.Id) || other.Start > shown.End || shown.Start > other.End) continue;
                    fits &= layered[other.Id] && !blended[other.Id];
                    hosts.Add(other.Id);
                }
            }
            // At another depth the queue of the planet would lift an image over the batch.
            if (fits)
                foreach (var pair in windows)
                    foreach (var other in pair.Value)
                    {
                        if (!hosts.Contains(other.Id)) continue;
                        foreach (var (slot, shown) in visit.Value)
                            fits &= slot == pair.Key || other.Start > shown.End || shown.Start > other.End;
                    }
            if (fits) found.Add(new Guest { Id = visit.Key, Hosts = hosts });
        }
        foreach (var guest in found)
        {
            inert[guest.Id] = true;
            foreach (int id in guest.Hosts) RejectRow(id, Reject.MixedSlot, guest.Id);
        }
        return found.Count == 0 ? null : found.ToArray();
    }

    private void Connect(bool[] inert, bool[] blended, bool[] independentScale, HashSet<long> drawable, Manifest manifest)
    {
        var parent = new int[Count];
        for (int i = 0; i < Count; i++) parent[i] = i;
        int Root(int id)
        {
            while (parent[id] != id) id = parent[id] = parent[parent[id]];
            return id;
        }
        var crowded = Crowded(inert, blended);
        var windows = Windows(manifest, inert, blended, crowded);
        guests = windows == null ? null : Guests(windows, inert, blended);
        if (windows != null)
        {
            foreach (var list in windows.Values)
            {
                if (guests != null) list.RemoveAll(w => inert[w.Id]);
                if (list.Count == 0) continue;
                list.Sort((a, b) => a.Start.CompareTo(b.Start));
                var last = list[0];
                for (int i = 1; i < list.Count; i++)
                {
                    var next = list[i];
                    if (next.Start <= last.End) parent[Root(next.Id)] = Root(last.Id);
                    if (next.End > last.End) last = next;
                }
            }
        }
        else foreach (var slot in Slots)
        {
            int normal = -1, last = -1;
            foreach (int id in slot.Value)
            {
                if (inert[id]) continue;
                // Every entrance sets both scale lanes to zero immediately. No writer
                // can restore either lane without simultaneously leaving this slot.
                if (Reasons[id] == Reject.None && !independentScale[id] &&
                    !drawable.Contains(MemberKey(id, slot.Key))) continue;
                ref int first = ref blended[id] && !crowded.Contains(slot.Key) ? ref last : ref normal;
                if (first < 0) first = id;
                else parent[Root(id)] = Root(first);
            }
        }
        groups = new Group[Count];
        for (int id = 0; id < Count; id++)
            if (!inert[id]) groups[id] = groups[Root(id)] ??= new Group();
    }

    internal bool[] CloseSlots()
    {
        var eligible = new bool[Count];
        for (int id = 0; id < Count; id++)
            if (Reasons[id] != Reject.None && layered?[id] != true && groups[id] is { Barrier: -1 } group) group.Barrier = id;
        Arrange();
        for (int id = 0; id < Count; id++)
        {
            if (Reasons[id] != Reject.None) continue;
            if (groups[id] is { Barrier: >= 0 } group) RejectRow(id, Reject.MixedSlot, group.Barrier);
            else eligible[id] = true;
        }
        return eligible;
    }

    // Gives each native image of a group that also has virtual rows the lowest layer above everything that lies under it at any
    // of its depths. Native images without a virtual row between them share a layer.
    private void Arrange()
    {
        layers = null;
        if (layered == null) return;
        foreach (var group in groups) if (group != null) group.Images = group.Rows = false;
        for (int id = 0; id < Count; id++)
        {
            if (groups[id] is not { Barrier: -1 } group) continue;
            if (Reasons[id] == Reject.None) group.Rows = true;
            else group.Images = true;
        }
        bool any, closed;
        do
        {
            any = closed = false;
            foreach (var slot in Slots)
            {
                int copy = -1;
                foreach (int id in slot.Value) if (Copies(id)) { copy = id; break; }
                foreach (int id in slot.Value)
                {
                    if (groups[id] is not { Barrier: -1, Images: true, Rows: true } group) continue;
                    any = true;
                    if (copy < 0) continue;
                    group.Barrier = copy;
                    closed = true;
                }
            }
        }
        while (closed);
        if (!any) return;
        layers = new int[Count];
        for (int id = 0; id < Count; id++) if (Reasons[id] != Reject.None && groups[id] is { Barrier: -1, Images: true, Rows: true }) layers[id] = -1;
        var places = new Dictionary<int, List<int>>();
        foreach (var slot in Slots)
        {
            any = false;
            foreach (int id in slot.Value) any |= layers[id] != 0;
            if (!any) continue;
            foreach (int id in slot.Value)
            {
                if (layers[id] == 0 && !Batched(id)) continue;
                if (!places.TryGetValue(id, out var list)) places.Add(id, list = new());
                list.Add(slot.Key);
            }
        }
        var order = new List<int>(places.Keys);
        order.Sort((a, b) => TopKey(b).CompareTo(TopKey(a)));
        var tops = new Dictionary<int, (int Layer, bool Image)>();
        foreach (int id in order)
        {
            if (layers[id] == 0)
            {
                foreach (int slot in places[id])
                    if (!tops.TryGetValue(slot, out var top)) tops.Add(slot, (1, false));
                    else if (top.Image) tops[slot] = (top.Layer + 1, false);
                continue;
            }
            int layer = 1;
            foreach (int slot in places[id])
                if (tops.TryGetValue(slot, out var top)) layer = System.Math.Max(layer, top.Image ? top.Layer : top.Layer + 1);
            foreach (int slot in places[id]) tops[slot] = (layer, true);
            layers[id] = layer;
            if (layer > LastLayer - FirstLayer && groups[id].Barrier < 0) groups[id].Barrier = id;
        }
        for (int id = 0; id < Count; id++) if (layers[id] != 0 && groups[id].Barrier >= 0) layers[id] = 0;
    }

    // A native blended image copies the screen at queue 3000, before all images of its depth, so these must stay there as well.
    private bool Copies(int id) => blending[id] && groups[id] is { } group && (Reasons[id] != Reject.None || group.Barrier >= 0);

    // A virtual row that the batch draws among the normal images of its depth.
    private bool Batched(int id) => Reasons[id] == Reject.None && groups[id] is { Barrier: -1 } && !blending[id];

    // The layers of a page's members, given from the bottom to the top. Null when no native image needs a place among them.
    internal int[] Layers(int slot, int[] members)
    {
        if (layers == null) return null;
        var images = new List<int>();
        foreach (int id in Slots[slot]) if (layers[id] != 0) images.Add(id);
        if (images.Count == 0) return null;
        images.Sort((a, b) => TopKey(b).CompareTo(TopKey(a)));
        var result = new int[members.Length];
        for (int i = 0, next = 0, layer = 1; i < members.Length; i++)
        {
            while (next < images.Count && TopKey(images[next]) > TopKey(members[i])) layer = layers[images[next++]] + 1;
            // Blended rows are drawn after all others of their depth.
            if (!blending[members[i]]) result[i] = layer;
        }
        return result;
    }

    // A group without virtual rows needs no layers, and a blended image that becomes native cannot stay beside any.
    private void Flatten()
    {
        if (layers == null) return;
        foreach (var slot in Slots)
        {
            bool copies = false;
            foreach (int id in slot.Value) copies |= blending[id] && groups[id] is { Required: true };
            if (!copies) continue;
            foreach (int id in slot.Value) if (layers[id] != 0) groups[id].Required = true;
        }
        for (int id = 0; id < Count; id++)
        {
            if (layers[id] == 0 || groups[id] is not { Required: true }) continue;
            layers[id] = 0;
            Place(id, 3000);
        }
    }

    private void PublishGroups(bool replay = true)
    {
        Flatten();
        HashSet<string> changed = null;
        for (int id = 0; id < Count; id++)
        {
            var group = groups[id];
            if (group == null || !group.Required || states[id].Native is not null) continue;
            groups[id] = null;
            var native = CreateNative(id, replay, true);
            RejectRow(id, replay ? Reject.Lookup : Reject.Reload);
            Publications++;
            (changed ??= new HashSet<string>()).UnionWith(native.tags);
        }
        if (changed != null) SortNatives(changed);
    }

    // Repeated middle inserts would be quadratic.
    private void SortNatives(HashSet<string> changed)
    {
        var all = manager.allDecorations;
        all.Clear();
        for (int id = 0; id < Count; id++)
            if (states[id].Native is { } d)
            {
                d.pivotTrans.SetSiblingIndex(all.Count);
                all.Add(d);
            }
        foreach (var tag in changed)
        {
            var list = manager.taggedDecorations[tag];
            list.Clear();
            foreach (int id in tags[tag])
                if (states[id].Native is not null) list.Add(states[id].Native);
        }
    }
}
