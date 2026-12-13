using System;
using System.Runtime.InteropServices;
using Game.SceneFlow;
using UnityEngine;

namespace Cs2Mac
{
    // Drives the native loading screen (native-macrender/loadscreen.mm) from the game's own loading state.
    // The native side already shows it from plugin load (engine boot, before any managed code runs). Here:
    //  - show it whenever the game activates an overlay screen (splash sequence, "Loading" = boot, save, new game, editor);
    //  - feed it the game's real loading progress;
    //  - hide it once no overlay screen has been active for a moment (the menu or the city is on screen).
    // The game paints these screens in its web UI, which stays blank while the main thread is busy loading: that was the black window.
    public static class MacLoadScreen
    {
        [DllImport("NVUnityPlugin")] static extern void CS2LS_Show(string status);
        [DllImport("NVUnityPlugin")] static extern void CS2LS_Set(string status, float progress);
        [DllImport("NVUnityPlugin")] static extern void CS2LS_Hide();

        static bool s_Broken, s_Active = true /* native side starts visible at plugin load */, s_Seen, s_BootDone;
        static float s_Shown = -1f, s_NoneSince = -1f; static int s_NoneFrames;
        static string s_Text = "Starting the engine…"; static float s_Progress = -1f;
        static readonly bool s_Off = Environment.GetEnvironmentVariable("CS2_NO_LOADSCREEN") == "1";

        static void Set(string text, float progress)
        {
            if (text == s_Text && progress <= s_Progress + 0.01f) return;
            s_Text = text; if (progress > s_Progress) s_Progress = progress;
            CS2LS_Set(text, progress);
        }

        public static void Tick()
        {
            if (s_Off || s_Broken) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                if (s_Shown < 0) s_Shown = now;
                var ob = GameManager.instance?.userInterface?.overlayBindings;
                if (ob == null) { if (s_Active) Set("Loading game systems…", -1f); return; }
                var screen = ob.currentlyActiveScreen;
                if (screen != OverlayScreen.None)
                {
                    s_NoneSince = -1f; s_NoneFrames = 0;
                    if (!s_Active) { s_Active = true; s_Seen = false; s_Shown = now; s_Text = null; s_Progress = -1f; CS2LS_Show(s_BootDone ? "Loading…" : "Loading game systems…"); }
                    s_Seen = true;
                    string text = s_BootDone ? "Loading…" : "Loading game systems…";
                    float p = -1f;
                    if (screen == OverlayScreen.Loading)
                    {
                        float m = Mathf.Min(ob.GetProgress(OverlayProgressType.Outer), Mathf.Min(ob.GetProgress(OverlayProgressType.Middle), ob.GetProgress(OverlayProgressType.Inner)));
                        p = 0.05f + 0.9f * m;
                    }
                    Set(text, p);
                    return;
                }
                if (!s_Active) return;
                if (s_NoneSince < 0) { s_NoneSince = now; s_NoneFrames = 0; }
                s_NoneFrames++;
                // no screen for ~1 s and 30 frames (the game flips None -> Loading -> None at the very end of a load)
                bool settled = s_Seen && now - s_NoneSince > 1f && s_NoneFrames > 30;
                bool lost = !s_Seen && now - s_Shown > 150f;  // never saw a screen: do not stay up forever
                if (settled || lost)
                {
                    s_Active = false; s_BootDone = true; s_Seen = false;
                    CS2LS_Set(null, 1f);
                    CS2LS_Hide();
                }
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] load screen: " + e.Message); try { CS2LS_Hide(); } catch (Exception) { } }
        }
    }
}
