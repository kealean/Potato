using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityStandardAssets.ImageEffects;
using Object = UnityEngine.Object;

namespace Potato;

// The passes of the motion blur after its velocity and tile passes, with the same output and fewer reads. MotionBlur.shader explains them.
// Used only after their output matched the game's own passes in every channel on this GPU.
internal static class MotionPasses
{
    private const int SeenPass = 0, NearPass = 1, MovingPass = 2, StillPass = 3, DeepPass = 4, GameTiles = 2;
    private static readonly int depthId = Shader.PropertyToID("_CameraDepthTexture"), seenId = Shader.PropertyToID("_PotatoSeen"),
        stampId = Shader.PropertyToID("_Stamp"), tilesId = Shader.PropertyToID("_PotatoTiles");

    private static Material material;
    // The velocities of the whole picture, the longest ones per tile and with the tiles around it.
    private static RenderTexture speed, tiles, near;
    // One texel: the last frame with anything in the depth texture.
    private static RenderTexture seen;
    private static CommandBuffer commands;
    // What the commands were written for.
    private static RenderTexture depthTexture;
    private static bool tested, stockGather;
    private static int stamp;

    // Once for each start of the game, while a scene loads.
    internal static void Load()
    {
        if (tested || !scrCamera.instance || !scrCamera.instance.TryGetComponent(out CameraMotionBlur fx) || !fx.shader || !fx.noiseTexture) return;
        tested = true;
        if (GpuPrograms.Load(SpecialProgram.Bundle, _ => true, "motionblur") is not { } shaders) return;
        material = new Material(shaders[0]) { hideFlags = HideFlags.HideAndDontSave };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool same = false;
        stockGather = false;
        try
        {
            same = MotionPassesTest.Run(fx.shader, fx.noiseTexture);
            if (!same)
            {
                Main.Warn("Motion blur self-test failed. Testing the optimized neighbour pass with the game's gather.");
                Release();
                stockGather = true;
                same = MotionPassesTest.Run(fx.shader, fx.noiseTexture);
            }
        }
        finally
        {
            Release();
            if (!same) Object.DestroyImmediate(material);
        }
        if (same) Main.Log($"Motion blur self-test: {(stockGather ? "neighbours" : "all passes")} exact, {clock.ElapsedMilliseconds} ms");
        else Main.Warn("The motion blur keeps the game's own passes: the self-test failed.");
    }

    // The depth texture when these passes can replace the game's for this source.
    internal static RenderTexture Depth(CameraMotionBlur fx, Camera camera, RenderTexture source)
    {
        if (!material || !Main.Settings.FastMotionBlur || fx.velocityDownsample != 1 || !fx.noiseTexture || source.antiAliasing != 1 ||
            // Without a finite ratio the depth terms are no numbers, even in an empty depth texture.
            !(Math.Abs(camera.farClipPlane / camera.nearClipPlane) < 1e30f) ||
            Shader.GetGlobalTexture(depthId) is not RenderTexture depth || !depth || depth.antiAliasing != 1 ||
            depth.width != source.width || depth.height != source.height || depth.dimension != TextureDimension.Tex2D) return null;
        return depth;
    }

    // Where the game's velocity pass must draw. Null when the images cannot be created.
    internal static RenderTexture Prepare(int width, int height, int across, int down, GraphicsFormat format)
    {
        bool same = speed && speed.width == width && speed.height == height && speed.graphicsFormat == format &&
            tiles.width == across && tiles.height == down;
        if (same && speed.IsCreated() && tiles.IsCreated() && near.IsCreated() && (stockGather || seen.IsCreated()))
            return speed;
        Release();
        speed = Image(width, height, format);
        tiles = Image(across, down, format);
        near = Image(across, down, format);
        if (!stockGather) seen = Image(1, 1, GraphicsFormat.R32_SFloat, true);
        if (!speed.Create() || !tiles.Create() || !near.Create() || !stockGather && !seen.Create())
        {
            Release();
            return null;
        }
        material.SetTexture(tilesId, tiles);
        if (stockGather) return speed;
        material.SetTexture(FilterChain.Velocity, speed);
        material.SetTexture(FilterChain.Neighbours, near);
        material.SetTexture(seenId, seen);
        Graphics.SetRenderTarget(seen);
        GL.Clear(false, true, Color.clear);
        stamp = 0;
        return speed;
    }

    private static RenderTexture Image(int width, int height, GraphicsFormat format, bool random = false) =>
        new(width, height, 0, format)
        {
            hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, enableRandomWrite = random
        };

    // The length of a motion is largest in a corner of the picture, because the view stays flat. Up to half a pixel, the
    // farthest sample still lies on the pixel: 1.01 times 0.4902.
    internal static bool Still(in Matrix4x4 toPrevious, float width, float height, float scale)
    {
        if (toPrevious.m30 != 0f || toPrevious.m31 != 0f || toPrevious.m33 != 1f) return false;
        for (int i = 0; i < 4; i++)
        {
            float x = (i & 1) * 2 - 1, y = (i & 2) - 1;
            float across = (x - (toPrevious.m00 * x + toPrevious.m01 * y + toPrevious.m03)) * width * scale * .5f;
            float up = (y - (toPrevious.m10 * x + toPrevious.m11 * y + toPrevious.m13)) * height * scale * .5f;
            if (!(across * across + up * up <= .49f * .49f)) return false;
        }
        return true;
    }

    // game holds the game's own passes and the radius.
    internal static void Draw(RenderTexture source, RenderTexture output, RenderTexture depth, Material game, Texture noise, float jitter,
        float softness, bool still)
    {
        Graphics.Blit(speed, tiles, game, GameTiles);
        // A new number instead of clearing the old answer.
        stamp = stamp % 8388607 + 1;
        var gather = stockGather ? game : material;
        gather.SetFloat(FilterChain.Jitter, jitter);
        gather.SetFloat(FilterChain.SoftZ, softness);
        gather.SetTexture(FilterChain.Noise, noise);
        if (!stockGather) material.SetFloat(stampId, stamp);
        if (commands == null || !ReferenceEquals(depth, depthTexture)) Record(depth);
        Graphics.ExecuteCommandBuffer(commands);
        if (stockGather)
        {
            game.SetTexture(FilterChain.Velocity, speed);
            game.SetTexture(FilterChain.Neighbours, near);
            Graphics.Blit(source, output, game, 4);
            return;
        }
        Graphics.Blit(source, output, material, still ? StillPass : MovingPass);
        Graphics.Blit(source, output, material, DeepPass);
    }

    private static void Record(RenderTexture depth)
    {
        depthTexture = depth;
        commands ??= new CommandBuffer { name = "Potato motion blur" };
        commands.Clear();
        void Cover(int pass) => commands.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3);
        // The colours stay as they are. The depth test finds the pixels that something stands in.
        if (!stockGather)
        {
            commands.SetRenderTarget(speed, depth);
            commands.SetRandomWriteTarget(1, seen);
            Cover(SeenPass);
            commands.ClearRandomWriteTargets();
        }
        commands.SetRenderTarget(near);
        Cover(NearPass);
    }

    internal static void Release()
    {
        commands?.Release();
        commands = null;
        depthTexture = null;
        foreach (var image in new[] { speed, tiles, near, seen })
        {
            if (!image) continue;
            image.Release();
            Object.DestroyImmediate(image);
        }
        speed = tiles = near = seen = null;
    }

    internal static void Shutdown()
    {
        Release();
        if (material) Object.DestroyImmediate(material);
        tested = false;
    }
}
