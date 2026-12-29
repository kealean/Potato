using UnityEngine;

namespace Potato;

// Unity keeps drawing the native rows. Their render queues give them the place around the batch that stock gives them among the
// images of their depth, so other rows of the depth can join the batch.
internal sealed partial class DecoStore
{
    private Material textMaterial, maskMaterial;

    private void OrderNatives()
    {
        bool blended = false;
        for (int id = 0; id < Count; id++) blended |= states[id].Native is null && states[id].Blend != DecorationBlendMode.None;
        // Of all rows with the same depth stock draws the particles first, before it copies the screen for blended images.
        OrderParticles(layers == null ? 2998 : ParticleQueue);
        DecoBatch.OrderCopies(layers == null ? 2999 : CopyQueue);
        if (objects != null) foreach (var row in objects) row?.SetQueue(ObjectQueue);
        if (layers != null) for (int id = 0; id < Count; id++) PlaceObject(id, ObjectQueue);
        // Stock draws text last. The batch draws blended images at 3001.
        if (blended) OrderText(textMaterial = new Material(Canvas.GetDefaultCanvasMaterial()) { hideFlags = HideFlags.HideAndDontSave, renderQueue = 3002 });
        if (layers != null) for (int id = 0; id < Count; id++) if (layers[id] != 0) Place(id, Queue(id));
        if (guests != null) foreach (var guest in guests) OrderHosts(guest);
        OrderMasks();
    }

    private static void FollowGuest(scrObjectDecoration __instance)
    {
        if (Current is not { guests: { } guests } store) return;
        foreach (var guest in guests)
            if (ReferenceEquals(store.states[guest.Id].Native, __instance)) store.OrderHosts(guest);
    }

    private void OrderHosts(Guest guest)
    {
        if (layers == null) return;
        foreach (int id in guest.Hosts)
        {
            bool shown = false;
            foreach (var other in guests)
                shown |= other.Hosts.Contains(id) && states[other.Id].Native is scrObjectDecoration { planetObject: { } planet } && planet && planet.activeSelf;
            if (layers[id] != 0) Place(id, shown ? 3000 : Queue(id));
        }
    }

    // Everything above draws earlier than in stock. A mask that stayed behind would miss the rows at the depths of its ends.
    private void OrderMasks()
    {
        if (manager is null) return;
        var stock = manager.prefab_visualDecoration.GetComponent<scrVisualDecoration>().spriteMask.sharedMaterial;
        if (!stock) return;
        maskMaterial = new Material(stock) { hideFlags = HideFlags.HideAndDontSave, renderQueue = MaskQueue };
        foreach (var row in masks) row.Mask.sharedMaterial = maskMaterial;
        PlaceMasks(maskMaterial);
    }

    private void PlaceMasks(Material material)
    {
        for (int id = 0; id < Count; id++)
            if (states[id].Native is scrVisualDecoration { spriteMask: { } mask } && mask) mask.sharedMaterial = material;
    }

    // Images cover the floor objects of their depth.
    private int ObjectQueue => layers == null ? 3000 : FirstLayer;

    private void ResetNatives()
    {
        OrderParticles(3000);
        if (maskMaterial is not null)
        {
            if (manager) PlaceMasks(manager.prefab_visualDecoration.GetComponent<scrVisualDecoration>().spriteMask.sharedMaterial);
            Object.Destroy(maskMaterial);
            maskMaterial = null;
        }
        if (layers != null)
            for (int id = 0; id < Count; id++)
            {
                if (layers[id] != 0) Place(id, 3000);
                PlaceObject(id, 3000);
            }
        if (textMaterial is null) return;
        OrderText(null);
        Object.Destroy(textMaterial);
        textMaterial = null;
    }

    // A row that became native during play.
    private void PlaceNative(int id) => PlaceObject(id, ObjectQueue);

    private void PlaceObject(int id, int queue)
    {
        if (states[id].Native is scrObjectDecoration { floor: { floorRenderer: { } renderer } } && renderer && renderer.material) renderer.material.renderQueue = queue;
    }

    // The game reads the material of every image renderer, so each one already draws with its own copy.
    private void Place(int id, int queue)
    {
        if (states[id].Native is scrVisualDecoration { spriteRenderer: { } renderer } && renderer) renderer.material.renderQueue = queue;
    }

    private void OrderParticles(int queue)
    {
        for (int id = 0; id < Count; id++)
            if (states[id].Native is scrParticleDecoration { particleSystem: { } system } && system)
                system.GetComponent<ParticleSystemRenderer>().material.renderQueue = queue;
    }

    private void OrderText(Material material)
    {
        for (int id = 0; id < Count; id++)
            if (states[id].Native is scrTextDecoration { text: { } text } && text) text.material = material;
    }
}
