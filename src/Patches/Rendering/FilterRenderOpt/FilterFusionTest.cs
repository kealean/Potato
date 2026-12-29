using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Renders the same image through the game's own filter shaders and through the fused programs.
// Drivers round and join multiplications differently, so nothing short of equal output is accepted.
internal static class FilterFusionTest
{
    // Metal compiles the game's shaders with fast math, so another GPU or macOS may reorder them. Rounding to 8 bits hides
    // most of that, so Metal compares single filters unrounded. An image that is a power of two wide and high hides some
    // of it too, because every coordinate is then exact.
    private static readonly bool metal = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal;
    private static readonly int Width = metal ? 518 : 512, Height = metal ? 259 : 256;
    internal static int Compared, Differing;

    // Kinds and values as FilterFusion numbers them.
    private static readonly (int kind, float value)[][] chains =
    {
        new[] { (1, .8f) }, new[] { (2, .37f) }, new[] { (3, 1.43f) }, new[] { (4, 4.7f) }, new[] { (5, 0f) },
        new[] { (2, -.61f), (1, 1f) }, new[] { (1, -.9f), (2, .8f) }, new[] { (4, -31.3f), (2, .55f) },
        new[] { (3, .83f), (4, 11.9f), (6, 0f), (3, 2.9f) }, new[] { (5, 0f), (1, .13f), (3, .71f), (2, 1f) }
    };
    private static readonly Vector4[][] heads =
    {
        null,
        new[] { new Vector4(3.21f, 0), new Vector4(87.6f, 0) },
        new[] { new Vector4(5, 4, 1), new Vector4(9, .73f, 1), new Vector4(5, 4), new Vector4(9, 1.37f) },
        new[] { new Vector4(4, 0), new Vector4(.71f, 1.3f), new Vector4(2, 0, 1), new Vector4(.37f, .2f, 1) }
    };

    // Two values for each kind of the specialized runs.
    private static readonly Dictionary<int, Vector4[]> values = new()
    {
        [1] = new[] { new Vector4(37.77f, .8f), new Vector4(3.2f, -.3f) }, [2] = new[] { new Vector4(37.77f, .37f), new Vector4(3.2f, -.61f) },
        [3] = new[] { new Vector4(37.77f, 1.43f), new Vector4(3.2f, .6f) }, [4] = new[] { new Vector4(37.77f, 4.7f), new Vector4(3.2f, -31.3f) },
        [7] = new[] { new Vector4(37.77f, 64), new Vector4(3.2f, 13.7f) }, [6] = new[] { new Vector4(5, .004f), new Vector4(9, -.02f) },
        [12] = new[] { new Vector4(5, 4, 1), new Vector4(9, .73f, 1) }, [13] = new[] { new Vector4(.71f, 1.3f), new Vector4(.37f, .2f, 1) },
        [14] = new[] { new Vector4(5, .7f), new Vector4(9, .3f) }, [15] = new[] { new Vector4(3.3f, 1), new Vector4(77.7f, .3f) },
        [8] = new[] { new Vector4(37.77f, .235f), new Vector4(3.2f, .05f) }, [9] = new[] { new Vector4(.01f, .55f), new Vector4(.2f, .4f) },
        [10] = new[] { new Vector4(0, 0, 2, 4.9f), new Vector4(.3f, -.2f, 3, 1.5f) }
    };
    // The shaders of the second value, where the advanced filter event has one for the same kind.
    private static readonly Dictionary<int, int> twins = new() { [2] = 19, [3] = 20, [6] = 21, [12] = 22 };

    // The exact passes by their runs. The given runs end with the way to round. The first run tells which one this GPU has.
    internal static Dictionary<int, int> Joins(Material join, Dictionary<int, int> runs, Shader[] originals, int movie, out bool still)
    {
        var exact = new Dictionary<int, int>();
        bool gathers = false;
        Prepare(originals, (materials, source, rt, read, glow) =>
        {
            Graphics.Blit(source, glow, new Vector2(.9f, .9f), Vector2.zero);
            gathers = Gathers(join, movie, materials[16], source);
            foreach (int rounding in new[] { 1, 2, 0 })
            {
                foreach (var (key, pass) in runs)
                {
                    if ((key & 15) != rounding) continue;
                    int run = key >> 4, first = run;
                    while (first > 15) first >>= 4;
                    bool same = run < 256 || exact.ContainsKey(run >> 4);
                    // Kinds from 10 on and the aberration only start a run.
                    bool head = first is 6 or > 9;
                    for (int v = 0; v < 2 && same; v++)
                    {
                        var chain = new List<(int, float, float)>();
                        for (int rest = run; rest > (head ? 15 : 0); rest >>= 4)
                            chain.Insert(0, (rest & 15, values[rest & 15][v].y, values[rest & 15][v].x));
                        same = Compare(join, pass, head ? first : 0, head ? values[first][v] : default, chain.ToArray(), false,
                            materials, source, rt, read, glow, v);
                    }
                    if (same) exact.Add(run, pass);
                    else if (exact.Count == 0) break;
                }
                if (exact.Count != 0) return;
            }
        });
        still = gathers;
        return exact;
    }

    // The blur of circles with a radius of 0 against its own shader. At half the size every sample lies between four pixels.
    private static bool Gathers(Material join, int pass, Material original, Texture2D source)
    {
        if (pass < 0 || !original) return false;
        var small = RenderTexture.GetTemporary(Width / 2, Height / 2, 0);
        var part = new Texture2D(Width / 2, Height / 2, TextureFormat.RGBA32, false);
        try
        {
            foreach (float factor in new[] { 1000f, 37.3f })
            {
                original.SetFloat("_Radius", 0);
                original.SetFloat("_Factor", factor);
                original.SetVector("_ScreenResolution", new Vector2(Width / 2, Height / 2));
                Graphics.Blit(source, small, original);
                var want = Read(small, part);
                FilterFusion.Draw(join, source, small, 0, new[] { new Vector4(factor, 0), new Vector4(Width / 2, Height / 2) }, null, pass);
                if (!Same(want, Read(small, part))) return false;
            }
            return true;
        }
        finally
        {
            RenderTexture.active = null;
            RenderTexture.ReleaseTemporary(small);
            Object.DestroyImmediate(part);
        }
    }

    // One bit for each program whose output was exact. Tries each rounding from the given one down to 0 until program 0
    // is exact. One difference rejects a program, and no other program is usable without program 0, so the rest is not
    // drawn. The counts cover only what the last rounding compared.
    internal static int Run(Material[] programs, Shader[] originals, int rounding)
    {
        int exact = 0;
        // Without an unrounded target the check would be weaker, so nothing is accepted.
        if (metal && !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat)) return 0;
        Prepare(originals, (materials, source, rt, read, glow) =>
        {
            for (; rounding >= 0 && exact == 0; rounding--)
            {
                Compared = Differing = 0;
                foreach (var program in programs) program.SetFloat("_Round", rounding);
                for (int program = 0; program < programs.Length; program++)
                {
                    int head = program == 0 ? 0 : 10 + program;
                    if (program == 3)
                    {
                        if (!materials[13]) continue;
                        Graphics.Blit(source, glow, new Vector2(.9f, .9f), Vector2.zero);
                    }
                    // The first four chains, and a first filter on its own, are one pass each.
                    bool Same(int v, (int kind, float value)[] chain) => Compare(programs[program], -1, head, head == 0 ? default : heads[program][v],
                        Array.ConvertAll(chain, s => (s.kind, s.value, 37.77f)), metal && (head == 0 ? v < 4 : chain.Length == 0),
                        materials, source, rt, read, glow);
                    bool same = true;
                    int variants = program == 0 ? chains.Length : heads[program].Length;
                    for (int v = 0; v < variants && same; v++)
                        same = program == 0 ? Same(v, chains[v]) : Same(v, new (int, float)[0]) && Same(v, chains[5 + v % 4]);
                    if (same) exact |= 1 << program;
                    else if (program == 0) break;
                }
            }
        });
        return exact;
    }

    // Makes the images and the materials of the game's shaders, and lets the test use them.
    private static void Prepare(Shader[] originals, Action<Material[], Texture2D, RenderTexture[], Texture2D, RenderTexture> test)
    {
        Compared = Differing = 0;
        var active = RenderTexture.active;
        var materials = new Material[originals.Length];
        var random = new System.Random(50);
        var pixels = new Color32[Width * Height];
        for (int i = 0; i < pixels.Length; i++)
        {
            int noise = random.Next(), ramp = i % Width >> 1;
            // The left of the image changes slowly, as most frames do. The rest covers unrelated colours.
            pixels[i] = i % Width < 192 ? new Color32((byte)ramp, (byte)(ramp + (noise & 3)), (byte)(i / Width), (byte)noise)
                : new Color32((byte)noise, (byte)(noise >> 8), (byte)(noise >> 16), (byte)(noise >> 23));
        }
        var source = new Texture2D(Width, Height, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        var read = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        var rt = metal ? new[] { Rent(), Rent(), Rent(RenderTextureFormat.ARGBFloat), Rent(RenderTextureFormat.ARGBFloat) }
            : new[] { Rent(), Rent() };
        // Any image that is not a multiple of 1 / 255 will do for the glow.
        var glow = RenderTexture.GetTemporary(Width / 4, Height / 4, 0, RenderTextureFormat.ARGBHalf);
        glow.filterMode = FilterMode.Bilinear;
        glow.wrapMode = TextureWrapMode.Clamp;
        try
        {
            source.SetPixels32(pixels);
            source.Apply(false);
            for (int i = 0; i < originals.Length; i++)
                if (originals[i] is not null)
                {
                    if (!originals[i]) return;
                    materials[i] = new Material(originals[i]);
                }
            test(materials, source, rt, read, glow);
        }
        finally
        {
            RenderTexture.active = active;
            foreach (var image in rt) RenderTexture.ReleaseTemporary(image);
            RenderTexture.ReleaseTemporary(glow);
            foreach (var material in materials) if (material) Object.DestroyImmediate(material);
            Object.DestroyImmediate(source);
            Object.DestroyImmediate(read);
        }
    }

    private static RenderTexture Rent(RenderTextureFormat format = RenderTextureFormat.ARGB32)
    {
        var image = RenderTexture.GetTemporary(Width, Height, 0, format);
        image.filterMode = FilterMode.Bilinear;
        image.wrapMode = TextureWrapMode.Clamp;
        return image;
    }

    // Kind 0 is a run without a first filter.
    private static bool Compare(Material program, int programPass, int first, Vector4 a, (int kind, float value, float time)[] chain, bool raw,
        Material[] materials, Texture2D source, RenderTexture[] rt, Texture2D read, Texture glow, int variant = 0)
    {
        Material Of(int kind) => materials[variant == 1 && twins.TryGetValue(kind, out int twin) ? twin : kind];
        if (first != 0 && !Of(first) || Array.Exists(chain, s => !Of(s.kind))) return false;
        // A quarter of the rows unrounded is as much to read as all of them rounded.
        if (metal && !read.Reinitialize(Width, raw ? Height / 4 : Height, raw ? TextureFormat.RGBAFloat : TextureFormat.RGBA32, false))
            return false;
        Texture current = source;
        int next = raw ? 2 : 0, count = 0;
        var head = new Vector4[2];
        var steps = new Vector4[8];
        void Pass(Material material, int pass = -1)
        {
            Graphics.Blit(current, rt[next], material, pass);
            current = rt[next];
            next ^= 1;
        }
        var size = new Vector4(Width, Height);
        if (first != 0)
        {
            var m = Of(first);
            head[0] = a;
            head[1] = size;
            if (first == 13)
            {
                head[1] = new Vector4(1, .83f, .6f, 1);
                foreach (var (name, texture) in new[] { ("_MediumBloom", glow), ("_LargeBloom", a.y == 0 ? null : glow) })
                {
                    m.SetTexture(name, texture);
                    program.SetTexture(name, texture);
                }
                m.SetVector("_Param0", a);
                m.SetVector("_Param1", head[1]);
            }
            m.SetFloat("_TimeX", a.x);
            m.SetVector("_ScreenResolution", size);
            m.SetFloat("_Value", a.y);
            m.SetFloat("_Value2", a.z);
            m.SetFloat("_Distortion", a.y);
            m.SetFloat("_Parasite", a.y);
            if (first == 10)
            {
                m.SetFloat("_CenterX", a.x);
                m.SetFloat("_CenterY", a.y);
                m.SetFloat("_Circle", a.z);
                m.SetFloat("_Size", a.w);
            }
            Pass(m, first == 13 ? a.z == 0 ? 3 : 4 : -1);
        }
        foreach (var (kind, value, time) in chain)
        {
            // The three shapes of the border take turns.
            int shape = kind == 9 ? (count + variant) % 3 : 0;
            var m = shape == 0 ? Of(kind) : materials[16 + shape];
            if (!m) return false;
            m.SetFloat("_TimeX", time);
            m.SetFloat("_Fade", value);
            m.SetFloat("_Noise", value);
            m.SetFloat("_Value2", time);
            m.SetFloat(kind == 9 ? "_Value" : kind == 3 ? "_Contrast" : kind == 4 ? "_Value" : kind >= 5 ? "_Distortion" : "_Intensity", value);
            m.SetVector("_ScreenResolution", size);
            m.SetVector("_BlurDirection", new Vector4(1, 0));
            Pass(m);
            if (kind == 6) continue;
            steps[count++] = new Vector4(kind, value, time, shape);
            if (kind != 5) continue;
            steps[count++] = new Vector4(kind, value, time);
            m.SetVector("_BlurDirection", new Vector4(0, 1));
            Pass(m);
        }
        var want = Read((RenderTexture)current, read);
        FilterFusion.Draw(program, source, rt[next], count, head, steps, programPass);
        var got = Read(rt[next], read);
        int before = Differing, bytes = raw ? sizeof(float) : 1;
        Compared += want.Length / bytes;
        if (Same(want, got)) return true;
        for (int i = 0; i < want.Length; i++)
            if (want[i] != got[i])
            {
                Differing++;
                // Count each channel once, however many of its bytes differ.
                i |= bytes - 1;
            }
        return Differing == before;
    }

    // Eight bytes at a time. The images make up most of the test.
    private static bool Same(byte[] a, byte[] b)
    {
        var x = MemoryMarshal.Cast<byte, ulong>(a);
        var y = MemoryMarshal.Cast<byte, ulong>(b);
        int i = 0;
        while (i < x.Length && x[i] == y[i]) i++;
        return i == x.Length;
    }

    private static byte[] Read(RenderTexture image, Texture2D read)
    {
        RenderTexture.active = image;
        read.ReadPixels(new Rect(0, 0, read.width, read.height), 0, 0, false);
        return read.GetRawTextureData();
    }
}
