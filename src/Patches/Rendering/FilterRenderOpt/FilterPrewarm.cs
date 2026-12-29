using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using ADOFAI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace Potato;

// The driver builds the program of a filter at its first draw, and many filters find their shader and load
// an image when they are first switched on. Both stall a frame in the middle of the song. This does the same
// work before the level starts, with materials and targets of its own, so no component changes.
internal static class FilterPrewarm
{
    private const int Size = 4;
    // What a component type asks for when it wakes. Field is set when the shader's name is in a field.
    internal sealed class Needs
    {
        internal readonly List<string> Shaders = new(), Images = new();
        internal FieldInfo Field;
        internal FieldInfo[] Assigned;
    }

    private static readonly Dictionary<Type, Needs> known = new();
    // Programs last until the game quits.
    private static readonly HashSet<(Shader, GraphicsFormat)> warm = new();
    // Keeps the images from an unload before their filter runs.
    private static readonly List<UnityEngine.Object> images = new();
    private static readonly AccessTools.FieldRef<ffxSetFilterAdvancedPlus, Dictionary<GameObject, MonoBehaviour>> components =
        AccessTools.FieldRefAccess<ffxSetFilterAdvancedPlus, Dictionary<GameObject, MonoBehaviour>>("filterMonoBehaviours");

    internal static void Apply(HarmonyLib.Harmony harmony) =>
        harmony.Patch(AccessTools.DeclaredMethod(typeof(scnGame), "PrepVfx",
                new[] { typeof(List<scrFloor>), typeof(int), typeof(List<LevelEvent>), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(FilterPrewarm), nameof(Run)));

    internal static void Release() => images.Clear();

    // The editor builds the events inside Play, so an earlier hook finds no filters. The song has not started yet.
    private static void Run()
    {
        Release();
        if (!Main.Settings.PrewarmFilters) return;
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var filters = new HashSet<MonoBehaviour>();
            if (VirtualTileRuntime.Active) VirtualTileRuntime.Events?.CollectFilters(filters);
            else Collect(filters);
            if (filters.Count == 0) return;
            if (scrCamera.instance is { camobj: { } camera }) FilterFusion.Prepare(camera.gameObject);
            int count = Warm(filters);
            if (count != 0) Main.Log($"Filter prewarm: {count} programs for {filters.Count} filters, {clock.ElapsedMilliseconds} ms");
        }
        // The filters still work, only later.
        catch (Exception ex) { Main.Warn($"Filter prewarm stopped: {ex.Message}"); }
    }

    // The stock path keeps the events on the tiles.
    private static void Collect(HashSet<MonoBehaviour> filters)
    {
        var floors = ADOBase.lm ? ADOBase.lm.listFloors : null;
        var stock = scrVfxPlus.instance ? scrVfxPlus.instance.filterToComp : null;
        if (floors == null || stock == null) return;
        foreach (var floor in floors)
        {
            if (!floor || floor.plusEffects == null) continue;
            foreach (var fx in floor.plusEffects)
            {
                if (fx is ffxSetFilterPlus { enableFilter: true } simple)
                {
                    if (stock.TryGetValue(simple.filter, out var component)) filters.Add(component);
                }
                else if (fx is ffxSetFilterAdvancedPlus { enableFilter: true } advanced &&
                    advanced.filterName != null && !Array.Exists(ffxSetFilterAdvancedPlus.blacklistedFilterKeywords, advanced.filterName.Contains))
                    filters.UnionWith(components(advanced).Values);
            }
        }
    }

    internal static Needs Read(Type type)
    {
        if (known.TryGetValue(type, out var needs)) return needs;
        known.Add(type, needs = new Needs
        {
            Assigned = Array.FindAll(type.GetFields(BindingFlags.Instance | BindingFlags.Public), f => f.FieldType == typeof(Shader))
        });
        foreach (string name in new[] { "Awake", "Start" })
        {
            var method = AccessTools.DeclaredMethod(type, name, Type.EmptyTypes);
            if (method == null) continue;
            var code = PatchProcessor.GetOriginalInstructions(method);
            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].operand is not MethodInfo call) continue;
                bool shader = call.DeclaringType == typeof(Shader) && call.Name == nameof(Shader.Find);
                if (!shader && (call.DeclaringType != typeof(Resources) || call.Name != nameof(Resources.Load))) continue;
                if (code[i - 1].opcode == OpCodes.Ldstr) (shader ? needs.Shaders : needs.Images).Add((string)code[i - 1].operand);
                else if (shader && code[i - 1].operand is FieldInfo field && field.FieldType == typeof(string)) needs.Field = field;
            }
        }
        return needs;
    }

    private static int Warm(HashSet<MonoBehaviour> filters)
    {
        var shaders = new HashSet<Shader>();
        var names = new HashSet<string>();
        foreach (var filter in filters)
        {
            if (!filter) continue;
            var needs = Read(filter.GetType());
            foreach (string name in needs.Shaders) shaders.Add(Shader.Find(name));
            if (needs.Field != null && needs.Field.GetValue(needs.Field.IsStatic ? null : filter) is string own) shaders.Add(Shader.Find(own));
            // Some come with their shaders already set.
            foreach (var field in needs.Assigned) shaders.Add((Shader)field.GetValue(filter));
            names.UnionWith(needs.Images);
        }
        foreach (string name in names)
            if (Resources.Load(name) is { } image) images.Add(image);
        int count = 0;
        var active = RenderTexture.active;
        // Vulkan, Metal and Direct3D 12 build a program for each format of the target.
        foreach (var format in Formats())
        {
            var target = RenderTexture.GetTemporary(Size, Size, 0, format);
            try
            {
                foreach (var shader in shaders)
                {
                    if (!shader || !shader.isSupported || !warm.Add((shader, target.graphicsFormat))) continue;
                    var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    try
                    {
                        for (int pass = 0; pass < material.passCount; pass++)
                            Graphics.Blit(Texture2D.blackTexture, target, material, pass);
                        count++;
                    }
                    finally { UnityEngine.Object.DestroyImmediate(material); }
                }
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(target);
            }
        }
        return count;
    }

    private static HashSet<RenderTextureFormat> Formats()
    {
        var formats = new HashSet<RenderTextureFormat> { RenderTextureFormat.Default };
        var rig = scrCamera.instance;
        if (!rig) return formats;
        foreach (var camera in new[] { rig.camobj, rig.BGcam })
        {
            if (!camera) continue;
            if (camera.targetTexture) formats.Add(camera.targetTexture.format);
            else if (camera.allowHDR) formats.Add(RenderTextureFormat.DefaultHDR);
        }
        formats.RemoveWhere(f => !SystemInfo.SupportsRenderTextureFormat(f));
        return formats;
    }
}
