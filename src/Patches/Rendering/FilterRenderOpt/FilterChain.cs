using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityStandardAssets.ImageEffects;

namespace Potato;

// Runs the main camera's filters with fewer passes while EngineLoop is active. Only passes that cannot change a pixel
// are dropped: copies between images of one size, filters at a neutral value, and a depth pass that nothing reads.
// No shader is added, so every graphics API takes the same path. FilterFusion joins the last bloom pass with the next filters.
internal static class FilterChain
{
    private static readonly int invViewProj = Shader.PropertyToID("_InvViewProj"), prevViewProj = Shader.PropertyToID("_PrevViewProj"),
        toPrev = Shader.PropertyToID("_ToPrevViewProjCombined"), maxVelocityId = Shader.PropertyToID("_MaxVelocity"),
        minVelocityId = Shader.PropertyToID("_MinVelocity"), velocityScaleId = Shader.PropertyToID("_VelocityScale"),
        tiles = Shader.PropertyToID("_TileTexDebug"),
        medium = Shader.PropertyToID("_MediumBloom"), large = Shader.PropertyToID("_LargeBloom"), param1 = Shader.PropertyToID("_Param1");
    // MotionPasses uses the same names.
    internal static readonly int MaxRadius = Shader.PropertyToID("_MaxRadiusOrKInPaper"), Jitter = Shader.PropertyToID("_Jitter"),
        Noise = Shader.PropertyToID("_NoiseTex"), Velocity = Shader.PropertyToID("_VelTex"),
        Neighbours = Shader.PropertyToID("_NeighbourMaxTex"), SoftZ = Shader.PropertyToID("_SoftZDistance");

    private static readonly AccessTools.FieldRef<CameraMotionBlur, Material> motionMaterial =
        AccessTools.FieldRefAccess<CameraMotionBlur, Material>("motionBlurMaterial");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, Camera> motionCamera =
        AccessTools.FieldRefAccess<CameraMotionBlur, Camera>("_camera");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, Matrix4x4> previous =
        AccessTools.FieldRefAccess<CameraMotionBlur, Matrix4x4>("prevViewProjMat"), current =
        AccessTools.FieldRefAccess<CameraMotionBlur, Matrix4x4>("currentViewProjMat");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, int> lastFrame =
        AccessTools.FieldRefAccess<CameraMotionBlur, int>("prevFrameCount");
    private static readonly AccessTools.FieldRef<CameraMotionBlur, bool> wasActive =
        AccessTools.FieldRefAccess<CameraMotionBlur, bool>("wasActive");
    private static readonly Action<CameraMotionBlur> project = Call<CameraMotionBlur>("CalculateViewProjection"),
        remember = Call<CameraMotionBlur>("Remember");
    private static readonly AccessTools.FieldRef<VideoBloom, Material> bloomMaterial =
        AccessTools.FieldRefAccess<VideoBloom, Material>("videoBloomMaterial");
    private static readonly Func<VideoBloom, float, float> blurScale = (Func<VideoBloom, float, float>)Delegate.CreateDelegate(
        typeof(Func<VideoBloom, float, float>), AccessTools.DeclaredMethod(typeof(VideoBloom), "videoBlurGetMaxScaleFor"));
    private static readonly AccessTools.FieldRef<CameraFilterPackLegacy_Light_Water2, float> waterTime =
        AccessTools.FieldRefAccess<CameraFilterPackLegacy_Light_Water2, float>("TimeX");
    private static readonly AccessTools.FieldRef<CameraFilterPackLegacy_Color_Chromatic_Aberration, float> aberrationTime =
        AccessTools.FieldRefAccess<CameraFilterPackLegacy_Color_Chromatic_Aberration, float>("TimeX");

    private static Shader waterShader, aberrationShader;
    private static bool motion, bloom, water, aberration;
    private static Camera shallow, main;
    private static bool noDepth, shallowable;
    private static int components;
    private static GraphicsFormat pair, hdr;
    private static readonly List<MonoBehaviour> readers = new();

    private static Action<T> Call<T>(string name) =>
        (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), AccessTools.DeclaredMethod(typeof(T), name, Type.EmptyTypes));

    private static readonly Dictionary<Type, string> guards = new()
    {
        [typeof(CameraMotionBlur)] = nameof(Motion), [typeof(VideoBloom)] = nameof(Bloom),
        [typeof(CameraFilterPackLegacy_Light_Water2)] = nameof(Water),
        [typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration)] = nameof(Aberration)
    };

    internal static void Apply(HarmonyLib.Harmony harmony)
    {
        // FilterRenderOptModule already rewrites the other two and adds their guard itself.
        foreach (var type in new[] { typeof(CameraMotionBlur), typeof(VideoBloom) })
            harmony.Patch(FilterGpuPassModule.Render(type), transpiler: new HarmonyMethod(typeof(FilterChain), nameof(Guard)));
    }

    // Asks inside the body, not in a prefix, so every other hook still sees each call. FilterFusion may replace both images:
    // for the two filters here that FilterRenderOptModule rewrites, its prefix has already done so by then.
    internal static IEnumerable<CodeInstruction> Guard(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(instructions);
        if (!guards.TryGetValue(original.DeclaringType, out var ask)) return code;
        var stock = generator.DefineLabel();
        code[0].labels.Add(stock);
        code.InsertRange(0, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0), new(OpCodes.Ldarga_S, (byte)1), new(OpCodes.Ldarga_S, (byte)2),
            CodeInstruction.Call(typeof(FilterChain), ask),
            new(OpCodes.Brtrue, stock), new(OpCodes.Ret)
        });
        return code;
    }

    // Once for each Play, before the first beat.
    internal static void Prepare()
    {
        End();
        static bool Own(Type type) => RenderGuard.Private(FilterGpuPassModule.Render(type));
        bool on = FilterRenderOptModule.Installed;
        motion = on && Own(typeof(CameraMotionBlur));
        bloom = on && Own(typeof(VideoBloom)) && RenderGuard.Exclusive(AccessTools.DeclaredMethod(typeof(VideoBloom), "BloomBlit"));
        water = on && Own(typeof(CameraFilterPackLegacy_Light_Water2));
        aberration = on && Own(typeof(CameraFilterPackLegacy_Color_Chromatic_Aberration));
        pair = GraphicsFormatUtility.GetGraphicsFormat(SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGHalf)
            ? RenderTextureFormat.RGHalf : RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Default);
        waterShader = Shader.Find("CameraFilterPackLegacy/Light_Water2");
        aberrationShader = Shader.Find("CameraFilterPackLegacy/Color_Chromatic_Aberration");
        main = scrCamera.instance ? scrCamera.instance.camobj : null;
        shallowable = on && main && !QualitySettings.softParticles;
        readers.Clear();
        if (!shallowable) return;
        components = main.gameObject.GetComponentCount();
        // The legacy filters never read depth.
        foreach (var script in main.GetComponents<MonoBehaviour>())
        {
            if (!script || script is scrCamera or VideoBloom or ScreenTile or ScreenScroll ||
                script.GetType().Name.StartsWith("CameraFilterPackLegacy_", StringComparison.Ordinal)) continue;
            readers.Add(script);
        }
    }

    // The motion blur turns the depth texture on and never off again. Skip that pass while nothing reads it.
    // Keep it for the blur itself: a constant texture in its place samples slower than the pass costs.
    internal static void Begin()
    {
        if (!shallowable || !main || main.depthTextureMode != DepthTextureMode.Depth ||
            main.gameObject.GetComponentCount() != components) return;
        foreach (var script in readers)
            if (script && script.enabled && !(script is CameraMotionBlur blur && Still(blur))) return;
        main.depthTextureMode = DepthTextureMode.None;
        shallow = main;
        noDepth = true;
    }

    internal static void End()
    {
        if (!noDepth) return;
        noDepth = false;
        if (shallow) shallow.depthTextureMode |= DepthTextureMode.Depth;
        shallow = null;
    }

    private static bool Reconstructs(CameraMotionBlur fx)
    {
        if (!EngineLoop.Active || !motion || !motionCamera(fx) ||
            fx.filterType != CameraMotionBlur.MotionBlurFilter.Reconstruction || fx.preview || fx.showVelocity ||
            fx.excludeLayers.value != 0) return false;
        var material = motionMaterial(fx);
        return material && ReferenceEquals(material.shader, fx.shader);
    }

    // Without a length, the blur of every pixel is the pixel itself.
    internal static bool Still(CameraMotionBlur fx) => fx.velocityScale == 0f && Reconstructs(fx);

    // What a blur does besides drawing: it keeps this frame's view for the next one.
    internal static void Remember(CameraMotionBlur fx, RenderTexture source)
    {
        if (source.wrapMode != TextureWrapMode.Clamp) source.wrapMode = TextureWrapMode.Clamp;
        if (source.filterMode != FilterMode.Bilinear) source.filterMode = FilterMode.Bilinear;
        Follow(fx);
        Keep(fx);
    }

    // True when a frame that nobody sees needs no more than Follow.
    internal static bool Follows(CameraMotionBlur fx) => Reconstructs(fx);

    internal static void Follow(CameraMotionBlur fx, bool keep)
    {
        Follow(fx);
        if (keep) Keep(fx);
    }

    private static void Follow(CameraMotionBlur fx)
    {
        project(fx);
        bool active = fx.gameObject.activeInHierarchy;
        if (active && !wasActive(fx)) remember(fx);
        wasActive(fx) = active;
    }

    private static void Keep(CameraMotionBlur fx)
    {
        if (Time.frameCount == lastFrame(fx)) return;
        lastFrame(fx) = Time.frameCount;
        remember(fx);
    }

    private static bool Motion(CameraMotionBlur fx, ref RenderTexture source, ref RenderTexture output)
    {
        if (!FilterFusion.Render(fx, ref source, ref output)) return false;
        if (!source || !Reconstructs(fx)) return true;
        if (fx.velocityScale == 0f)
        {
            if (!Copy(source, output)) Graphics.Blit(source, output);
            Remember(fx, source);
            return false;
        }
        var material = motionMaterial(fx);

        int down = fx.velocityDownsample, width = Divide(source.width, down), height = Divide(source.height, down);
        fx.maxVelocity = Mathf.Min(Mathf.Max(2f, fx.maxVelocity), 10f);
        int columns = Divide(width, (int)fx.maxVelocity), rows = Divide(height, (int)fx.maxVelocity);
        float radius = width / columns, softness = Mathf.Max(0.00025f, fx.softZDistance);
        var depth = MotionPasses.Depth(fx, motionCamera(fx), source);
        var speed = depth ? MotionPasses.Prepare(width, height, columns, rows, pair) : null;
        bool own = speed;
        if (!own) speed = Rent(width, height, pair);
        if (fx.noiseTexture && fx.noiseTexture.filterMode != FilterMode.Point) fx.noiseTexture.filterMode = FilterMode.Point;
        if (source.wrapMode != TextureWrapMode.Clamp) source.wrapMode = TextureWrapMode.Clamp;

        Follow(fx);
        var inverse = Matrix4x4.Inverse(current(fx));
        ref var before = ref previous(fx);
        var view = before * inverse;
        material.SetMatrix(toPrev, view);
        material.SetFloat(maxVelocityId, radius);
        material.SetFloat(MaxRadius, radius);
        material.SetFloat(velocityScaleId, fx.velocityScale);
        if (own)
        {
            Graphics.Blit(source, speed, material, 0);
            Keep(fx);
            if (source.filterMode != FilterMode.Bilinear) source.filterMode = FilterMode.Bilinear;
            MotionPasses.Draw(source, output, depth, material, fx.noiseTexture, fx.jitter, softness,
                MotionPasses.Still(view, width, height, fx.velocityScale));
            return false;
        }
        RenderTexture tile = Rent(columns, rows, pair), near = Rent(columns, rows, pair);
        material.SetMatrix(invViewProj, inverse);
        material.SetMatrix(prevViewProj, before);
        material.SetFloat(minVelocityId, fx.minVelocity);
        material.SetFloat(Jitter, fx.jitter);
        material.SetFloat(SoftZ, softness);
        material.SetTexture(Noise, fx.noiseTexture);
        material.SetTexture(Velocity, speed);
        material.SetTexture(Neighbours, near);
        material.SetTexture(tiles, tile);
        Graphics.Blit(source, speed, material, 0);
        Keep(fx);
        if (source.filterMode != FilterMode.Bilinear) source.filterMode = FilterMode.Bilinear;
        Graphics.Blit(speed, tile, material, 2);
        Graphics.Blit(tile, near, material, 3);
        Graphics.Blit(source, output, material, 4);
        RenderTexture.ReleaseTemporary(speed);
        RenderTexture.ReleaseTemporary(tile);
        RenderTexture.ReleaseTemporary(near);
        return false;
    }

    private static int Divide(int x, int by) => (x + by - 1) / by;

    private static RenderTexture Rent(int width, int height, GraphicsFormat format, FilterMode filter = FilterMode.Point)
    {
        var image = RenderTexture.GetTemporary(width, height, 0, format);
        if (image.filterMode != filter) image.filterMode = filter;
        if (image.wrapMode != TextureWrapMode.Clamp) image.wrapMode = TextureWrapMode.Clamp;
        return image;
    }

    // Joins the last pass with the next filters where it can.
    private static bool Bloom(VideoBloom fx, ref RenderTexture source, ref RenderTexture output)
    {
        if (!FilterFusion.Render(fx, ref source, ref output)) return false;
        if (!Glows(fx, source)) return true;
        Glow(fx, source, out var blurred, out var other);
        var material = bloomMaterial(fx);
        material.SetTexture(medium, blurred);
        material.SetTexture(large, other);
        material.SetVector(ShaderPropertyIds.Param0, Amounts(fx));
        material.SetVector(param1, Tint(fx));
        Graphics.Blit(source, output, material, fx.BlendMode == VideoBloom.BlendingMode.Screen ? 4 : 3);
        if (blurred) RenderTexture.ReleaseTemporary(blurred);
        if (other) RenderTexture.ReleaseTemporary(other);
        return false;
    }

    internal static Vector4 Amounts(VideoBloom fx) => new(0.5f * fx.MasterAmount * fx.MediumAmount, 0.5f * fx.MasterAmount * fx.LargeAmount);

    internal static Vector4 Tint(VideoBloom fx) => new(fx.Tint.r, fx.Tint.g, fx.Tint.b, 1f);

    // False when the stock method must run.
    internal static bool Glows(VideoBloom fx, RenderTexture source)
    {
        if (!EngineLoop.Active || !bloom || !source || fx.MediumAmount == 0f && fx.LargeAmount == 0f || fx.MasterAmount == 0f) return false;
        float scale = 198f / source.height;
        return bloomMaterial(fx) && scale <= 0.99f && fx.KernelSize * fx.MediumKernelScale * scale != 0f &&
            (int)(scale * source.width) != 0 && (int)(scale * source.height) != 0;
    }

    // The stock passes up to the last one, without the copy of the bright parts before the blur. The caller releases both images.
    internal static void Glow(VideoBloom fx, RenderTexture source, out RenderTexture blurred, out RenderTexture other)
    {
        var material = bloomMaterial(fx);
        float scale = 198f / source.height;
        int width = (int)(scale * source.width), height = (int)(scale * source.height);
        float small = fx.KernelSize * fx.MediumKernelScale * scale, wide = fx.KernelSize * fx.LargeKernelScale * scale;

        var shrunk = Get(2 * width, 2 * height);
        Graphics.Blit(source, shrunk);
        var image = Get(width, height);
        blurred = fx.MediumAmount != 0f ? Get(width, height) : null;
        other = fx.LargeAmount != 0f ? Get(width, height) : null;
        material.SetFloat(ShaderPropertyIds.Param2, fx.Threshold);
        Graphics.Blit(shrunk, image, material, 2);
        RenderTexture.ReleaseTemporary(shrunk);

        Blur(fx, image, blurred, other, small, wide >= small ? wide : small);
    }

    private static RenderTexture Get(int width, int height)
    {
        if (hdr == GraphicsFormat.None) hdr = GraphicsFormatUtility.GetGraphicsFormat(RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Default);
        return Rent(width, height, hdr, FilterMode.Bilinear);
    }

    // VideoBloom.BloomBlit releases an image that it still reads. This makes the same passes.
    internal static void BlurCopy(VideoBloom fx, RenderTexture source, RenderTexture blurred, RenderTexture other, float small, float wide)
    {
        var image = Get(source.width, source.height);
        Graphics.Blit(source, image);
        Blur(fx, image, blurred, other, small, wide);
    }

    // The wide blur goes on from the last image of the small one. Releases the image.
    private static void Blur(VideoBloom fx, RenderTexture image, RenderTexture blurred, RenderTexture other, float small, float wide)
    {
        var material = bloomMaterial(fx);
        float reach = blurScale(fx, blurred ? small : wide), step = 1f, sign = (int)reach != 0 ? 1f : -1f;
        int i = 0;
        RenderTexture scratch = null;
        int passes = (blurred ? 1 : 0) + (other ? 1 : 0);
        for (int pass = 0; pass < passes; pass++)
        {
            RenderTexture dst = pass == 0 && blurred ? blurred : other;
            if (pass == 1) reach = blurScale(fx, wide);
            for (; i < (int)reach; i++)
            {
                sign = i % 2 == 0 ? 1f : -1f;
                material.SetVector(ShaderPropertyIds.Param0, Kernel(sign, step));
                scratch ??= Get(image.width, image.height);
                Graphics.Blit(image, scratch, material, 0);
                (image, scratch) = (scratch, image);
                step *= 1.4142135f;
            }
            material.SetVector(ShaderPropertyIds.Param0, Kernel(-sign, step));
            material.SetFloat(ShaderPropertyIds.Param2, reach - (int)reach);
            Graphics.Blit(image, dst, material, 1);
        }
        if (scratch) RenderTexture.ReleaseTemporary(scratch);
        RenderTexture.ReleaseTemporary(image);
    }

    private static Vector4 Kernel(float sign, float scale) =>
        new(sign * scale * 1.3333334f, scale * (1f / 3f), sign * scale * (1f / 3f), -scale * 1.3333334f);

    // Without intensity the waves cancel out and every pixel reads itself.
    private static bool Water(CameraFilterPackLegacy_Light_Water2 fx, ref RenderTexture source, ref RenderTexture output)
    {
        if (fx.Intensity != 0f || !EngineLoop.Active || !water ||
            !ReferenceEquals(fx.SCShader, waterShader) || !Copy(source, output)) return true;
        Advance(ref waterTime(fx));
        return false;
    }

    private static bool Aberration(CameraFilterPackLegacy_Color_Chromatic_Aberration fx, ref RenderTexture source, ref RenderTexture output)
    {
        if (fx.Offset != 0f || !EngineLoop.Active || !aberration ||
            !ReferenceEquals(fx.SCShader, aberrationShader) || !Copy(source, output)) return true;
        Advance(ref aberrationTime(fx));
        return false;
    }

    private static void Advance(ref float time)
    {
        time += Time.deltaTime;
        if (time > 100f) time = 0f;
    }

    internal static bool Copy(RenderTexture source, RenderTexture output)
    {
        if (!source || !output || source.width != output.width || source.height != output.height ||
            source.graphicsFormat != output.graphicsFormat || source.antiAliasing != 1 || output.antiAliasing != 1 ||
            (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0) return false;
        Graphics.CopyTexture(source, 0, 0, output, 0, 0);
        // Unity expects a filter to leave its output bound.
        RenderTexture.active = output;
        return true;
    }
}
