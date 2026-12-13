using System;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cs2Mac
{
    // Camera input diagnostics: once a city is loaded, log every camera action's bindings and processors (scale and platform
    // parameters decide how fast the camera moves), then log what macOS delivers (scroll, mouse delta, action values).
    // CS2_MAC_INPUTDIAG=1. Optional self-test CS2_MAC_INPUTTEST=1: queue wheel notches and a held key, log the camera's response.
    public static class InputDiag
    {
        static readonly bool s_On = Environment.GetEnvironmentVariable("CS2_MAC_INPUTDIAG") == "1";
        static bool s_Dumped; static float s_LogT;
        static Vector2 s_Scroll, s_Delta; static int s_ScrollN;

        public static void Tick()
        {
            if (!s_On) return;
            try
            {
                var gm = Game.SceneFlow.GameManager.instance;
                if (!s_Dumped && gm != null && (gm.gameMode & Game.GameMode.Game) != 0 && !gm.isGameLoading) { s_Dumped = true; Dump(); }
                TestTick();
                var m = Mouse.current;
                if (m != null) { var sc = m.scroll.ReadValue(); if (sc != Vector2.zero) { s_Scroll += sc; s_ScrollN++; } s_Delta += m.delta.ReadValue(); }
                if (Time.realtimeSinceStartup - s_LogT > 1f)
                {
                    s_LogT = Time.realtimeSinceStartup;
                    if (s_ScrollN > 0 || s_Delta.sqrMagnitude > 0)
                    {
                        var sb = new StringBuilder($"[cs2-mac] input/s: scroll sum {s_Scroll} in {s_ScrollN} frames, mouse delta sum {s_Delta}, dt {Time.deltaTime:F4}");
                        var im2 = Game.Input.InputManager.instance;
                        var asset2 = im2?.GetType().GetField("m_ActionAsset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(im2) as InputActionAsset;
                        if (asset2 != null) foreach (var a in asset2.actionMaps.Where(x => x.name.Contains("Camera")).SelectMany(x => x.actions))
                            try { sb.Append($" | {a.name}={a.ReadValueAsObject()}"); } catch { }
                        Debug.Log(sb.ToString());
                    }
                    s_Scroll = Vector2.zero; s_Delta = Vector2.zero; s_ScrollN = 0;
                }
            }
            catch (Exception e) { Debug.LogWarning("[cs2-mac] input diag: " + e.Message); }
        }

        // Self-test (CS2_MAC_INPUTTEST=1): measure the camera's response to injected input.
        static readonly bool s_Test = Environment.GetEnvironmentVariable("CS2_MAC_INPUTTEST") == "1";
        static float s_TestT = -1; static int s_Step; static Vector3 s_P0; static float s_Z0;
        static Game.CameraController Ctl => Unity.Entities.World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>()?.gamePlayController;
        static void TestTick()
        {
            if (!s_Test || !s_Dumped) return;
            var c = Ctl; if (c == null) return;
            float t = Time.realtimeSinceStartup;
            if (s_TestT < 0) { s_TestT = t + 5; return; }
            if (t < s_TestT) return;
            switch (s_Step)
            {
                case 0: c.zoom = 400; s_TestT = t + 2; s_Step++; break;
                case 1: s_P0 = c.pivot; s_Z0 = c.zoom; InputSystem.QueueStateEvent(Keyboard.current, new UnityEngine.InputSystem.LowLevel.KeyboardState(Key.W)); s_TestT = t + 2; s_Step++; break;
                case 2: Debug.Log($"[cs2-mac] input test: focused={Application.isFocused} wPressed={Keyboard.current.wKey.isPressed} cameraMap={(Game.Input.InputManager.instance != null)} move={ReadMove()}"); InputSystem.QueueStateEvent(Keyboard.current, new UnityEngine.InputSystem.LowLevel.KeyboardState()); s_TestT = t + 1.5f; s_Step++;
                        Debug.Log($"[cs2-mac] input test: W held 2 s at zoom {s_Z0:F0}: pivot moved {(c.pivot - s_P0).magnitude:F0} m ({(c.pivot - s_P0).magnitude / 2 / s_Z0:F2} x zoom per second), dt {Time.deltaTime:F4}"); break;
                case 3: s_Z0 = c.zoom; InputSystem.QueueDeltaStateEvent(Mouse.current.scroll, new Vector2(0, -25)); s_TestT = t + 1.5f; s_Step++; break;
                case 4: Debug.Log($"[cs2-mac] input test: scroll -25 (one macOS wheel notch): zoom {s_Z0:F1} -> {c.zoom:F1}"); s_Z0 = c.zoom; InputSystem.QueueDeltaStateEvent(Mouse.current.scroll, new Vector2(0, -120)); s_TestT = t + 1.5f; s_Step++; break;
                case 5: Debug.Log($"[cs2-mac] input test: scroll -120 (one Windows notch): zoom {s_Z0:F1} -> {c.zoom:F1}; scrollDeltaBehavior={InputSystem.settings.scrollDeltaBehavior}"); s_Step++; break;
            }
        }

        static string ReadMove()
        {
            var im = Game.Input.InputManager.instance;
            var asset = im?.GetType().GetField("m_ActionAsset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(im) as InputActionAsset;
            var a = asset?.FindAction("Camera/Move");
            return a == null ? "none" : $"enabled={a.enabled} value={a.ReadValue<Vector2>()} mapEnabled={a.actionMap.enabled}";
        }

        static void Dump()
        {
            var sb = new StringBuilder("[cs2-mac] camera input bindings (platform " + Application.platform + "):");
            var im = Game.Input.InputManager.instance;
            var asset = im?.GetType().GetField("m_ActionAsset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(im) as InputActionAsset;
            var maps = asset != null ? asset.actionMaps.ToList() : InputSystem.ListEnabledActions().Select(a => a.actionMap).Where(x => x != null).Distinct().ToList();
            sb.Append(asset != null ? $" asset {asset.name} ({asset.actionMaps.Count} maps)" : " (game asset not found)");
            foreach (var map in maps.Where(x => x.name == "Camera" || x.name.Contains("Camera")))
                foreach (var a in map.actions)
                {
                    sb.Append($"\n  {map.name}/{a.name} ({a.type}, {a.expectedControlType}) processors='{a.processors}'");
                    foreach (var b in a.bindings) sb.Append($"\n     {(b.isPartOfComposite ? "  " : "")}{b.effectivePath} '{b.effectiveProcessors}' {(b.isComposite ? "[composite]" : "")}");
                }
            sb.Append("\n  maps: " + string.Join(",", maps.Select(x => x.name)));
            Debug.Log(sb.ToString());
        }
    }
}
