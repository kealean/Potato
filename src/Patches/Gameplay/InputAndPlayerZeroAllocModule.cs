using System;
using System.Collections.Generic;
using E = System.Linq.Expressions.Expression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using SkyHook;
using UnityEngine;
using UnityEngine.SceneManagement;
using static Potato.GameplayIL;

namespace Potato;

public static class DownKeysExpiryHelper
{
    internal static void Prepare() => _ = Reverse<AnyKeyCode>.Run;

    public static int Expire<TKey>(Dictionary<TKey, float> times, float now, List<TKey> scratch)
    {
        scratch.Clear();
        if (times.Count == 0) return 0;
        var reverse = Reverse<TKey>.Run;
        if (reverse != null && ReferenceEquals(times.Comparer, EqualityComparer<TKey>.Default)) return reverse(times, now);
        foreach (var pair in times)
            if (now - pair.Value >= 0.5f) scratch.Add(pair.Key);
        int count = scratch.Count;
        for (int i = count - 1; i >= 0; --i) times.Remove(scratch[i]);
        scratch.Clear();
        return count;
    }

    // Verify Mono's one-based buckets, tombstones, free list and version policy before using slot removal.
    private static bool MonoLayout()
    {
        if (Type.GetType("Mono.Runtime") == null) return false;
        var probe = new Dictionary<int, float> { [0] = 1, [1] = 1 };
        object Read(string name) => probe.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(probe);
        if (Read("_buckets") is not int[] buckets || buckets.Length < 3 || buckets[0] != 1 || buckets[1] != 2 ||
            Read("_entries") is not Array entries || entries.Length != buckets.Length || Read("_freeList") is not -1) return false;
        probe.Add(buckets.Length, 1);
        if (buckets[0] != 3 || Read("_version") is not int version) return false;
        probe.Remove(buckets.Length);
        if (buckets[0] != 1) return false;
        probe.Remove(0);
        probe.Remove(1);
        var slot = entries.GetValue(1);
        return buckets[0] == 0 && buckets[1] == 0 && Read("_count") is 3 && Read("_freeCount") is 3 &&
            Read("_freeList") is 1 && Equals(Read("_version"), version + 3) &&
            slot.GetType().GetField("hashCode")?.GetValue(slot) is -1 && slot.GetType().GetField("next")?.GetValue(slot) is 0;
    }

    private static class Reverse<TKey>
    {
        internal static readonly Func<Dictionary<TKey, float>, float, int> Run = Compile();

        private static Func<Dictionary<TKey, float>, float, int> Compile()
        {
            if (typeof(TKey) != typeof(int) && typeof(TKey) != typeof(AnyKeyCode)) return null;
            var type = typeof(Dictionary<TKey, float>);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var entries = type.GetField("_entries", flags);
            var count = type.GetField("_count", flags);
            var entry = entries?.FieldType.GetElementType();
            if (count?.FieldType != typeof(int) ||
                entry?.GetField("hashCode")?.FieldType != typeof(int) ||
                entry.GetField("key")?.FieldType != typeof(TKey) || entry.GetField("value")?.FieldType != typeof(float))
                return null;
            try
            {
                if (!MonoLayout()) return null;
                var times = E.Parameter(type);
                var now = E.Parameter(typeof(float));
                var i = E.Variable(typeof(int));
                var removed = E.Variable(typeof(int));
                var array = E.Variable(entries.FieldType);
                var slot = E.ArrayAccess(array, i);
                var hash = E.Field(slot, "hashCode");
                var key = E.Field(slot, "key");
                var next = E.Field(slot, "next");
                var buckets = E.Variable(typeof(int[]));
                var length = E.ArrayLength(buckets);
                var bucket = E.Variable(typeof(int));
                var head = E.ArrayAccess(buckets, bucket);
                var free = E.Field(times, "_freeList");
                var one = E.Constant(1);
                E direct = E.Equal(head, E.Add(i, one));
                E clear = E.Empty();
                if (typeof(TKey) == typeof(AnyKeyCode))
                {
                    var value = E.Field(key, "value");
                    direct = E.AndAlso(direct, E.OrElse(E.TypeIs(value, typeof(KeyCode)),
                        E.OrElse(E.TypeIs(value, typeof(AsyncKeyCode)), E.TypeIs(value, typeof(string)))));
                    clear = E.Assign(key, E.Default(typeof(TKey)));
                }
                // Only unlink a known immutable bucket head. Dictionary.Remove handles collision chains and mod keys.
                var remove = E.Block(
                    E.Assign(bucket, E.Modulo(hash, length)),
                    E.IfThenElse(direct, E.Block(
                        E.Assign(head, E.Add(next, one)),
                        E.Assign(hash, E.Constant(-1)),
                        E.Assign(next, free),
                        clear,
                        E.Assign(free, i),
                        E.PreIncrementAssign(E.Field(times, "_freeCount")),
                        E.PreIncrementAssign(E.Field(times, "_version"))),
                        E.Call(times, "Remove", null, key)),
                    E.PreIncrementAssign(removed));
                var done = E.Label(typeof(int));
                var body = E.Block(new[] { i, removed, array, buckets, bucket },
                    E.Assign(array, E.Field(times, entries)),
                    E.Assign(buckets, E.Field(times, "_buckets")),
                    E.Assign(i, E.Field(times, count)),
                    E.Loop(E.Block(
                        E.IfThen(E.LessThan(E.PreDecrementAssign(i), E.Constant(0)), E.Break(done, removed)),
                        // Subtract before comparing: now - 0.5f can round across the threshold.
                        E.IfThen(E.AndAlso(E.GreaterThanOrEqual(hash, E.Constant(0)),
                            E.GreaterThanOrEqual(E.Subtract(now, E.Field(slot, "value")), E.Constant(0.5f))), remove)), done));
                return E.Lambda<Func<Dictionary<TKey, float>, float, int>>(body, times, now).Compile();
            }
            catch (Exception e) when (e is NotSupportedException || e is MemberAccessException || e is ArgumentException ||
                e is InvalidOperationException)
            {
                return null;
            }
        }
    }
}

public sealed class InputAndPlayerZeroAllocModule : IPotatoModule
{
    public string Id => nameof(InputAndPlayerZeroAllocModule);
    public bool IsEnabled(PotatoSettings settings) => settings.InputAndPlayerZeroAlloc;

    private static readonly Func<object, object, bool> Equality = (Func<object, object, bool>)Delegate.CreateDelegate(
        typeof(Func<object, object, bool>), Method<AnyKeyCode>("DefaultEqualsCriteria", typeof(object), typeof(object)));
    private static readonly Func<KeyCode, ButtonState, bool> UnityCheck = (Func<KeyCode, ButtonState, bool>)Delegate.CreateDelegate(
        typeof(Func<KeyCode, ButtonState, bool>), Method<RDInputType_Keyboard>("CheckKeyState", typeof(KeyCode), typeof(ButtonState)));
    private static readonly Func<KeyLabel, ButtonState, bool> AsyncCheck = (Func<KeyLabel, ButtonState, bool>)Delegate.CreateDelegate(
        typeof(Func<KeyLabel, ButtonState, bool>), Method<RDInputType_AsyncKeyboard>("CheckKeyState", typeof(KeyLabel), typeof(ButtonState)));
    private static ConditionalWeakTable<KeyCode[], Mapping> mappings = new();
    private static bool fastHeld, fastWentDown, fastSpecial, fastAsyncSpecial, fastRelease;

    private static void RefreshInputGuards()
    {
        fastHit = RenderGuard.Exclusive(Method<scrPlayer>("HitInputEvent", typeof(bool), typeof(InputEventState), typeof(bool)));
        fastHeld = RenderGuard.Exclusive(UnityCheck.Method) &&
            RenderGuard.Exclusive(AccessTools.PropertyGetter(typeof(Input), nameof(Input.anyKey))) &&
            RenderGuard.Exclusive(AccessTools.Method(typeof(Input), nameof(Input.GetKey), new[] { typeof(KeyCode) }));
        fastWentDown = RenderGuard.Exclusive(UnityCheck.Method) &&
            RenderGuard.Exclusive(AccessTools.PropertyGetter(typeof(Input), nameof(Input.anyKeyDown))) &&
            RenderGuard.Exclusive(AccessTools.Method(typeof(Input), nameof(Input.GetKeyDown), new[] { typeof(KeyCode) }));
        fastSpecial = fastWentDown &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("CountSpecialInput")) &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("Cancel", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("Left", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("Right", typeof(ButtonState)));
        fastAsyncSpecial = RenderGuard.Exclusive(AsyncCheck.Method) &&
            RenderGuard.Exclusive(Method<RDInputType_AsyncKeyboard>("GetSpecialInput", typeof(List<AsyncKeyCode>))) &&
            RenderGuard.Exclusive(Method<RDInputType_AsyncKeyboard>("Cancel", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_AsyncKeyboard>("Left", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_AsyncKeyboard>("Right", typeof(ButtonState)));
        fastRelease = RenderGuard.Exclusive(HeldKeys) && RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(RDInput), "GetStateKeys")) &&
            RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(RDInput), "GetMain")) &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("Main", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_Keyboard>("MainIgnoreActive", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_AsyncKeyboard>("Main", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_Joystick>("Main", typeof(ButtonState))) &&
            RenderGuard.Exclusive(Method<RDInputType_Mouse>("Main", typeof(ButtonState)));
    }

    public void OnResetCaches()
    {
        mappings = new();
        lastFilterKeys = null;
        lastFilterAllowed = null;
        lastFilterFiltered = null;
        hitboxes = null;
        inputEvents = null;
        introLoaded = null;
        RefreshInputGuards();
    }

    public void Apply(HarmonyLib.Harmony harmony, PotatoContext ctx)
    {
        DownKeysExpiryHelper.Prepare();
        static HarmonyMethod Patch(string name) => new(typeof(InputAndPlayerZeroAllocModule), name);
        var update = Method<scrPlayer>("Simulated_PlayerControl_Update", typeof(long?));
        // Some shipping builds already cache all five delegates.
        if (UncachedActions(PatchProcessor.GetOriginalInstructions(update)).Count != 0)
            harmony.Patch(update, transpiler: Patch(nameof(Actions)));
        harmony.Patch(Method<scrPlayer>("CountValidKeysPressed"), transpiler: Patch(nameof(Expiry)));
        harmony.Patch(Method<scrPlayer>("ValidInputWasReleased"), transpiler: Patch(nameof(Held)));
        hitboxes = null;
        harmony.Patch(Method<scrPlanet>("Update"), transpiler: Patch(nameof(Hitboxes)));
        // The only two methods that give a decoration a hitbox. A finalizer also sees a Setup that threw halfway.
        harmony.Patch(Method<scrDecoration>("Awake"), finalizer: Patch(nameof(FoundHitbox)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scrDecoration), "Setup"), finalizer: Patch(nameof(FoundHitbox)));
        harmony.Patch(Method<scrPlanet>("SwitchChosen", typeof(long?)), transpiler: Patch(nameof(ReviveQuery)));
        harmony.Patch(Method<scrPlayer>("HitInputEvent", typeof(bool), typeof(InputEventState), typeof(bool)),
            prefix: new HarmonyMethod(typeof(InputAndPlayerZeroAllocModule), nameof(NoInputEvent)) { priority = Priority.Last });
        inputEvents = null;
        harmony.Patch(Method<ffxSetInputEventPlus>("Decode", typeof(ADOFAI.LevelEvent)), prefix: Patch(nameof(FoundInputEvent)));
        harmony.Patch(Method<ffxSetInputEventPlus>("StartEffect", typeof(scrPlanet)), prefix: Patch(nameof(FoundInputEvent)));
        harmony.Patch(Method<scrController>("Start_Rewind", typeof(int)), postfix: Patch(nameof(FindInputEvents)));
        if (RenderGuard.Exclusive(AccessTools.PropertyGetter(typeof(ADOBase), nameof(ADOBase.sceneName))))
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            introLoaded = null;
            harmony.Patch(AccessTools.PropertyGetter(typeof(ADOBase), nameof(ADOBase.playerIsOnIntroScene)),
                prefix: Patch(nameof(Intro)));
        }
        harmony.Patch(Method<scrMarginTracker>("GetHitsWithWeights", typeof(HitMargin[])), prefix: Patch(nameof(WeightedHits)));
        harmony.Patch(Method<scrMarginTracker>("GetDeaths"), prefix: Patch(nameof(Deaths)));
        harmony.Patch(Method<scrController>("Start_Rewind", typeof(int)), postfix: Patch(nameof(ReserveMargins)));
        foreach (var name in new[] { nameof(HitMarginHelper.IsPlayerHitMargin), nameof(HitMarginHelper.IsPerfect),
                     nameof(HitMarginHelper.IsCounted), nameof(HitMarginHelper.IsFail) })
            harmony.Patch(AccessTools.DeclaredMethod(typeof(HitMarginHelper), name), transpiler: Patch(nameof(MarginTests)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(HitMarginHelper), nameof(HitMarginHelper.ToXScore)),
            prefix: Patch(nameof(FastXScore)));
        harmony.Patch(Method<scrController>("ProcessKeyInputs", typeof(long)), transpiler: Patch(nameof(Players)));
        if (RenderGuard.Exclusive(Method<scrPlayerManager>("GetEnumerator")))
            foreach (string name in new[] { "Update", "PlayerControl_Update" })
                harmony.Patch(Method<scrController>(name), transpiler: Patch(nameof(PlayerLoops)));
        harmony.Patch(Method<RDInputType_Keyboard>("CheckAnyKeyState", typeof(KeyCode[]), typeof(ButtonState)), prefix: Patch(nameof(AnyUnity)));
        harmony.Patch(Method<RDInputType_AsyncKeyboard>("CheckAnyKeyState", typeof(KeyLabel[]), typeof(ButtonState)), prefix: Patch(nameof(AnyAsync)));
        RefreshInputGuards();
        harmony.Patch(Method<RDInputType_Keyboard>("CountSpecialInput"),
            prefix: fastSpecial ? Patch(nameof(NoSpecialDown)) : null, transpiler: Patch(nameof(Special)));
        harmony.Patch(Method<RDInputType_AsyncKeyboard>("GetSpecialInput", typeof(List<AsyncKeyCode>)), prefix: Patch(nameof(NoSpecialAsync)), transpiler: Patch(nameof(Special)));
        harmony.Patch(Method<RDInputType_Keyboard>("MainIgnoreActive", typeof(ButtonState)), transpiler: Patch(nameof(Keys)));
        harmony.Patch(Method<RDInputType_AsyncKeyboard>("Main", typeof(ButtonState)), transpiler: Patch(nameof(Keys)));
        var joystick = Method<RDInputType_Joystick>("Main", typeof(ButtonState));
        if (RenderGuard.Exclusive(joystick))
            harmony.Patch(joystick, prefix: Patch(nameof(NoJoystick)), transpiler: Patch(nameof(JoystickKeys)));
        RewiredOpt.Install(harmony);
    }

    private static void ReserveMargins(scrController __instance)
    {
        if (VirtualTileRuntime.Active || !__instance.gameworld || ADOBase.lm?.listFloors is not { Count: > 0 } floors) return;
        foreach (var tracker in scrMistakesManager.marginTrackers)
            if (tracker.hitMargins.Capacity < floors.Count) tracker.hitMargins.Capacity = floors.Count;
    }

    private static bool? introLoaded;
    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        if (mode == LoadSceneMode.Single) introLoaded = scene.name == "scnIntro";
        else if (scene.name == "scnIntro") introLoaded = true;
    }
    private static void OnSceneUnloaded(Scene scene)
    {
        if (scene.name == "scnIntro") introLoaded = null;
    }

    // Hit reads the scene name twice. Let stock resolve loading/additive scenes if the intro exists.
    private static bool Intro(ref bool __result)
    {
        if (introLoaded ??= SceneManager.GetSceneByName("scnIntro").IsValid()) return true;
        __result = false;
        return false;
    }

    // Null until the next start or hit scans the scene. Stays true from the first Set Input Event on.
    private static bool? inputEvents;
    private static bool fastHit;
    private static void FoundInputEvent() => inputEvents = true;
    private static bool HasInputEvents() => inputEvents ??= UnityEngine.Object.FindAnyObjectByType<ffxSetInputEventPlus>(FindObjectsInactive.Include);

    // The scan would otherwise lengthen the frame of the first hit.
    private static void FindInputEvents() => HasInputEvents();

    // Without such an event the original asks for some 40 keys and then returns true, as it does for auto.
    private static bool NoInputEvent(bool __0, ref bool __result)
    {
        if (!__0 && !fastHit) return true;
        if (!__0 && HasInputEvents()) return true;
        __result = true;
        return false;
    }

    // Unity Mono allocates in Enumerable.Contains on these short enum arrays.
    private static IEnumerable<CodeInstruction> MarginTests(IEnumerable<CodeInstruction> instructions)
    {
        var code = new List<CodeInstruction>(instructions);
        Func<IEnumerable<HitMargin>, HitMargin, bool> contains = System.Linq.Enumerable.Contains;
        for (int i = 2; i < code.Count; i++)
            if (code[i].Calls(contains.Method) && code[i - 1].IsLdarg(0) && code[i - 2].opcode == OpCodes.Ldsfld &&
                code[i - 2].operand is FieldInfo field && field.FieldType == typeof(HitMargin[]))
                code[i].operand = Method<InputAndPlayerZeroAllocModule>(nameof(HasMargin), typeof(HitMargin[]), typeof(HitMargin));
        return code;
    }

    internal static bool HasMargin(HitMargin[] margins, HitMargin target)
    {
        foreach (var margin in margins) if (margin == target) return true;
        return false;
    }

    private static IEnumerable<CodeInstruction> Hitboxes(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.operand is MethodInfo m && m.DeclaringType == typeof(Physics2D) &&
                m.Name == nameof(Physics2D.OverlapCircleAll) && m.GetParameters().Length == 3)
                op.operand = AccessTools.Method(typeof(InputAndPlayerZeroAllocModule), nameof(Overlaps));
            yield return op;
        }
    }

    // Null until the next query scans the scene.
    private static bool? hitboxes;

    private static void FoundHitbox(scrDecoration __instance)
    {
        if (__instance.useHitbox) hitboxes = true;
    }

    private static bool AnyHitbox()
    {
        foreach (var d in UnityEngine.Object.FindObjectsByType<scrDecoration>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (d.useHitbox) return true;
        return false;
    }

    private static Collider2D[] Overlaps(Vector2 point, float radius, int mask)
    {
        // The query first syncs every moved collider, and the planets move each frame. Stock ignores all hits without a hitbox.
        if (!(hitboxes ??= AnyHitbox())) return Array.Empty<Collider2D>();
        // Preserve the ordered snapshot for hitbox actions that can change the scene.
        return Physics2D.OverlapCircle(point, radius, mask) ?
            Physics2D.OverlapCircleAll(point, radius, mask) : Array.Empty<Collider2D>();
    }

    private static IEnumerable<CodeInstruction> ReviveQuery(IEnumerable<CodeInstruction> instructions)
    {
        var query = Method<Physics2D>(nameof(Physics2D.OverlapCircleAll), typeof(Vector2), typeof(float));
        foreach (var op in instructions)
        {
            if (op.Calls(query)) op.operand = AccessTools.Method(typeof(InputAndPlayerZeroAllocModule), nameof(ReviveOverlaps));
            yield return op;
        }
    }

    private static Collider2D[] ReviveOverlaps(Vector2 point, float radius)
    {
        // SwitchChosen only examines revive bubbles, and only co-op puts a player in one.
        if (!scrController.coopMode) return Array.Empty<Collider2D>();
        // Keep the ordered snapshot for Pop and nested hits.
        using var hits = ScratchList<Collider2D>.Rent();
        var filter = new ContactFilter2D { useTriggers = Physics2D.queriesHitTriggers };
        filter.SetLayerMask(Physics2D.DefaultRaycastLayers);
        Physics2D.OverlapCircle(point, radius, filter, hits.Value);
        foreach (var hit in hits.Value)
            if (hit.gameObject.CompareTag("ReviveBubble")) return Physics2D.OverlapCircleAll(point, radius);
        return Array.Empty<Collider2D>();
    }

    // Only replace local foreach cursors; keep the original finally blocks and nested loops.
    private sealed class Cursor : IEnumerator<scrPlayer>
    {
        internal scrPlayer[] players;
        private int index = -1;
        public scrPlayer Current => players[index];
        object System.Collections.IEnumerator.Current => Current;
        public bool MoveNext() => ++index < players.Length;
        public void Reset() => index = -1;
        public void Dispose() { players = null; Reset(); }
    }

    private static readonly Cursor cursor = new();
    private static IEnumerator<scrPlayer> Enumerate(scrPlayerManager manager)
    {
        if (cursor.players != null || !LevelLifecycle.MainThread) return manager.GetEnumerator();
        cursor.players = manager.players;
        return cursor;
    }

    private static IEnumerable<CodeInstruction> PlayerLoops(IEnumerable<CodeInstruction> instructions)
    {
        var get = Method<scrPlayerManager>("GetEnumerator");
        foreach (var op in instructions)
        {
            if (op.Calls(get))
            {
                op.opcode = OpCodes.Call;
                op.operand = AccessTools.Method(typeof(InputAndPlayerZeroAllocModule), nameof(Enumerate));
            }
            yield return op;
        }
    }

    private static readonly double[] MarginWeights = BuildMarginWeights();
    private static readonly int XScoresCount = HitMarginHelper.HitMarginXScores.Count;
    private static readonly int[] XScores = BuildXScores();

    private static double[] BuildMarginWeights()
    {
        int max = 0;
        foreach (var kv in HitMarginHelper.PlayerHitMarginWeights)
            if ((int)kv.Key > max) max = (int)kv.Key;
        var table = new double[max + 1];
        foreach (var kv in HitMarginHelper.PlayerHitMarginWeights)
            if ((int)kv.Key >= 0) table[(int)kv.Key] = kv.Value;
        return table;
    }

    private static int[] BuildXScores()
    {
        var src = HitMarginHelper.HitMarginXScores;
        int max = 0;
        foreach (var kv in src)
            if ((int)kv.Key > max) max = (int)kv.Key;
        var table = new int[max + 1];
        foreach (var kv in src)
            if ((int)kv.Key >= 0) table[(int)kv.Key] = kv.Value;
        return table;
    }

    private static bool FastXScore(HitMargin __0, ref int __result)
    {
        int index = (int)__0;
        if ((uint)index < (uint)XScores.Length && HitMarginHelper.HitMarginXScores.Count == XScoresCount)
        {
            __result = XScores[index];
            return false;
        }
        return true;
    }

    // CalculatePercentAcc runs after each hit. Preserve the caller's order and repeated margins.
    private static bool WeightedHits(scrMarginTracker __instance, HitMargin[] __0, ref double __result)
    {
        if (__0 == null) return true;
        double total = 0;
        var counts = __instance.hitMarginsCount;
        var weights = MarginWeights;
        foreach (var margin in __0)
        {
            int idx = (int)margin;
            double weight = (uint)idx < (uint)weights.Length ? weights[idx] :
                (HitMarginHelper.PlayerHitMarginWeights.TryGetValue(margin, out double w) ? w : 0d);
            total += counts[idx] * weight;
        }
        __result = total;
        return false;
    }

    private static bool Deaths(scrMarginTracker __instance, ref int __result)
    {
        __result = __instance.GetHits(HitMarginHelper.FailHitMargins);
        return false;
    }

    private static List<int> UncachedActions(List<CodeInstruction> c)
    {
        var sites = new List<int>();
        foreach (string name in new[] { "CheckPostHoldFail", "OttoHoldHit", "HitHoldFloorsIfStartedAtHold", "CheckPreHoldFail", "UpdateHoldKeys" })
        {
            var method = Method<scrPlayer>(name, typeof(long?));
            var field = AccessTools.Field(typeof(scrPlayer), name + "Action");
            int i = c.FindIndex(op => op.opcode == OpCodes.Ldftn && Equals(op.operand, method));
            Require(i > 0 && field.FieldType == typeof(Action<long?>) && c[i - 1].IsLdarg(0) &&
                    c[i + 1].operand is ConstructorInfo ctor && ctor.DeclaringType == field.FieldType, name);
            if (i < 6 || !c[i - 6].LoadsField(field) || !c[i + 4].StoresField(field)) sites.Add(i);
        }
        return sites;
    }

    private static IEnumerable<CodeInstruction> Actions(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var c = new List<CodeInstruction>(instructions);
        var sites = UncachedActions(c);
        sites.Sort();
        for (int n = sites.Count - 1; n >= 0; --n)
        {
            int i = sites[n];
            var field = AccessTools.Field(typeof(scrPlayer), ((MethodInfo)c[i].operand).Name + "Action");
            var ready = generator.DefineLabel();
            c[i + 2].labels.Add(ready);
            Replace(c, i - 1, i + 2, new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, field), new(OpCodes.Dup),
                new(OpCodes.Brtrue, ready), new(OpCodes.Pop), new(OpCodes.Ldarg_0), new(OpCodes.Ldarg_0),
                c[i].Clone(), c[i + 1].Clone(), new(OpCodes.Stfld, field), new(OpCodes.Ldarg_0), new(OpCodes.Ldfld, field));
        }
        return c;
    }

    private static IEnumerable<CodeInstruction> Expiry(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int start = c.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(scrPlayer), "downKeysDuration"))) + 1;
        int end = c.FindIndex(start, i => i.opcode == OpCodes.Bge_S || i.opcode == OpCodes.Bge);
        Require(start > 0 && end > start && c[start].Calls(AccessTools.PropertyGetter(typeof(Dictionary<AnyKeyCode, float>), "Count")) &&
                c.GetRange(start, end - start).Exists(i => i.operand is MethodInfo m && m.Name == "ElementAt") &&
                c.GetRange(start, end - start).Exists(i => i.LoadsConstant(0.5f)), "downKeysDuration");
        Replace(c, start, end + 1, Call<InputAndPlayerZeroAllocModule>(nameof(Expire)));
        return c;
    }

    private static void Expire(Dictionary<AnyKeyCode, float> times)
    {
        if (times.Count == 0) return;
        using var scratch = ScratchList<AnyKeyCode>.Rent();
        DownKeysExpiryHelper.Expire(times, Time.time, scratch.Value);
    }

    private static IEnumerable<CodeInstruction> Held(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int start = c.FindIndex(i => i.opcode == OpCodes.Newobj && i.operand is ConstructorInfo ctor &&
            ctor.DeclaringType.DeclaringType == typeof(scrPlayer));
        int any = c.FindIndex(i => i.operand is MethodInfo m && m.Name == "Any");
        Require(start >= 0 && any > start && c[start+3].LoadsField(AccessTools.Field(typeof(AnyKeyCode), "value")) &&
                c[any-4].IsLdloc() && (c[any+1].opcode == OpCodes.Brtrue_S || c[any+1].opcode == OpCodes.Brtrue), "async hold");
        Replace(c, start, any+1, c[any-4].Clone(), c[start+2].Clone(), Call<InputAndPlayerZeroAllocModule>(nameof(StillHeld)));
        int read = c.FindIndex(i => i.Calls(HeldKeys));
        Require(read > 0, "held keys");
        Replace(c, read, read+1, new(OpCodes.Ldarg_0), Call<InputAndPlayerZeroAllocModule>(nameof(ReadHeld)));
        return c;
    }

    private static readonly MethodInfo HeldKeys = AccessTools.DeclaredMethod(typeof(RDInput), "GetMainHeldKeys");

    // The original compares the list only with the keys that hold a tile.
    private static void ReadHeld(List<AnyKeyCode> keys, scrPlayer player)
    {
        if (!fastRelease || player.holdKeys.Count != 0) RDInput.GetMainHeldKeys(keys);
    }

    public static bool StillHeld(List<AnyKeyCode> keys, AnyKeyCode item)
    {
        if (item.value is not AsyncKeyCode key) return true;
        for (int i = 0; i < keys.Count; i++)
            if (keys[i].value is AsyncKeyCode active && active == key) return true;
        return false;
    }

    private static IEnumerable<CodeInstruction> Players(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        int start = c.FindIndex(i => i.Calls(Method<scrPlayerManager>("GetEnumerator")));
        int call = c.FindIndex(i => i.Calls(Method<scrPlayer>("Simulated_PlayerControl_Update", typeof(long?))));
        int end = c.FindIndex(i => i.opcode == OpCodes.Endfinally);
        Require(start > 0 && call > start && end > call && c[call-2].IsLdloc() &&
                c[end+2].StoresField(AccessTools.Field(typeof(AsyncInputManager), "lastReportedTargetTick")), "player dispatch");
        // Only the array enumerator owns this try/finally. The indexed loop has nothing to dispose.
        var blocks = c.GetRange(start, end-start+1).ConvertAll(x => x.blocks);
        var boundaries = new List<ExceptionBlockType>();
        foreach (var group in blocks)
            foreach (var block in group) boundaries.Add(block.blockType);
        Require(boundaries.Count == 3 && boundaries[0] == ExceptionBlockType.BeginExceptionBlock &&
                boundaries[1] == ExceptionBlockType.BeginFinallyBlock && boundaries[2] == ExceptionBlockType.EndExceptionBlock,
                "player enumerator finally");
        foreach (var group in blocks) group.Clear();
        Replace(c, start, end+1, c[call-2].Clone(), Call<InputAndPlayerZeroAllocModule>(nameof(Dispatch)));
        return c;
    }

    private static void Dispatch(scrPlayerManager manager, long tick)
    {
        var players = manager.players;
        for (int i = 0; i < players.Length; ++i) players[i].Simulated_PlayerControl_Update(tick);
    }

    private static bool AnyUnity(KeyCode[] __0, ButtonState __1, ref bool __result)
    {
        if (__0 == null) return true;
        __result = false;
        foreach (var key in __0)
            if (UnityCheck(key, __1)) { __result = true; break; }
        return false;
    }

    private static bool AnyAsync(KeyLabel[] __0, ButtonState __1, ref bool __result)
    {
        if (__0 == null) return true;
        __result = false;
        foreach (var key in __0)
            if (AsyncCheck(key, __1)) { __result = true; break; }
        return false;
    }

    private static void AddUnity(KeyCode[] candidates, List<KeyCode> keys)
    {
        foreach (var key in candidates)
            if (UnityCheck(key, ButtonState.WentDown)) keys.Add(key);
    }

    private static void AddAsync(KeyLabel[] candidates, List<AsyncKeyCode> keys)
    {
        foreach (var key in candidates)
            if (AsyncCheck(key, ButtonState.WentDown)) keys.Add(new AsyncKeyCode(key));
    }

    private static bool NoSpecialDown(List<KeyCode> ___specialInputBuffer, ref List<KeyCode> __result)
    {
        if (!fastSpecial || Input.anyKeyDown) return true;
        ___specialInputBuffer.Clear();
        __result = ___specialInputBuffer;
        return false;
    }

    // The original only leaves these keys out of the ones that went down.
    private static bool NoSpecialAsync(List<AsyncKeyCode> __0)
    {
        if (!fastAsyncSpecial || AsyncInputManager.keyDownMask.Count != 0) return true;
        __0.Clear();
        return false;
    }

    private static readonly MethodInfo StartsWithCulture =
        AccessTools.DeclaredMethod(typeof(string), nameof(string.StartsWith), new[] { typeof(string) });
    private static readonly MethodInfo StartsWithComparison =
        AccessTools.DeclaredMethod(typeof(string), nameof(string.StartsWith), new[] { typeof(string), typeof(StringComparison) });

    private static IEnumerable<CodeInstruction> Special(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        var c = new List<CodeInstruction>(instructions);
        bool unity = original.DeclaringType == typeof(RDInputType_Keyboard);
        int store = unity ? 5 : 4;
        Require(c[0].opcode == OpCodes.Newobj && c[store].opcode == OpCodes.Stfld &&
                c[store].operand is FieldInfo { Name: "keys" }, original.Name);
        var keys = generator.DeclareLocal(((FieldInfo)c[store].operand).FieldType);
        int loops = 0;
        for (int i = c.Count - 1; i > store; --i)
        {
            if (c[i].Calls(StartsWithCulture))
            {
                c[i].operand = StartsWithComparison;
                c.Insert(i, new(OpCodes.Ldc_I4, (int)StringComparison.Ordinal));
                continue;
            }
            if (c[i].opcode != OpCodes.Ldloc_0) continue;
            if (c[i+1].LoadsField((FieldInfo)c[store].operand))
                Replace(c, i, i+2, new CodeInstruction(OpCodes.Ldloc, keys));
            else
            {
                Require(c[i+1].opcode == OpCodes.Ldftn && c[i+3].operand is MethodInfo { Name: "ForEach" }, "special keys");
                Replace(c, i, i+4, new(OpCodes.Ldloc, keys),
                    Call<InputAndPlayerZeroAllocModule>(unity ? nameof(AddUnity) : nameof(AddAsync)));
                ++loops;
            }
        }
        Require(loops == (unity ? 5 : 6), original.Name);
        c[store] = new(OpCodes.Stloc, keys);
        Replace(c, 0, 4, c[3].Clone());
        return c;
    }

    private sealed class Mapping
    {
        internal KeyCode[] source, filtered;
        internal HashSet<KeyCode> allowed;
    }

    private static readonly AccessTools.FieldRef<HashSet<KeyCode>, int> HashSetVersion = FindHashSetVersion();
    private static KeyCode[] lastFilterKeys, lastFilterFiltered;
    private static HashSet<KeyCode> lastFilterAllowed;
    private static int lastFilterVersion, lastFilterCount;

    private static AccessTools.FieldRef<HashSet<KeyCode>, int> FindHashSetVersion()
    {
        var field = AccessTools.Field(typeof(HashSet<KeyCode>), "_version") ?? AccessTools.Field(typeof(HashSet<KeyCode>), "m_version");
        return field != null && field.FieldType == typeof(int) ? AccessTools.FieldRefAccess<HashSet<KeyCode>, int>(field) : null;
    }

    private static KeyCode[] Filter(KeyCode[] keys, HashSet<KeyCode> allowed, ButtonState state)
    {
        // The caller already cleared and stamped the held-key cache. Releases still need a full scan.
        if (fastHeld && state == ButtonState.IsDown && !Input.anyKey || fastWentDown && state == ButtonState.WentDown && !Input.anyKeyDown)
            return Array.Empty<KeyCode>();
        if (allowed.Count == 0 || !RDInput.useKeyLimiter) return keys;
        if (HashSetVersion != null && ReferenceEquals(keys, lastFilterKeys) && ReferenceEquals(allowed, lastFilterAllowed) &&
            HashSetVersion(allowed) == lastFilterVersion && allowed.Count == lastFilterCount)
            return lastFilterFiltered;
        var map = mappings.GetOrCreateValue(keys);
        if (map.allowed != null && map.allowed.Count == allowed.Count)
        {
            bool unchanged = true;
            foreach (var key in allowed)
                if (!map.allowed.Contains(key)) { unchanged = false; break; }
            if (unchanged)
            {
                int i = 0;
                while (i < keys.Length && keys[i] == map.source[i]) ++i;
                if (i == keys.Length)
                {
                    if (HashSetVersion != null)
                    {
                        lastFilterKeys = keys; lastFilterAllowed = allowed;
                        lastFilterVersion = HashSetVersion(allowed); lastFilterCount = allowed.Count;
                        lastFilterFiltered = map.filtered;
                    }
                    return map.filtered;
                }
            }
        }
        map.source = (KeyCode[])keys.Clone();
        map.allowed = new(allowed);
        using var list = ScratchList<KeyCode>.Rent();
        foreach (var key in keys)
            if (allowed.Contains(key)) list.Value.Add(key);
        var result = map.filtered = list.Value.ToArray();
        if (HashSetVersion != null)
        {
            lastFilterKeys = keys; lastFilterAllowed = allowed;
            lastFilterVersion = HashSetVersion(allowed); lastFilterCount = allowed.Count;
            lastFilterFiltered = result;
        }
        return result;
    }

    private static bool NoJoystick(ButtonState __0, ref int __result)
    {
        if (!RewiredOpt.Skipping || __0 == ButtonState.IsUp) return true;
        __result = 0;
        return false;
    }

    // Like the keyboard, reuse each state's own list after the connection and frame checks.
    private static IEnumerable<CodeInstruction> JoystickKeys(IEnumerable<CodeInstruction> instructions)
    {
        var c = new List<CodeInstruction>(instructions);
        var keys = AccessTools.Field(typeof(RDInputType.MainStateCount), nameof(RDInputType.MainStateCount.keys));
        int store = c.FindIndex(op => op.StoresField(keys));
        if (store > 0 && c[store - 1].opcode == OpCodes.Newobj &&
            c[store - 1].operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(List<AnyKeyCode>) &&
            ctor.GetParameters().Length == 0)
            Replace(c, store - 1, store + 1, new(OpCodes.Ldfld, keys),
                new(OpCodes.Callvirt, Method<List<AnyKeyCode>>(nameof(List<AnyKeyCode>.Clear))));
        return c;
    }

    private static IEnumerable<CodeInstruction> Keys(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var c = new List<CodeInstruction>(instructions);
        int ctor = c.FindIndex(i => i.opcode == OpCodes.Newobj && i.operand is ConstructorInfo m && m.DeclaringType == typeof(AnyKeyCode));
        Require(ctor > 2 && c[ctor-1].opcode == OpCodes.Ldnull && c[ctor-2].opcode == OpCodes.Ldnull &&
                c[ctor-3].opcode == OpCodes.Box, "AnyKeyCode");
        c[ctor-1] = new(OpCodes.Ldsfld, AccessTools.Field(typeof(InputAndPlayerZeroAllocModule), nameof(Equality)));
        if (original.DeclaringType == typeof(RDInputType_Keyboard))
        {
            int main = c.FindIndex(i => i.LoadsField(AccessTools.Field(typeof(RDInputType_Keyboard), "mainKeys")));
            Require(main > 2 && c[main-2].opcode == OpCodes.Stloc_2 &&
                c[main-3].Calls(AccessTools.PropertyGetter(typeof(KeysSetting), "unityKeysCache")), "keyboard mapping");
            c.Insert(main+1, new(OpCodes.Ldloc_2));
            c.Insert(main+2, new(OpCodes.Ldarg_1));
            c.Insert(main+3, Call<InputAndPlayerZeroAllocModule>(nameof(Filter)));
        }
        return c;
    }
}
