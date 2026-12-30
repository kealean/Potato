using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
#if UMM
using UnityModManagerNet;
#endif
using static Potato.GameplayIL;

namespace Potato;

// UI work with no visible or readable result while a chart plays. Only acts while EngineLoop is active.
internal static class IdleUi
{
    private const float HoverInterval = 1f / 60;
    private static readonly Action<EventSystem> Process =
        (Action<EventSystem>)Delegate.CreateDelegate(typeof(Action<EventSystem>), Method<EventSystem>("Update"));
    private static readonly AccessTools.FieldRef<BaseInputModule, BaseInput> InputOverride =
        AccessTools.FieldRefAccess<BaseInputModule, BaseInput>("m_InputOverride");

    private static readonly Dictionary<Component, Canvas[]> hidden = new(RefComparer<Component>.Instance);
    private static bool events, forced, busy;
    private static int skippedFrame = -1;
    private static float nextHover;
    private static Vector3 pointer;

#if UMM
    private static UnityModManager.UI manager;
    private static bool managerLayout;
    private static readonly System.Reflection.FieldInfo Popups = AccessTools.Field(typeof(UnityModManager.UI), "mPopupList");
    private static readonly System.Reflection.FieldInfo Windows =
        AccessTools.Field(AccessTools.TypeByName("UnityModManagerNet.UnityModManager+UI+Window_GUI") ??
            AccessTools.TypeByName("UnityModManagerNet.UnityModManager+Window_GUI"), "mList");
    private static IList popups, windows;
#endif
    private static scnEditor editor;
    private static AsyncInputManager input;
    private static bool editorLayout, inputLayout;

    // MelonLoader draws every mod through one component, which stays even if none of them draws.
    private static MonoBehaviour melons;
    private static bool melonLayout, melonsDraw;
    private static object melonEvent, melonActions;
    private static AccessTools.FieldRef<object, Array> actions;

    internal static void Install(HarmonyLib.Harmony harmony)
    {
        static HarmonyMethod Hook(string name) => new(typeof(IdleUi), name);
        harmony.Patch(Method<EventSystem>("Update"), prefix: Hook(nameof(Pointer)));
        harmony.Patch(Method<EventSystem>(nameof(EventSystem.IsPointerOverGameObject), typeof(int)), prefix: Hook(nameof(Hover)));
        harmony.Patch(Method<RectMask2D>(nameof(RectMask2D.PerformClipping)), prefix: Hook(nameof(Clip)));
        harmony.Patch(Method<ScrollRect>("LateUpdate"), prefix: Hook(nameof(Scroll)));
    }

    internal static void Prepare(MonoBehaviour[] scripts)
    {
        busy = true;
        hidden.Clear();
        if (ADOBase.isLevelEditor)
        {
            Collect<RectMask2D>(nameof(RectMask2D.PerformClipping), scripts);
            Collect<ScrollRect>("LateUpdate", scripts);
        }
        // The only OnGUI body of these two is a debug label at a fixed position.
        input = RenderGuard.Exclusive(Method<AsyncInputManager>("OnGUI")) ? UnityEngine.Object.FindAnyObjectByType<AsyncInputManager>(FindObjectsInactive.Include) : null;
        editor = ADOBase.isLevelEditor && RenderGuard.Exclusive(Method<scnEditor>("OnGUI")) ? ADOBase.editor : null;
        FindMelons();
#if UMM
        manager = UnityModManager.UI.Instance;
        popups = manager && Popups != null ? Popups.GetValue(Popups.IsStatic ? null : manager) as IList : null;
        windows = Windows is { IsStatic: true } ? Windows.GetValue(null) as IList : null;
        if (popups == null || windows == null || !RenderGuard.Exclusive(Method<UnityModManager.UI>("OnGUI"))) manager = null;
#endif
    }

    private static void FindMelons()
    {
        melons = null;
        System.Reflection.FieldInfo component = null, gui = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string name = assembly.GetName().Name;
            if (name == "MelonLoader") gui = assembly.GetType("MelonLoader.MelonEvents")?.GetField("OnGUI");
            if (name is "MelonLoader" or "Mono" && (assembly.GetType("MelonLoader.Host") ?? assembly.GetType("MelonLoader.Support.Main")) is { } owner)
                component = AccessTools.DeclaredField(owner, "component") ?? component;
        }
        if (gui is not { IsStatic: true } || component is not { IsStatic: true } || component.GetValue(null) is not MonoBehaviour host || !host ||
            host.GetType().FullName is not ("MelonLoader.HostComponent" or "MelonLoader.Support.SM_Component") ||
            !RenderGuard.Exclusive(AccessTools.DeclaredMethod(host.GetType(), "OnGUI"))) return;
        var list = Array.Find(new[] { "cachedActions", "cachedActionsArray" }, x => AccessTools.Field(gui.FieldType, x) != null);
        if (list == null) return;
        actions ??= AccessTools.FieldRefAccess<object, Array>(AccessTools.Field(gui.FieldType, list));
        melonEvent = gui.GetValue(null);
        melonActions = null;
        melons = host;
    }

    // The list is replaced as a whole whenever a mod joins or leaves.
    private static bool MelonsDraw()
    {
        var now = actions(melonEvent);
        if (ReferenceEquals(now, melonActions)) return melonsDraw;
        melonActions = now;
        melonsDraw = true;
        foreach (var item in now)
            if (AccessTools.Field(item.GetType(), "del")?.GetValue(item) is not Delegate { Target: { } melon } draw || !Empty(draw.Method) ||
                !Empty(AccessTools.Method(melon.GetType(), "OnGUI", Type.EmptyTypes))) return true;
        return melonsDraw = false;
    }

    // MelonLoader also lists the mods that leave its own empty method as it is.
    private static bool Empty(System.Reflection.MethodInfo draw) => draw is { Name: "OnGUI", DeclaringType: { FullName: "MelonLoader.MelonBase" } } &&
        draw.GetMethodBody()?.GetILAsByteArray().Length <= 2 && RenderGuard.Exclusive(draw);

    private static void Layout(MonoBehaviour gui, bool needed, ref bool off)
    {
        if (needed && off) { off = false; gui.useGUILayout = true; }
        else if (!needed && !off && gui.useGUILayout) { off = true; gui.useGUILayout = false; }
    }

    private static void Collect<T>(string method, MonoBehaviour[] scripts) where T : Component
    {
        if (!RenderGuard.Exclusive(Method<T>(method))) return;
        foreach (var script in scripts)
        {
            if (script is not T item) continue;
            // A disabled canvas still leaves its nested canvases drawing.
            var parents = item.GetComponentsInParent<Canvas>(true);
            var children = item.GetComponentsInChildren<Canvas>(true);
            var all = new Canvas[parents.Length + children.Length];
            parents.CopyTo(all, 0);
            children.CopyTo(all, parents.Length);
            if (all.Length != 0) hidden.Add(item, all);
        }
    }

    // Skip IMGUI's layout pass where nothing uses automatic layout.
    internal static void BeforeGui()
    {
        if (!editorLayout && editor) Layout(editor, false, ref editorLayout);
        if (!inputLayout && input) Layout(input, false, ref inputLayout);
        if (melons) Layout(melons, MelonsDraw(), ref melonLayout);
#if UMM
        if (!manager) return;
        bool needed = manager.Opened || popups.Count != 0 || windows.Count != 0;
        // A mod can be switched on or add its window in the middle of an attempt.
        if (!needed)
            foreach (var mod in UnityModManager.modEntries)
                if (mod.OnFixedGUI != null) { needed = true; break; }
        Layout(manager, needed, ref managerLayout);
#endif
    }

    internal static void Release()
    {
        if (editorLayout && editor) editor.useGUILayout = true;
#if UMM
        if (managerLayout && manager) manager.useGUILayout = true;
#endif
        if (inputLayout && input) input.useGUILayout = true;
        if (melonLayout && melons) melons.useGUILayout = true;
        editorLayout = inputLayout = melonLayout = false;
#if UMM
        managerLayout = false;
#endif
        skippedFrame = -1;
        busy = true;
    }

    internal static void Forget() => hidden.Clear();

    // Another mod can patch these during a pause.
    internal static void Check()
    {
        events = RenderGuard.Exclusive(Method<EventSystem>("Update"));
        melonActions = null;
        if (hidden.Count != 0 && !(RenderGuard.Exclusive(Method<RectMask2D>(nameof(RectMask2D.PerformClipping))) &&
            RenderGuard.Exclusive(Method<ScrollRect>("LateUpdate")))) hidden.Clear();
    }

    // With a still pointer and nothing selected, Update only finds the same hover target again.
    private static bool Pointer(EventSystem __instance)
    {
        if (!EngineLoop.Active || !events || forced) return true;
        var position = Input.mousePosition;
        bool now = position != pointer || Input.touchCount != 0 || Input.mouseScrollDelta != Vector2.zero;
        pointer = position;
        // Both also count the mouse buttons.
        if (!now && Input.anyKey) now = Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2);
        // Presses can start and end inside one frame. Any other release follows a frame that was busy with the button.
        if (!now && (busy || Input.anyKeyDown)) now = Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2) ||
            Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1) || Input.GetMouseButtonUp(2);
        bool run = now || busy || __instance.currentSelectedGameObject || Time.unscaledTime >= nextHover ||
            !Stock(__instance.currentInputModule);
        busy = now;
        if (run) nextHover = Time.unscaledTime + HoverInterval;
        else skippedFrame = Time.frameCount;
        return run;
    }

    private static bool Stock(BaseInputModule module) => module &&
        (module.GetType() == typeof(CustomStandaloneInputModule) || module.GetType() == typeof(StandaloneInputModule)) &&
        InputOverride(module) is null;

    // A reader gets this frame's answer even if this frame's update was skipped.
    private static void Hover(EventSystem __instance)
    {
        if (skippedFrame != Time.frameCount) return;
        skippedFrame = -1;
        forced = true;
        try { Process(__instance); }
        finally { forced = false; }
    }

    // Bounds and scrollbars catch up on the first frame that is not skipped. Momentum has to run on.
    private static bool Scroll(ScrollRect __instance) => Clip(__instance) || __instance.velocity != Vector2.zero;

    // False while nothing under the canvas can be seen. The clipping registry keeps every pending change until the mask
    // is next clipped.
    private static bool Clip(Component __instance)
    {
        // Leaving play shows the editor again later in the same frame, before the loop is restored.
        if (!EngineLoop.Active || !hidden.TryGetValue(__instance, out var canvases) || !ADOBase.editor.playMode) return true;
        foreach (var canvas in canvases)
            if (!canvas || canvas.isActiveAndEnabled) return true;
        return false;
    }
}
