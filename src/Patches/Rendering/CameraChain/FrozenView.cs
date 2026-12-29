using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityStandardAssets.ImageEffects;

namespace Potato;

// While a chart lowers the frame rate, the screen shows a copy that the game takes with renders of its own. The three
// cameras of the rig still draw every frame into a texture that nobody sees before the next copy draws over it.
internal static partial class CameraChain
{
    internal enum Clock { None, Own, Unknown }

    private static readonly Dictionary<Type, (Clock Kind, AccessTools.FieldRef<MonoBehaviour, float> Time)> clocks = new();
    // The scripts that take part in the rendering of the three cameras.
    private static readonly List<MonoBehaviour> watchers = new();
    private static int watched;
    private static bool freezable, frozen, blurs;

    // The rig's cameras will most likely be left out of this frame.
    internal static bool Unseen => freezable && rig && rig.enableCustomFPS;

    // Unity pauses these while no camera sees them, and the next copy would show them late.
    private static readonly List<ParticleSystem> particles = new();
    private static int nextParticle;
    private static bool asleep = true;
    private static readonly List<(ParticleSystem System, ParticleSystemCullingMode Mode)> awake = new();

    private static int Watched() => Components() + cameras[2].gameObject.GetComponentCount();

    private static void PrepareFrozen(LevelData data)
    {
        freezable = false;
        particles.Clear();
        // Floors of the game and decorations with a filter update only while a camera sees them.
        if (!VirtualTileRuntime.Ready) return;
        bool lowered = false;
        foreach (var e in data.levelEvents)
        {
            lowered |= e.eventType == LevelEventType.SetFrameRate;
            if (e.eventType == LevelEventType.SetFilterAdvanced && e.TryGet<FilterTargetType>("targetType", out var target) &&
                target != FilterTargetType.Camera) return;
        }
        freezable = lowered && FindWatchers();
        if (freezable) particles.AddRange(UnityEngine.Object.FindObjectsByType<ParticleSystem>(FindObjectsInactive.Include, FindObjectsSortMode.None));
    }

    private static bool FindWatchers()
    {
        watchers.Clear();
        watched = Watched();
        for (int i = 0; i < 3; i++) if (!Painters(cameras[i], watchers)) return false;
        foreach (var script in watchers) ClockOf(script.GetType());
        blurs = RenderGuard.Exclusive(FilterGpuPassModule.Render(typeof(CameraMotionBlur)));
        return true;
    }

    private static bool Freeze()
    {
        if (CanFreeze() && Wake())
        {
            Advance();
            for (int i = 0; i < 3; i++) cameras[i].enabled = false;
            return frozen = true;
        }
        Rest();
        return false;
    }

    private static bool Wake()
    {
        // All of them at first, then a few on each frame, because every question to Unity takes time.
        int count = asleep ? particles.Count : Math.Min(4, particles.Count);
        asleep = false;
        for (int i = 0; i < count; i++)
        {
            if (++nextParticle >= particles.Count) nextParticle = 0;
            var system = particles[nextParticle];
            if (!system || !system.isPlaying) continue;
            var main = system.main;
            var mode = main.cullingMode;
            if (mode == ParticleSystemCullingMode.AlwaysSimulate) continue;
            if (mode == ParticleSystemCullingMode.Pause) return false;
            awake.Add((system, mode));
            main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
        }
        return true;
    }

    private static void Rest()
    {
        asleep = true;
        if (awake.Count == 0) return;
        foreach (var (system, mode) in awake) if (system) ParticleOpacity.SetCulling(system, mode);
        awake.Clear();
    }

    private static bool CanFreeze()
    {
        if (!freezable || !stock || !rig || !rig.enableCustomFPS || !VirtualTileRuntime.Ready || Camera.allCamerasCount != 4) return false;
        foreach (var camera in cameras)
            if (!camera || !camera.isActiveAndEnabled || camera.commandBufferCount != 0) return false;
        var target = cameras[2].targetTexture;
        // The hall of mirrors draws over the last picture, so there every render counts.
        if (!target || cameras[0].targetTexture != target || cameras[1].targetTexture != target ||
            cameras[0].clearFlags != CameraClearFlags.SolidColor || !rig.quad) return false;
        var video = scnGame.instance.videoBG;
        if (video && video.isActiveAndEnabled) return false;
        if (!rig.quad.TryGetComponent(out MeshRenderer screen) || !screen.sharedMaterial ||
            screen.sharedMaterial.mainTexture is not RenderTexture copy || !copy || copy == target || !copy.IsCreated()) return false;
        if (Watched() != watched) freezable = FindWatchers();
        if (!freezable) return false;
        foreach (var script in watchers)
        {
            if (!script) { watched = -1; return false; }
            if (script.isActiveAndEnabled && (script is CameraMotionBlur blur ? !blurs || !FilterChain.Follows(blur) :
                ClockOf(script.GetType()).Kind == Clock.Unknown)) return false;
        }
        return true;
    }

    private static void Advance()
    {
        // The next copy continues from what the filters keep between frames.
        foreach (var script in watchers)
        {
            if (!script.isActiveAndEnabled) continue;
            if (script is CameraMotionBlur blur) FilterChain.Follow(blur, true);
            else if (ClockOf(script.GetType()) is { Kind: Clock.Own } clock)
            {
                ref float time = ref clock.Time(script);
                time += Time.deltaTime;
                if (time > 100f) time = 0f;
            }
        }
    }

    private static void Thaw()
    {
        if (!frozen) return;
        frozen = false;
        for (int i = 0; i < 3; i++) if (cameras[i]) cameras[i].enabled = true;
    }

    private static (Clock Kind, AccessTools.FieldRef<MonoBehaviour, float> Time) ClockOf(Type type)
    {
        if (clocks.TryGetValue(type, out var clock)) return clock;
        clock.Kind = Inspect(type);
        if (clock.Kind == Clock.Own) clock.Time = AccessTools.FieldRefAccess<MonoBehaviour, float>(AccessTools.DeclaredField(type, "TimeX"));
        clocks.Add(type, clock);
        return clock;
    }

    // What a filter keeps from one render to the next, read from its code. Unknown is anything but the usual clock.
    internal static Clock Inspect(Type type)
    {
        foreach (string name in new[] { "OnPreCull", "OnPreRender", "OnPostRender", "OnRenderObject" })
            if (AccessTools.Method(type, name) != null) return Clock.Unknown;
        var render = FilterGpuPassModule.Render(type);
        // The hook of another mod would no longer run.
        if (!RenderGuard.Exclusive(render)) return Clock.Unknown;
        // It writes only its materials and support flags, but through helpers.
        if (type == typeof(VideoBloom)) return Clock.None;
        var code = PatchProcessor.GetOriginalInstructions(render);
        bool ticks = false, wraps = false, limit = false;
        for (int i = 0; i < code.Count; i++)
        {
            var op = code[i].opcode;
            limit |= op == OpCodes.Ldc_R4 && code[i].operand is 100f;
            if (code[i].operand is MethodBase call)
            {
                // A getter that makes its material on first use is fine. Another method of the filter could keep anything.
                if (call.DeclaringType == typeof(UnityEngine.Random) || call.DeclaringType == typeof(Time) && call.Name != "get_deltaTime" ||
                    call.DeclaringType.IsAssignableFrom(type) && call.DeclaringType != typeof(Component) && call.DeclaringType != typeof(UnityEngine.Object) &&
                    call.DeclaringType != typeof(Behaviour) && !(call is MethodInfo { ReturnType: var made } && made == typeof(Material))) return Clock.Unknown;
                if (call.Name == "get_deltaTime") ticks = true;
                continue;
            }
            if (code[i].operand is not FieldInfo field) continue;
            if (op == OpCodes.Ldflda || op == OpCodes.Ldsflda) return Clock.Unknown;
            if (op != OpCodes.Stfld && op != OpCodes.Stsfld) continue;
            if (field.Name != "TimeX" || field.FieldType != typeof(float) || field.DeclaringType != type || field.IsStatic) return Clock.Unknown;
            if (i > 0 && code[i - 1].opcode == OpCodes.Ldc_R4 && code[i - 1].operand is 0f) wraps = true;
            else if (i < 2 || code[i - 1].opcode != OpCodes.Add || !(code[i - 2].operand is MethodInfo { Name: "get_deltaTime" })) return Clock.Unknown;
        }
        return !ticks && !wraps ? Clock.None : ticks && wraps && limit ? Clock.Own : Clock.Unknown;
    }
}
