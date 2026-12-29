using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace Potato;

public sealed class MultiPlanetSeekIndexModule : IPotatoModule
{
    public string Id => nameof(PotatoSettings.MultiPlanetSeekIndex);
    public bool IsEnabled(PotatoSettings settings) => settings.MultiPlanetSeekIndex;
    public void OnResetCaches() { }

    private static readonly MethodInfo DestroyPlanet =
        AccessTools.Method(typeof(PlanetRenderer), nameof(PlanetRenderer.Destroy));

    public void Apply(HarmonyLib.Harmony harmony, PotatoContext ctx)
    {
        var target = AccessTools.DeclaredMethod(typeof(scrPlanet), nameof(scrPlanet.ScrubToFloorNumber),
            new[] { typeof(int), typeof(float?), typeof(bool), typeof(bool) });
        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(MultiPlanetSeekIndexModule), nameof(Seek)));
    }

    private static IEnumerable<CodeInstruction> Seek(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!LoadingIL.Verified(original, code, 0xCE47CEC5)) return code;
        // Enter just after the controller null check. Reuse its exit into currfloor assignment.
        LoadingIL.Insert(code, 11, new(OpCodes.Ldarg_1),
            CodeInstruction.Call(typeof(MultiPlanetSeekIndexModule), nameof(TryCleanup)),
            new(OpCodes.Brtrue, code[10].operand));
        return code;
    }

    private static bool TryCleanup(int last)
    {
        if (VirtualTileRuntime.Active) return !VirtualTileRuntime.Running || VirtualAttachmentsBridge.Cleanup(last);
        PotatoStats.BreakInterval();
        if (last <= 0) return true;
        var controller = scrController.instance;
        var planets = controller.dummyPlanets;
        var lines = controller.multiPlanetLines;
        var floors = scrLevelMaker.instance.listFloors;
        if (last >= floors.Count || planets == null || lines == null) return false;
        if (planets.Count + lines.Count == 0) return true;
        if (HarmonyLib.Harmony.GetPatchInfo(DestroyPlanet)?.Owners.Count > 0)
            return false;

        for (int i = 0; i <= last; i++)
            if (!floors[i] || floors[i].seqID != i) return false;
        // Both by tile, in the order of their lists.
        var doomed = new SortedList<int, List<PlanetRenderer>>();
        var hidden = new List<LineRenderer>();
        using var scripts = ScratchList<MonoBehaviour>.Rent();
        using var owners = ScratchList<scrFloor>.Rent();
        foreach (var planet in planets)
        {
            if (!planet) return false;
            int id = planet.attachedDummyFloor;
            if (id < 0 || id >= floors.Count || !floors[id] || planet.transform.parent != floors[id].transform)
                return false;
            if (id == 0 || id > last) continue;
            if (!planet.ring || !planet.faceHolder || !planet.samuraiSprite) return false;
            // Destroy deactivates these two subtrees. Unknown OnDisable callbacks could reparent lines.
            if (planet.ring.enabled && (HasScripts(planet.faceHolder, scripts.Value) ||
                HasScripts(planet.samuraiSprite.transform, scripts.Value))) return false;
            if (!doomed.TryGetValue(id, out var bucket)) doomed.Add(id, bucket = new());
            bucket.Add(planet);
        }
        foreach (var line in lines)
        {
            if (!line) return false;
            var parent = line.transform.parent;
            if (!parent) return false;
            parent.GetComponents(owners.Value);
            if (owners.Value.Count != 1) return false;
            var floor = owners.Value[0];
            int id = floor.seqID;
            if ((uint)id >= (uint)floors.Count || floors[id] != floor) return false;
            if (id != 0 && id <= last) hidden.Add(line);
        }
        foreach (var bucket in doomed.Values)
            foreach (var planet in bucket)
                if (planet && planet.ring.enabled) planet.Destroy();
        foreach (var line in hidden)
            if (line) line.enabled = false;
        return true;
    }

    private static bool HasScripts(Transform root, List<MonoBehaviour> scratch)
    {
        if (!root.gameObject.activeInHierarchy) return false;
        root.GetComponentsInChildren(false, scratch);
        return scratch.Count != 0;
    }
}
