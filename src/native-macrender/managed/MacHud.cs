using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Cs2Mac
{
    // Every frame (from MacGraphicsSettings.WaterBefore, i.e. Application.onBeforeRender):
    //  1. Mouse over UI. cohtml raises View.OnNodeMouseEvent for each mouse event and the game sets
    //     InputManager.mouseOverUI = (target is not <body>) (GameUISystem.OnNodeMouseEvent). Our WebKit UI host never raised it,
    //     so the flag stayed false and a click on a menu also reached the world tool (placed roads/buildings under panels).
    //     The page now reports the element under the cursor (macos_host.mm kInputDispatch -> cs2_ui_mouse_over); copied here.
    //  2. Performance HUD (native view in the UI plugin, hud.mm; Fn+F3): frame time every frame, fps/resolution 4x a second.
    public static class MacHud
    {
        [DllImport("cohtml_Unity3DPlugin")] static extern int cs2_ui_mouse_over();
        [DllImport("cohtml_Unity3DPlugin")] static extern void cs2hud_frame(float ms);
        [DllImport("cohtml_Unity3DPlugin")] static extern void cs2hud_info(float rendered, float shown, int fg, float scale, int w, int h, string upscaler);
        [DllImport("NVUnityPlugin")] static extern void CS2FG_Totals(out long real, out long shown);

        static bool s_OverBroken, s_HudBroken, s_FgMissing;
        static readonly bool s_NoOver = Environment.GetEnvironmentVariable("CS2_MAC_NOOVERUI") == "1";
        static float s_InfoT; static int s_Frames; static long s_Real0, s_Shown0; static float s_T0;

        public static void Tick()
        {
            MacLoadScreen.Tick();
            OverUI();
            Hud();
        }

        static void OverUI()
        {
            if (s_NoOver || s_OverBroken) return;
            try
            {
                var im = Game.Input.InputManager.instance;
                if (im == null || im.activeControlScheme != Game.Input.InputManager.ControlScheme.KeyboardAndMouse) return;
                bool over = cs2_ui_mouse_over() != 0;
                if (im.mouseOverUI != over) im.mouseOverUI = over;
            }
            catch (Exception e) { s_OverBroken = true; Debug.LogWarning("[cs2-mac] mouse-over-UI sync: " + e.Message); }
        }

        static void Hud()
        {
            if (s_HudBroken) return;
            try
            {
                cs2hud_frame(Time.unscaledDeltaTime * 1000f);
                s_Frames++;
                float now = Time.realtimeSinceStartup;
                if (now - s_InfoT < 0.25f) return;
                float dt = now - s_T0;
                float rendered = dt > 0 ? s_Frames / dt : 0, shown = 0;
                bool fg = MacGraphicsSettings.Instance.FrameGenActive;
                if (fg && !s_FgMissing)
                {
                    try
                    {
                        CS2FG_Totals(out long r, out long sh);
                        if (s_T0 > 0 && dt > 0 && sh > s_Shown0) shown = (sh - s_Shown0) / dt;
                        s_Real0 = r; s_Shown0 = sh;
                    }
                    catch (EntryPointNotFoundException) { s_FgMissing = true; }
                }
                float scale = MacGraphicsSettings.Instance.CurrentRenderScale;
                cs2hud_info(rendered, shown, fg ? 1 : 0, scale, Screen.width, Screen.height, MacGraphicsSettings.Instance.UpscalerName);
                s_InfoT = now; s_T0 = now; s_Frames = 0;
            }
            catch (Exception e) { s_HudBroken = true; Debug.LogWarning("[cs2-mac] performance HUD: " + e.Message); }
        }
    }
}
