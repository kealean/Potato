using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Potato;

// Draws one picture through the game's own motion blur passes and through MotionPasses. Only equal output is accepted.
internal static class MotionPassesTest
{
    private const float Scale = .375f, Jitter = .05f, Softness = .005f;
    // The first size fills its tiles, the second one does not and gets narrower ones.
    private static readonly (int width, int height)[] sizes = { (368, 207), (364, 205) };
    // Subpixel motion, a uniform pan and a view that turns, grows and moves.
    private static readonly Matrix4x4[] views =
    {
        Flat(1.00001f, -.00002f, .0004f, .00002f, 1.00001f, -.0005f),
        Flat(1f, 0f, .03125f, 0f, 1f, -.015625f),
        Flat(.9848f, .0336f, .01f, -.0106f, .9848f, .004f)
    };

    private static Matrix4x4 Flat(float m00, float m01, float m03, float m10, float m11, float m13)
    {
        var m = Matrix4x4.identity;
        (m.m00, m.m01, m.m03, m.m10, m.m11, m.m13) = (m00, m01, m03, m10, m11, m13);
        return m;
    }

    internal static bool Run(Shader shader, Texture noise)
    {
        var solid = Shader.Find("Hidden/Internal-Colored");
        if (!solid || !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Depth)) return false;
        var active = RenderTexture.active;
        int depthId = Shader.PropertyToID("_CameraDepthTexture");
        var before = Shader.GetGlobalTexture(depthId);
        var filter = noise.filterMode;
        var game = new Material(shader);
        var stand = new Material(solid);
        stand.SetInt("_ZWrite", 1);
        stand.SetInt("_ZTest", (int)CompareFunction.Always);
        stand.SetInt("_Cull", (int)CullMode.Off);
        noise.filterMode = FilterMode.Point;
        try
        {
            foreach (var (width, height) in sizes)
                if (!Same(width, height, game, stand, noise, depthId)) return false;
            return true;
        }
        finally
        {
            noise.filterMode = filter;
            Shader.SetGlobalTexture(depthId, before);
            RenderTexture.active = active;
            Object.DestroyImmediate(game);
            Object.DestroyImmediate(stand);
        }
    }

    private static bool Same(int width, int height, Material game, Material stand, Texture noise, int depthId)
    {
        int across = (width + 7) / 8, down = (height + 7) / 8;
        float radius = width / across;
        var format = GraphicsFormatUtility.GetGraphicsFormat(RenderTextureFormat.RGHalf, RenderTextureReadWrite.Default);
        var random = new System.Random(8);
        var pixels = new Color32[width * height];
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % width, y = i / width, any = random.Next();
            // Bands of slow change, hard edges and noise.
            pixels[i] = ((x / 40 + y / 30) % 3) switch
            {
                0 => new Color32((byte)(x * 255 / width), (byte)(y * 255 / height), (byte)(x + y), 255),
                1 => (x / 5 + y / 7) % 2 == 0 ? new Color32(250, 30, 5, 255) : new Color32(10, 200, 240, 128),
                _ => new Color32((byte)any, (byte)(any >> 8), (byte)(any >> 16), (byte)(any >> 23))
            };
        }
        var picture = new Texture2D(width, height, TextureFormat.RGBA32, false);
        var read = new Texture2D(width, height, TextureFormat.RGBA32, false);
        RenderTexture source = Rent(width, height, GraphicsFormat.R8G8B8A8_UNorm, FilterMode.Bilinear),
            want = Rent(width, height, GraphicsFormat.R8G8B8A8_UNorm), got = Rent(width, height, GraphicsFormat.R8G8B8A8_UNorm),
            tile = Rent(across, down, format), near = Rent(across, down, format);
        var depth = RenderTexture.GetTemporary(width, height, 32, RenderTextureFormat.Depth);
        depth.filterMode = FilterMode.Point;
        try
        {
            picture.SetPixels32(pixels);
            picture.Apply(false);
            Graphics.Blit(picture, source);
            Shader.SetGlobalTexture(depthId, depth);
            uint[] Pixels(RenderTexture from)
            {
                RenderTexture.active = from;
                read.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                return read.GetRawTextureData<uint>().ToArray();
            }
            // An empty depth texture first, then things in it, then an empty one again.
            for (int turn = 0; turn < 3; turn++)
            {
                Graphics.SetRenderTarget(depth);
                GL.Clear(true, false, Color.clear);
                if (turn == 1) Stand(stand);
                foreach (var view in views)
                {
                    game.SetMatrix("_ToPrevViewProjCombined", view);
                    game.SetFloat("_MaxVelocity", radius);
                    game.SetFloat("_MaxRadiusOrKInPaper", radius);
                    game.SetFloat("_VelocityScale", Scale);
                    game.SetFloat("_Jitter", Jitter);
                    game.SetFloat("_SoftZDistance", Softness);
                    game.SetTexture("_NoiseTex", noise);
                    if (MotionPasses.Prepare(width, height, across, down, format) is not { } speed) return false;
                    game.SetTexture("_VelTex", speed);
                    game.SetTexture("_NeighbourMaxTex", near);
                    Graphics.Blit(source, speed, game, 0);
                    Graphics.Blit(speed, tile, game, 2);
                    Graphics.Blit(tile, near, game, 3);
                    Graphics.Blit(source, want, game, 4);
                    MotionPasses.Draw(source, got, depth, game, noise, Jitter, Softness, MotionPasses.Still(view, width, height, Scale));
                    if (!Pixels(want).AsSpan().SequenceEqual(Pixels(got))) return false;
                }
            }
            return true;
        }
        finally
        {
            RenderTexture.active = null;
            foreach (var image in new[] { source, want, got, tile, near, depth }) RenderTexture.ReleaseTemporary(image);
            Object.DestroyImmediate(picture);
            Object.DestroyImmediate(read);
        }
    }

    // Three rectangles at different distances, one of them a few pixels wide.
    private static void Stand(Material material)
    {
        GL.PushMatrix();
        GL.LoadOrtho();
        material.SetPass(0);
        GL.Begin(GL.QUADS);
        foreach (var (x, y, w, h, z) in new[] { (.1f, .2f, .3f, .4f, 0f), (.3f, .5f, .5f, .1f, -40f), (.71f, .1f, .01f, .8f, -80f) })
        {
            GL.Vertex3(x, y, z);
            GL.Vertex3(x, y + h, z);
            GL.Vertex3(x + w, y + h, z);
            GL.Vertex3(x + w, y, z);
        }
        GL.End();
        GL.PopMatrix();
    }

    private static RenderTexture Rent(int width, int height, GraphicsFormat format, FilterMode filter = FilterMode.Point)
    {
        var image = RenderTexture.GetTemporary(width, height, 0, format);
        image.filterMode = filter;
        image.wrapMode = TextureWrapMode.Clamp;
        return image;
    }
}
