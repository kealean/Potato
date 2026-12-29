using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.U2D;

namespace Potato;

// Masks with one range and one texture change the stencil at the same two points of the draw order, and each of them adds
// or takes one for every pixel. So one mask that holds all of their quads leaves the same stencil after both points.
internal sealed partial class DecoStore
{
    private const int GroupLimit = ushort.MaxValue / 4;

    private sealed class MaskGroup
    {
        internal readonly List<MaskRow> Rows = new();
        internal SpriteMask Mask;
        private Sprite sprite;
        private Vector3[] points = Array.Empty<Vector3>(), next = Array.Empty<Vector3>();
        private Vector2 origin;
        private bool shown;

        internal void Show(bool value)
        {
            if (shown != value) Mask.enabled = shown = value;
        }

        internal void Write(MaskRow first, Texture2D texture, Transform parent, Vector2 eye)
        {
            bool made = !Mask;
            if (made) Create(first, texture, parent);
            // Points near the origin keep their precision far away from the start of the chart.
            if (made || !((eye - origin).sqrMagnitude < 1024)) origin = eye;
            // The manager may have moved too.
            var t = Mask.transform;
            var place = t.position;
            if (place.x != origin.x || place.y != origin.y) t.position = new Vector3(origin.x, origin.y, place.z);
            int count = Rows.Count * 4;
            if (next.Length != count) next = new Vector3[count];
            for (int i = 0; i < Rows.Count; i++) Rows[i].Corners(origin, next, i * 4);
            if (points.Length == count && points.AsSpan().SequenceEqual(next)) return;
            if (points.Length != count) Resize(count);
            using (var data = new NativeArray<Vector3>(next, Allocator.Temp)) sprite.SetVertexAttribute(VertexAttribute.Position, data);
            (points, next) = (next, points);
        }

        private void Create(MaskRow first, Texture2D texture, Transform parent)
        {
            var go = UnityEngine.Object.Instantiate(first.Mask.gameObject, parent, false);
            go.name = "Decoration masks";
            go.hideFlags = HideFlags.DontSave;
            go.transform.localPosition = Vector3.zero;
            go.transform.rotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            Mask = go.GetComponent<SpriteMask>();
            Mask.sharedMaterial = first.Mask.sharedMaterial;
            Mask.forceRenderingOff = false;
            Mask.enabled = shown = false;
            // Its size only keeps the mask in view. The points are written over it.
            sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), new Vector2(.5f, .5f), .0001f, 0, SpriteMeshType.FullRect);
            sprite.hideFlags = HideFlags.HideAndDontSave;
            Mask.sprite = sprite;
        }

        private void Resize(int count)
        {
            points = new Vector3[count];
            sprite.SetVertexCount(count);
            using var uv = new NativeArray<Vector2>(count, Allocator.Temp);
            using var indices = new NativeArray<ushort>(count / 4 * 6, Allocator.Temp);
            var u = uv;
            var n = indices;
            for (int i = 0, k = 0; i < count; i += 4)
            {
                var image = Rows[i / 4].Shape;
                (u[i], u[i + 1], u[i + 2], u[i + 3]) = (image.A, image.B, image.C, image.D);
                n[k++] = (ushort)i; n[k++] = (ushort)(i + 1); n[k++] = (ushort)(i + 2);
                n[k++] = (ushort)i; n[k++] = (ushort)(i + 2); n[k++] = (ushort)(i + 3);
            }
            sprite.SetVertexAttribute(VertexAttribute.TexCoord0, uv);
            sprite.SetIndices(indices);
        }

        internal void Destroy()
        {
            if (Mask) UnityEngine.Object.DestroyImmediate(Mask.gameObject);
            if (sprite) UnityEngine.Object.Destroy(sprite);
        }
    }

    private readonly Dictionary<(long, long, Texture2D), MaskGroup> groupsOfMasks = new();

    // Every row that draws is in Rows of its group, or draws by itself.
    private void MergeMasks(Vector2 eye)
    {
        foreach (var group in groupsOfMasks.Values) group.Rows.Clear();
        foreach (var row in masks)
        {
            row.Group = null;
            if (!row.Shown || row.Rests || !row.Plain || row.Shape is not { } shape || !shape.Texture) continue;
            // A point that is not finite could spoil the others.
            if (!DecoBatch.Finite(row.Box.Min.x + row.Box.Min.y + row.Box.Max.x + row.Box.Max.y)) continue;
            var key = (row.Box.Back, row.Box.Front, shape.Texture);
            if (!groupsOfMasks.TryGetValue(key, out var group)) groupsOfMasks[key] = group = new();
            if (group.Rows.Count >= GroupLimit) continue;
            group.Rows.Add(row);
            row.Group = group;
        }
        foreach (var pair in groupsOfMasks)
        {
            var group = pair.Value;
            if (group.Rows.Count > 1) group.Write(group.Rows[0], pair.Key.Item3, manager.transform, eye);
            else if (group.Rows.Count == 1) group.Rows[0].Group = null;
            if (group.Mask) group.Show(group.Rows.Count > 1);
        }
    }

    private void DestroyGroups()
    {
        foreach (var group in groupsOfMasks.Values) group.Destroy();
        groupsOfMasks.Clear();
        foreach (var row in masks) row.Group = null;
    }
}
