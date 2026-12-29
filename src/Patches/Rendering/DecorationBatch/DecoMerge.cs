using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Many soft images on top of each other, such as fog, go into a target with half or a quarter of the width and height first. One quad then puts
// them on the screen, so a pixel is blended once instead of dozens of times. Decorations use premultiplied alpha, for which
// blending is associative. Only the sampling differs, and every image is measured to keep that difference too small to see.
internal static partial class DecoBatch
{
    // How far a texture bends between points that are 1, 2, 4... texels apart, in steps of 1/255.
    internal sealed class Softness
    {
        internal const int Levels = 6, Rows = 256, Overlap = 1 << Levels;
        internal readonly int[] Bend = new int[Levels];
        internal int Border;
        internal volatile bool Ready, Failed;

        internal float At(float texels)
        {
            if (texels <= 1) return Bend[0] * texels;
            for (int i = 1; i < Levels; i++) if (texels <= 1 << i) return Bend[i];
            return float.PositiveInfinity;
        }

        // Rows first..first + count of a width * height image. The strips overlap, so that no pair of rows is missed.
        // Overwrites the pixels. The image takes the first right columns and top rows of a padded texture.
        internal void Add(Color32[] pixels, int width, int first, int count, int right, int top)
        {
            var premultiplied = MemoryMarshal.AsBytes(pixels.AsSpan(0, width * count));
            for (int i = 0, j = 0; i < width * count; i++)
            {
                var c = pixels[i];
                premultiplied[j++] = (byte)((c.r * c.a + 127) / 255);
                premultiplied[j++] = (byte)((c.g * c.a + 127) / 255);
                premultiplied[j++] = (byte)((c.b * c.a + 127) / 255);
                premultiplied[j++] = c.a;
            }
            int stride = width * 4;
            for (int y = 0; y < count && first + y < top; y++)
            {
                bool edge = first + y == 0 || first + y == top - 1;
                for (int x = 0; x < right; x += edge ? 1 : Math.Max(1, right - 1))
                    Border = Math.Max(Border, premultiplied[y * stride + x * 4 + 3]);
            }
            for (int level = 0; level < Levels; level++)
            {
                int step = 1 << level, across = step * 4, down = step * stride, most = Bend[level];
                for (int y = 0; y < count; y++)
                {
                    int row = y * stride;
                    for (int i = row + across, end = row + stride - across; i < end; i++)
                        most = Math.Max(most, Math.Abs(premultiplied[i - across] + premultiplied[i + across] - 2 * premultiplied[i]));
                    if (y < step || y + step >= count) continue;
                    for (int i = row, end = row + stride; i < end; i++)
                        most = Math.Max(most, Math.Abs(premultiplied[i - down] + premultiplied[i + down] - 2 * premultiplied[i]));
                }
                Bend[level] = most;
            }
        }
    }

    // By instance ID, like cellSlots.
    private static readonly Dictionary<int, Softness> softness = new();
    private static bool measuring;

    // Null until the measurement ends, some frames later.
    private static Softness SoftnessOf(Texture2D texture)
    {
        int id = texture.GetInstanceID();
        if (softness.TryGetValue(id, out var known)) return known;
        if (measuring) return null;
        if (softness.Count > 1024) softness.Clear();
        softness[id] = known = new Softness();
        if (texture.mipmapCount != 1 || Math.Min(texture.width, texture.height) < 4) { known.Failed = true; return known; }
        // One array serves all strips. A strip is done with it before the next one starts.
        int right = PaddedImages.Width(texture), top = PaddedImages.Height(texture);
        var pixels = new Color32[texture.width * Math.Min(Softness.Rows, texture.height)];
        var copy = new RenderTexture(texture.width, texture.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { hideFlags = HideFlags.HideAndDontSave };
        measuring = true;
        var active = RenderTexture.active;
        try { Graphics.Blit(texture, copy); }
        catch (Exception) { End(true); return known; }
        finally { RenderTexture.active = active; }
        Next(0);
        return known;

        // One strip at a time, so that no frame copies a whole large image.
        void Next(int first)
        {
            if (!copy || !copy.IsCreated()) { End(true); return; }
            try
            {
                int width = copy.width, height = copy.height, count = Math.Min(Softness.Rows, height - first);
                var main = TaskScheduler.FromCurrentSynchronizationContext();
                AsyncGPUReadback.Request(copy, 0, 0, width, first, count, 0, 1, TextureFormat.RGBA32, request =>
                {
                    try
                    {
                        if (request.hasError) { End(true); return; }
                        var data = request.GetData<Color32>();
                        if (data.Length != width * count) { End(true); return; }
                        NativeArray<Color32>.Copy(data, 0, pixels, 0, data.Length);
                        Task.Run(() => known.Add(pixels, width, first, count, right, top)).ContinueWith(task =>
                        {
                            if (task.IsFaulted) End(true);
                            else if (first + count >= height) End(false);
                            else Next(first + count - Softness.Overlap);
                        }, main);
                    }
                    catch (Exception) { End(true); }
                });
            }
            catch (Exception) { End(true); }
        }

        void End(bool failed)
        {
            if (copy) { copy.Release(); Object.Destroy(copy); }
            known.Failed = failed;
            known.Ready = true;
            measuring = false;
        }
    }

    private static Shader mergeShader;

    private static bool CanMerge() => mergeShader ? mergeShader.isSupported :
        (mergeShader = Shader.Find("Legacy Shaders/Particles/Alpha Blended Premultiply")) && mergeShader.isSupported;

    private sealed partial class View
    {
        // CameraChain counts and sorts the renderers of the background layers, so only the front one takes part.
        private const int MergeInterval = 16, Merges = 2, MergeLayer = 7;
        // Screens of overdraw that a merge needs to start and to go on, and the largest error of one row in steps of 1/255.
        private const float MergeStart = 3.5f, MergeStop = 2.5f, MergeError = 2;

        // Neighbouring pages with nothing else between them.
        private sealed class Merge
        {
            internal int Low, High;
            // Coarse: all rows also look right at a quarter of the size.
            internal bool On, Coarse;
            // Half and a quarter of the size.
            internal readonly RenderTexture[] Targets = new RenderTexture[2];
            internal readonly Mesh Mesh = new() { hideFlags = HideFlags.HideAndDontSave };
            internal readonly Vector3[] Corners = new Vector3[4];
            internal readonly Material Material = new(mergeShader) { hideFlags = HideFlags.HideAndDontSave };
            internal readonly MeshRenderer Renderer;

            internal Merge()
            {
                Mesh.MarkDynamic();
                Mesh.vertices = Corners;
                Mesh.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
                Mesh.colors32 = new[] { (Color32)Color.white, (Color32)Color.white, (Color32)Color.white, (Color32)Color.white };
                Mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                var go = new GameObject("Decoration merge") { hideFlags = HideFlags.HideAndDontSave };
                go.AddComponent<MeshFilter>().sharedMesh = Mesh;
                Renderer = go.AddComponent<MeshRenderer>();
                Renderer.enabled = false;
                Renderer.allowOcclusionWhenDynamic = false;
                Renderer.shadowCastingMode = ShadowCastingMode.Off;
                Renderer.receiveShadows = false;
                Renderer.sharedMaterial = Material;
            }

            internal void Release()
            {
                for (int i = 0; i < Targets.Length; i++)
                {
                    if (Targets[i]) { Targets[i].Release(); Object.Destroy(Targets[i]); }
                    Targets[i] = null;
                }
            }

            internal void Dispose()
            {
                Release();
                if (Renderer) { Renderer.enabled = false; Object.Destroy(Renderer.gameObject); }
                Object.Destroy(Mesh);
                Object.Destroy(Material);
            }
        }

        private Merge[] merges;
        private int mergeAge;
        // Whether all rows since the last reset also look right at a quarter of the size.
        private bool coarse;
        private CommandBuffer mergeCommands;

        private void MergeOff()
        {
            if (merges == null) return;
            foreach (var merge in merges)
            {
                if (!merge.On) continue;
                merge.On = false;
                merge.Renderer.enabled = false;
                for (int r = merge.Low; r <= merge.High; r++) chunks[rankOrder[r]].SetMerged(false);
            }
        }

        private void DisposeMerges()
        {
            if (merges != null) foreach (var merge in merges) merge.Dispose();
            merges = null;
            mergeCommands?.Dispose();
            mergeCommands = null;
        }

        // Runs last, right before the camera draws.
        private void MergeSoft()
        {
            // The stock shader fades near other surfaces while the camera writes a depth texture and soft particles are on.
            if (!Main.Settings.MergeSoftImages || ranks == null || barrierBefore == null || buffer == null || !planar || !Flat() || RenderSettings.fog ||
                QualitySettings.softParticles && Camera.depthTextureMode != DepthTextureMode.None || Camera.pixelWidth <= 0 || Camera.pixelHeight <= 0)
            {
                MergeOff();
                return;
            }
            bool scan = --mergeAge <= 0;
            if (!scan && !Check(MergeStop)) scan = true;
            if (scan)
            {
                FindMerges();
                Check(0);
            }
            if (merges == null) return;
            foreach (var merge in merges) if (merge.On) Render(merge);
        }

        // False when a merge has too little left or a row that must stay as it is.
        private bool Check(float least)
        {
            bool fits = true;
            if (merges != null)
                foreach (var merge in merges)
                {
                    if (!merge.On) continue;
                    coarse = true;
                    fits &= Area(merge.Low, merge.High) >= least;
                    merge.Coarse = coarse;
                }
            return fits;
        }

        // Occlude sets screen only while occluders can be used.
        private bool Flat()
        {
            screen = Camera.projectionMatrix * Camera.worldToCameraMatrix;
            return screen.m20 == 0 && screen.m21 == 0 && screen.m22 != 0 && screen.m30 == 0 && screen.m31 == 0 && screen.m32 == 0 && screen.m33 == 1 &&
                screen.m02 == 0 && screen.m12 == 0 &&
                screen.m00 * screen.m11 != screen.m01 * screen.m10;
        }

        // The screens that the pages cover together, or NaN when one of them must stay as it is.
        private float Area(int low, int high)
        {
            float area = 0;
            for (int r = low; r <= high; r++)
                if (chunks[rankOrder[r]] is { Drawn: true } chunk) area += Area(rankOrder[r], chunk);
            return area;
        }

        private float Area(int page, Page chunk) =>
            chunk is Slots { Layer: MergeLayer } slots && !nativeAtSlot[page] && !copyAtSlot[page] && (mask & 1 << MergeLayer) != 0 ? slots.SoftArea(this) : float.NaN;

        private void FindMerges()
        {
            mergeAge = MergeInterval;
            // The best runs so far, best first.
            Span<(int Low, int High, float Area)> best = stackalloc (int, int, float)[Merges];
            best.Clear();
            int low = -1, high = -1;
            float area = 0;
            for (int r = 0; r <= rankOrder.Length; r++)
            {
                bool end = r == rankOrder.Length;
                float add = 0;
                if (!end && chunks[rankOrder[r]] is { Drawn: true } chunk) add = Area(rankOrder[r], chunk);
                if (end || barrierBefore[r] || float.IsNaN(add) || add > 0 && high >= 0 && Crosses(high, r))
                {
                    if (area >= MergeStart)
                        for (int i = 0; i < best.Length; i++)
                        {
                            if (area <= best[i].Area) continue;
                            for (int j = best.Length - 1; j > i; j--) best[j] = best[j - 1];
                            best[i] = (low, high, area);
                            break;
                        }
                    (low, high, area) = (-1, -1, 0);
                }
                if (end || !(add > 0)) continue;
                if (low < 0) low = r;
                high = r;
                area += add;
            }
            bool same = true;
            for (int i = 0; i < best.Length; i++)
            {
                bool on = merges != null && merges[i].On;
                same &= on == best[i].Area > 0 && (!on || merges[i].Low == best[i].Low && merges[i].High == best[i].High);
            }
            if (same) return;
            if (!CanMerge()) return;
            MergeOff();
            merges ??= new[] { new Merge(), new Merge() };
            for (int i = 0; i < best.Length; i++)
            {
                if (best[i].Area == 0) continue;
                (merges[i].Low, merges[i].High, merges[i].On) = (best[i].Low, best[i].High, true);
                for (int r = merges[i].Low; r <= merges[i].High; r++) chunks[rankOrder[r]].SetMerged(true);
            }
        }

        // Pages do not know the hit texts, at order 100, and the flash of the end screen, at 0. Both share the sorting layer of the front pages.
        private static bool Crosses(int low, int high)
        {
            int from = (short)pageSlots[rankOrder[low]], to = (short)pageSlots[rankOrder[high]];
            return from <= 0 && to >= 0 || from <= 100 && to >= 100;
        }

        private void Render(Merge merge)
        {
            bool coarse = merge.Coarse;
            int size = coarse ? 1 : 0, scale = coarse ? 4 : 2;
            int width = (Camera.pixelWidth + scale - 1) / scale, height = (Camera.pixelHeight + scale - 1) / scale;
            ref var target = ref merge.Targets[size];
            if (target && (target.width != width || target.height != height)) merge.Release();
            if (!target)
                target = new RenderTexture(width, height, coarse ? 0 : 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
                    { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            mergeCommands ??= new CommandBuffer { name = "Potato merge" };
            mergeCommands.Clear();
            mergeCommands.SetRenderTarget(target);
            mergeCommands.ClearRenderTarget(!coarse, true, Color.clear);
            mergeCommands.SetViewProjectionMatrices(Camera.worldToCameraMatrix, Camera.projectionMatrix);
            // The filter reaches 2 pixels past the edge of an occluder here, which lies 2.5 pixels inside its row. At a quarter it would reach too far.
            if (occluding && !coarse) mergeCommands.DrawMesh(occluderMesh, Matrix4x4.identity, depthMaterial, 0, 0);
            Slots top = null;
            for (int r = merge.Low; r <= merge.High; r++)
                if (chunks[rankOrder[r]] is Slots { Drawn: true } slots) (top = slots).Draw(this, mergeCommands);
            merge.Renderer.enabled = top != null;
            if (top == null) return;
            var active = RenderTexture.active;
            Graphics.ExecuteCommandBuffer(mergeCommands);
            RenderTexture.active = active;

            // The occluders of higher pages must still hide this quad, and those inside the run must not.
            var extent = top.Extent;
            float z = occluding ? (1 - 2 * RankDepth(merge.High) - screen.m23) / screen.m22 : extent.center.z;
            float det = 1 / (screen.m00 * screen.m11 - screen.m01 * screen.m10);
            for (int i = 0; i < 4; i++)
            {
                float x = (i < 2 ? -1 : 1) - screen.m03, y = (i is 0 or 3 ? -1 : 1) - screen.m13;
                merge.Corners[i] = new Vector3((x * screen.m11 - y * screen.m01) * det, (y * screen.m00 - x * screen.m10) * det, z);
            }
            merge.Mesh.SetVertices(merge.Corners, 0, 4, MeshUpdateFlags.DontRecalculateBounds);
            merge.Mesh.bounds = extent;
            merge.Material.mainTexture = target;
            merge.Material.renderQueue = top.RenderQueue;
            var renderer = merge.Renderer;
            if (renderer.gameObject.layer != MergeLayer) renderer.gameObject.layer = MergeLayer;
            if (renderer.sortingLayerID != top.Renderer.sortingLayerID) renderer.sortingLayerID = top.Renderer.sortingLayerID;
            if (renderer.sortingOrder != top.Renderer.sortingOrder) renderer.sortingOrder = top.Renderer.sortingOrder;
        }

        // The part of the screen that a row covers, or NaN when half the pixels would show.
        private float SoftArea(int id)
        {
            ref var s = ref owner.At(id);
            ref var q = ref quads[id];
            float ax = screen.m00 * q.A.x + screen.m01 * q.A.y + screen.m03, ay = screen.m10 * q.A.x + screen.m11 * q.A.y + screen.m13;
            float ux = screen.m00 * (q.D.x - q.A.x) + screen.m01 * (q.D.y - q.A.y), uy = screen.m10 * (q.D.x - q.A.x) + screen.m11 * (q.D.y - q.A.y);
            float vx = screen.m00 * (q.B.x - q.A.x) + screen.m01 * (q.B.y - q.A.y), vy = screen.m10 * (q.B.x - q.A.x) + screen.m11 * (q.B.y - q.A.y);
            float x0 = ax + Math.Min(ux, 0) + Math.Min(vx, 0), x1 = ax + Math.Max(ux, 0) + Math.Max(vx, 0);
            float y0 = ay + Math.Min(uy, 0) + Math.Min(vy, 0), y1 = ay + Math.Max(uy, 0) + Math.Max(vy, 0);
            float w = Math.Min(x1, 1) - Math.Max(x0, -1), h = Math.Min(y1, 1) - Math.Max(y0, -1);
            if (!(w > 0 && h > 0)) return 0;
            float alpha = Mathf.Clamp01(s.Color.a * s.Opacity);
            if (alpha == 0) return 0;
            if (!s.Smooth || s.Tile.x != 1 || s.Tile.y != 1 || s.Blend != DecorationBlendMode.None || s.Mask != MaskingType.None) return float.NaN;
            var image = rows[id].Image;
            if (image?.Texture is not { } texture || !texture || SoftnessOf(texture) is not { Ready: true, Failed: false } soft) return float.NaN;
            float width = Camera.pixelWidth * .5f, height = Camera.pixelHeight * .5f;
            float across = Mathf.Sqrt(ux * ux * width * width + uy * uy * height * height), up = Mathf.Sqrt(vx * vx * width * width + vy * vy * height * height);
            float det = ux * vy - uy * vx, edge = 0, pixels = Math.Abs(det) * width * height;
            float texels = Math.Max(texture.width * image.Extent.x * image.TrimScale.x * up, texture.height * image.Extent.y * image.TrimScale.y * across) / pixels;
            // The border of a quad is a hard edge unless the image ends in transparent texels.
            if (soft.Border > 0 && (det == 0 || !CoversViewport(ax, ay, ux, uy, vx, vy, 1 / det, 0, 1, 0, 1))) edge = soft.Border * .5f;
            // Half the bend is the error at a hard step. Many faint rows on top of each other add up, so a low alpha counts only so far.
            float weight = Math.Max(alpha, .5f);
            if (!((soft.At(2 * texels) * .5f + edge) * weight <= MergeError)) return float.NaN;
            coarse &= (soft.At(4 * texels) * .5f + edge) * weight <= MergeError;
            return w * h * .25f;
        }

        private sealed partial class Slots
        {
            internal Bounds Extent => extent;
            internal int RenderQueue => materials[0].renderQueue;

            internal float SoftArea(View v)
            {
                if (HasBlended || layers != null || layer < 0) return float.NaN;
                float area = 0;
                for (int word = 0; word < page.Words; word++)
                {
                    uint bits = page.ActiveWord(word);
                    while (bits != 0)
                    {
                        area += v.SoftArea(members[word * 32 + Pop(ref bits)]);
                        if (float.IsNaN(area)) return area;
                    }
                }
                return area;
            }

            internal void Draw(View v, CommandBuffer commands)
            {
                for (int i = 0; i < page.RunCount; i++)
                {
                    page.Runs[i].Apply(v.block);
                    commands.DrawMesh(mesh, Matrix4x4.identity, materials[i], i, 0, v.block);
                }
            }
        }
    }
}
