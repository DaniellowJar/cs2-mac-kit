using System;
using UnityEngine;

namespace Cs2Mac
{
    // Called from patched game code (patcher/patch.cs).
    public static class PerfHooks
    {
        // Game.Simulation.TerrainSystem.OnUpdate downsamples the whole terrain heightmap on the GPU every frame (~1.8 ms on
        // M1 Pro) although it only changes with the terrain; terrain edits already call DownSampleHeightMap directly
        // (OnHeightsChanged). Here: every frame for the first 5 s after a map loads, then every 15th frame.
        static int s_Frame; static float s_LoadT = -1; static object s_Last;
        static readonly bool s_Off = Environment.GetEnvironmentVariable("CS2_MAC_TERRAIN_DOWNSAMPLE") == "every";
        // ObjectMeshHelpers.CreateDefaultMesh / CreateDefaultBaseMesh: the game draws a grey box ("Default object") sized to an
        // object until its real mesh has streamed in, seen as a monolith flashing up while placing. Here its vertices collapse
        // to one point, so the waiting object draws nothing (zero-area triangles) and then appears with its real mesh.
        // CS2_MAC_DEFAULTCUBE=1 keeps the game's box.
        // OutlinesWorldUIPass.DrawAfterDRSObjects: overlays (zoning cells, map tiles, placement outlines) are drawn after the
        // upscale and look up scene depth with _DRSScale/_DRSScaleSquared from DynamicResolutionHandler.GetCurrentScale(). With
        // the MetalFX upscaler that depth is already output-sized, so the render scale (0.5-0.75) sent the lookups to the wrong
        // pixels: overlays drew at ~40% strength without outlines (sweep drs-1, 2026-12-13: only 1.0 is right). Upscaler on:
        // 1.0. s_DrsOverride > 0 replaces the value (driver sweep, CS2_MAC_DRS); logged on change.
        public static float s_DrsOverride = -1f, s_DrsLast = -1f; static float s_DrsLog = -100f, s_DrsEnv = -1f;
        public static float DrsScale(UnityEngine.Rendering.DynamicResolutionHandler h)
        {
            float v = h.GetCurrentScale();
            if (s_DrsEnv < 0) s_DrsEnv = float.TryParse(Environment.GetEnvironmentVariable("CS2_MAC_DRS"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var e) ? e : 0f;
            bool mfx = Game.Settings.SharedSettings.instance?.graphics?.isDlssActive ?? false;
            float o = s_DrsOverride > 0 ? s_DrsOverride : s_DrsEnv > 0 ? s_DrsEnv : mfx ? 1f : v;
            if (Mathf.Abs(o - s_DrsLast) > 0.001f)
            { s_DrsLog = Time.realtimeSinceStartup; Debug.Log($"[cs2-mac] after-upscale overlays: handler scale {v:F3}, used {o:F3}"); }
            s_DrsLast = o;
            return o;
        }

        public static UnityEngine.Mesh DefaultMesh(UnityEngine.Mesh m)
        {
            if (m == null || Environment.GetEnvironmentVariable("CS2_MAC_DEFAULTCUBE") == "1") return m;
            var v = m.vertices;
            for (int i = 0; i < v.Length; i++) v[i] = Vector3.zero;
            m.vertices = v;
            Debug.Log("[cs2-mac] placeholder mesh hidden: " + m.name);
            return m;
        }

        public static void TerrainDownsample(Game.Simulation.TerrainSystem ts)
        {
            if (!ReferenceEquals(ts, s_Last) || ts.heightmap == null) { s_Last = ts; s_LoadT = Time.realtimeSinceStartup; }
            if (s_Off || Time.realtimeSinceStartup - s_LoadT < 5f || (++s_Frame % 15) == 0) ts.DownSampleHeightMap();
        }
    }
}
