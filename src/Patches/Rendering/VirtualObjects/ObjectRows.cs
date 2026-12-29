using System.Collections.Generic;
using System.Linq;
using ADOFAI;
using DG.Tweening;
using UnityEngine;

namespace Potato;

// Floor objects without their prefab. DecoStore owns their pose, opacity and depth like those of an image; FloorObject draws them.
internal sealed partial class DecoStore
{
    private FloorObjectKit kit;
    private FloorObject[] objects, kept;
    private List<FloorObject> objectList;

    private static bool IsObject(LevelEvent e) => FloorObject.IsFloor(e);

    // scrObjectDecoration.SetDepth copies these from the tile.
    private static void SyncDepth(ref DecoState s)
    {
        ref readonly var pose = ref VirtualTileRuntime.DecorationPose(s.Floor);
        s.Layer = pose.Layer != 0 ? pose.Layer : ADOBase.lm.meshFloor.GetComponentInChildren<FloorMesh>(true).gameObject.layer;
        s.SortingLayer = pose.SortingLayerId != 0 ? pose.SortingLayerId : SortingLayer.NameToID("Floor");
        s.Order = pose.Order;
    }

    // The next store of the same rows. Its rows keep their renderers.
    private void TakeObjects(DecoStore old)
    {
        if (kit == null || old.kit == null || old.objects == null) return;
        kit.Dispose();
        (kit, old.kit) = (old.kit, null);
        (kept, old.objects, old.objectList) = (old.objects, null, null);
    }

    // The editor borrows the prefab for a selected row, as it does for an image.
    private void CreateObjects()
    {
        for (int id = 0; id < Count; id++)
        {
            ref var s = ref states[id];
            if (!s.External || s.Native is not null) continue;
            objects ??= new FloorObject[Count];
            objectList ??= new List<FloorObject>();
            // On a tie stock puts the highest low 12 bits of the material ID on top. Measured on 1KXYZO, images of the same depth cover floor objects.
            float sink = .01f + (4095 - Ties[id]) * .0001f;
            var row = kept?[id];
            if (row == null) row = new FloorObject(id, kit, manager.transform, sink);
            else (kept[id], row.Sink) = (null, sink);
            objects[id] = row;
            objectList.Add(row);
            row.Reset(s.Source);
        }
        DropKept();
    }

    private void DropKept()
    {
        if (kept != null) foreach (var row in kept) row?.Dispose();
        kept = null;
    }

    private void DestroyObjects()
    {
        DropKept();
        if (objectList != null)
            for (int i = 0; i < objectList.Count; i++) objectList[i].Dispose();
        objectList = null;
        objects = null;
        kit?.Dispose();
        kit = null;
    }

    private void RemoveObject(int id)
    {
        if (objects?[id] is not { } row) return;
        row.Dispose();
        objects[id] = null;
        objectList?.Remove(row);
    }

    private void PlaceObjects(ref DecoBatch.Pose pose, ref bool read)
    {
        if (objectList == null || objectList.Count == 0) return;
        for (int i = 0; i < objectList.Count; i++)
        {
            var row = objectList[i];
            ref var s = ref states[row.Id];
            if (!row.Show(in s)) continue;
            if (!read) { pose = DecoBatch.Pose.ReadPlacement(manager.transform); read = true; }
            row.Place(in s, in pose, versions[row.Id]);
        }
    }

    // GetTaggedDecorations gives every row once, in this order.
    private static IEnumerable<FloorObject> Targets(ffxSetObjectPlus fx)
    {
        var store = Current;
        if (store?.objects == null || !ReferenceEquals(store.manager, fx.decManager)) yield break;
        string tags = fx.targetTags.Count == 1 && fx.targetTags[0] == Untagged[0] ? "" : string.Join(" ", fx.targetTags);
        foreach (int id in store.Resolve(tags))
            if (store.objects[id] is { } row) yield return row;
    }

    private static void SetObjects(ffxSetObjectPlus __instance)
    {
        if (ADOBase.controller.visualQuality == VisualQuality.Low && (ADOBase.isOfficialLevel || Persistence.forceVisualSettings)) return;
        foreach (var row in Targets(__instance)) row.Apply(__instance);
    }

    // Stock lists only the colour tweens of a floor object.
    private static void ObjectTweens(ffxSetObjectPlus __instance, ref IEnumerable<Tween> __result) =>
        __result = __result.Concat(Targets(__instance).Where(row => row.Tint is { active: true }).Select(row => row.Tint));
}
