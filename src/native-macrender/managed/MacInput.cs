using System;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Cs2Mac
{
    // macOS scroll units for the camera. The game's Camera/Zoom mouse binding scales <Mouse>/scroll/y by 0.000125, tuned for
    // Windows where one wheel notch is 120. On macOS Unity reports 25 per notch (1.25 per trackpad pixel), measured in run
    // cam-3, so zoom was ~4.8x slower than on Windows. The binding's processors are overridden with the scale multiplied
    // by 120/25 (CS2_MAC_ZOOMSCALE overrides the factor). Re-checked every 2 s: the game re-applies its own binding overrides
    // when key bindings are loaded or changed.
    public static class MacInput
    {
        static float s_T; static string s_Applied; static bool s_Broken;
        static readonly float s_Factor = float.TryParse(Environment.GetEnvironmentVariable("CS2_MAC_ZOOMSCALE"), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && f > 0 ? f : 120f / 25f;

        static readonly bool s_Off = Environment.GetEnvironmentVariable("CS2_MAC_NOZOOMFIX") == "1";
        public static void Tick()
        {
            if (s_Off || s_Broken || Time.realtimeSinceStartup - s_T < 2f) return;
            s_T = Time.realtimeSinceStartup;
            try
            {
                var im = Game.Input.InputManager.instance;
                var asset = im?.GetType().GetField("m_ActionAsset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(im) as InputActionAsset;
                var zoom = asset?.FindAction("Camera/Zoom");
                if (zoom == null) return;
                for (int i = 0; i < zoom.bindings.Count; i++)
                {
                    var b = zoom.bindings[i];
                    if (!b.isComposite) continue;
                    // the composite whose part is <Mouse>/scroll/y
                    bool mouse = i + 1 < zoom.bindings.Count && zoom.bindings[i + 1].isPartOfComposite && zoom.bindings[i + 1].effectivePath == "<Mouse>/scroll/y";
                    if (!mouse) continue;
                    string orig = b.processors ?? "", eff = b.effectiveProcessors ?? "";
                    string want = Scale(orig);
                    if (eff == want) return;
                    zoom.ApplyBindingOverride(i, new InputBinding { overrideProcessors = want });
                    if (s_Applied != want) { s_Applied = want; Debug.Log($"[cs2-mac] camera zoom: macOS scroll scaled x{s_Factor:F2} ('{orig}' -> '{want}')"); }
                    return;
                }
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] mac input: " + e.Message); }
        }

        // CameraZoom(...,m_Scale=0.000125) -> m_Scale * factor, for every CameraZoom processor of the mouse composite
        static string Scale(string procs) =>
            System.Text.RegularExpressions.Regex.Replace(procs, @"(CameraZoom\([^)]*?m_Scale=)([-0-9.eE+]+)",
                m => m.Groups[1].Value + (float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * s_Factor).ToString("R", CultureInfo.InvariantCulture));
    }
}
