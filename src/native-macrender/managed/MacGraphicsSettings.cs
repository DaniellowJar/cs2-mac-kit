using System;
using System.IO;
using System.Reflection;
using Game.Settings;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Cs2Mac
{
    // Extra graphics controls shown in Options > Graphics (advanced), section "Apple silicon / Metal".
    // Built by the game's own AutomaticSettings from these properties (see SettingsHooks). Values are applied live and
    // stored in MacGraphics.json next to the game's Settings.coc; the game's own settings keys are not touched.
    // A value of -1 / Game means "leave the game's own value".
    [SettingsUIAdvanced]
    public class MacGraphicsSettings : Setting
    {
        public enum ShadowFiltering { Game, Soft, ContactHardening }
        public enum CascadeRefresh { EveryFrame, Staggered }
        // Where MetalFX runs in HDRP's post chain (HDRP's DLSS injection point). Game = before post-processing, so depth of field,
        // motion blur, bloom and the uber pass run at output resolution; the later stages run them at render resolution.
        public enum UpscaleStage { BeforePost, AfterDepthOfField, AfterPost }

        public static readonly MacGraphicsSettings Instance = Load();

        int m_Cascades = kCascadesDefault, m_Blocker = -1, m_Filter = -1;
        float m_Distance = -1, m_FogDepth = -1;
        ShadowFiltering m_Filtering = ShadowFiltering.Game;
        CascadeRefresh m_Refresh = CascadeRefresh.Staggered;  // near cascade every frame, far ones in turn (-1.4 ms empty map)
        UpscaleStage m_Stage = UpscaleStage.AfterPost;

        [SettingsUISection("General", "MacUpscaling")]
        public UpscaleStage upscaleStage { get => m_Stage; set { m_Stage = value; ApplySave(); } }

        // HDRP's terrain (CBT) sizes its patches in camera.pixelHeight, which is the output height; with MetalFX the scene renders
        // at a fraction of that, so "12 px" patches are 6 px at MFX4 render resolution (4x the triangles). On: scale the patch size
        // by output/render height so patches keep the game's size in rendered pixels.
        bool m_TerrainMatch = true;
        [SettingsUISection("General", "MacUpscaling")]
        public bool terrainMatchesRenderResolution { get => m_TerrainMatch; set { m_TerrainMatch = value; ApplySave(); } }

        // MetalFX frame generation: one generated frame between every two rendered ones (macOS 26+, needs MetalFX upscaling on).
        bool m_FrameGen = true;
        public enum OutputResolution { Native, Half, ThreeQuarter, TwoThirds }  // appended: saved as int
        public enum CloudQuality { Game, Fast }
        OutputResolution m_Output = OutputResolution.TwoThirds;  // ver 7 (panbi runs 12-13: 3/4 = ~48 shown, 2/3 = ~57 shown)
        bool m_EffectsMatch = true;
        CloudQuality m_Clouds = CloudQuality.Fast;
        public enum WaterRate { EveryFrame, EverySecondFrame }
        WaterRate m_Water = WaterRate.EverySecondFrame;
        // The GPU water simulation steps once per rendered frame with a step scaled by frame time. Every second frame with a
        // doubled step simulates the same water time (what the game itself does at half the frame rate) for half the GPU cost.
        [SettingsUISection("General", "MacFog")]
        public WaterRate waterSimulation { get => m_Water; set { m_Water = value; ApplySave(); } }
        // Fullscreen only: Half renders the game's whole output at half the display's pixel size (1728x1084 on a 3456x2168
        // panel) and macOS scales it to the screen. Everything after MetalFX, and frame generation, then costs a quarter.
        [SettingsUISection("General", "MacUpscaling")]
        public OutputResolution outputResolution { get => m_Output; set { m_Output = value; ApplySave(); } }
        // (no longer used for shadows: shadow resolution stays the game's; hidden)
        [SettingsUIHidden]
        public bool effectsFollowOutputResolution { get => m_EffectsMatch; set { m_EffectsMatch = value; ApplySave(); } }
        [SettingsUISection("General", "MacFog")]
        public CloudQuality cloudQuality { get => m_Clouds; set { m_Clouds = value; ApplySave(); } }
        [SettingsUISection("General", "MacUpscaling")]
        public bool frameGeneration { get => m_FrameGen; set { m_FrameGen = value; ApplySave(); } }

        // One render setup for this Mac instead of the game's Low/Medium/High: every quality sub-setting at High (applied in
        // memory, never written to Settings.coc), MetalFX always on, and dynamic resolution holding the frame rate. The game's
        // preset and quality menus then do not change rendering. GameSettings = the game's own choices.
        public enum RenderProfile { AppleSilicon, GameSettings }
        RenderProfile m_Profile = RenderProfile.AppleSilicon;
        [SettingsUISection("General", "MacUpscaling")]
        public RenderProfile renderProfile { get => m_Profile; set { m_Profile = value; m_ProfileT = -100f; m_ProfileDone = false; ApplySave(); } }
        // The profile is a starting point, not a rule: it is applied once (and again only when the user picks it in this menu).
        // Before, it ran every 2 s and put every quality setting, SSGI and the upscaler back, so no change in Graphics stuck.
        bool m_ProfileDone;
        float m_ProfileT = -100f; int m_ProfileLogged = -1; System.Collections.Generic.HashSet<string> m_NoHigh = new System.Collections.Generic.HashSet<string>();
        static readonly string s_ProfileEnv = Environment.GetEnvironmentVariable("CS2_MAC_PROFILE");
        void ApplyProfile()
        {
            if (m_ProfileDone || Time.realtimeSinceStartup - m_ProfileT < 2f) return;
            m_ProfileT = Time.realtimeSinceStartup;
            var gs = SharedSettings.instance?.graphics;
            if (gs == null) return;
            var prof = Enum.TryParse<RenderProfile>(s_ProfileEnv, out var pe) ? pe : m_Profile;
            if (prof != RenderProfile.AppleSilicon) return;
            m_ProfileDone = true;  // one pass only; saved below so later sessions keep what the user chose
            int changed = 0;
            foreach (var q in gs.EnumerateQualitySettings())
            {
                if (q is DynamicResolutionScaleSettings || q is AntiAliasingQualitySettings || q is FogQualitySettings || m_NoHigh.Contains(q.GetType().Name)) continue;
                // screen-space GI: off, as in the game's own High preset (on costs ~5 ms on M1 Pro for a subtle bounce light)
                var want = q is SSGIQualitySettings ? QualitySetting.Level.Disabled : QualitySetting.Level.High;
                if (q.GetLevel() == want) continue;
                if (want != QualitySetting.Level.High) { var b0 = q.GetLevel(); q.SetLevel(want, false); q.Apply(); changed++; Debug.Log($"[cs2-mac] render profile: {q.GetType().Name} {b0} -> {want}"); continue; }
                var before = q.GetLevel();
                q.SetLevel(QualitySetting.Level.High, false);
                if (q.GetLevel() != QualitySetting.Level.High) { if (!m_NoHigh.Contains(q.GetType().Name)) { m_NoHigh.Add(q.GetType().Name); Debug.Log($"[cs2-mac] render profile: {q.GetType().Name} has no High level ({before})"); } q.SetLevel(before, false); continue; }
                q.Apply(); changed++; Debug.Log($"[cs2-mac] render profile: {q.GetType().Name} {before} -> High");
            }
            if (gs.dlssQuality == Game.Settings.GraphicsSettings.DlssQuality.Off || gs.dlssQuality == Game.Settings.GraphicsSettings.DlssQuality.Auto)
            { gs.dlssQuality = Game.Settings.GraphicsSettings.DlssQuality.MaximumQuality; gs.Apply(); changed++; }
            if (changed > 0 || m_ProfileLogged < 0) { m_ProfileLogged = changed; Debug.Log($"[cs2-mac] render profile {prof}: {changed} game settings set "); }
            if (changed > 0) gs.ApplyAndSave();  // the one pass must reach Settings.coc, or the next start loses it
            Save();
        }

        // Size frame generation interpolates at (the result is scaled to the output). At 3/4 output on M1 Pro (fgc runs,
        // 2026-12-13): Full +12 ms per rendered frame, ThreeQuarter +8.4, Half +5.5. Auto (default since ver 6): Full while
        // there is time; when the render scale is already at its floor and frames still miss the budget, 3/4 then Half;
        // back up first when time frees up (dynamic resolution, DynRes).
        public enum FrameGenSize { Full, ThreeQuarter, Half, Auto }
        FrameGenSize m_FgSize = FrameGenSize.Auto;
        float m_GenAuto = 1f, m_GenAutoT = -100f;
        [SettingsUISection("General", "MacUpscaling")]
        public FrameGenSize frameGenerationSize { get => m_FgSize; set { m_FgSize = value; ApplySave(); } }

        // Screen-space reflection ray steps (game: High 64, Medium 32). 24 keeps water/road reflections at about half the cost.
        int m_SsrSteps = 24;
        [SettingsUISection("General", "MacFog")]
        [SettingsUISlider(min = -1, max = 128, step = 1)]
        public int ssrRaySteps { get => m_SsrSteps; set { m_SsrSteps = value; ApplySave(); } }

        // Volumetric fog grid budget (game: High 0.33, Low 0.166; depth ratio 0.666). The fog is smooth haze seen from above,
        // a coarser grid with reprojection looks the same. -1 = game.
        float m_FogBudget = 0.2f;
        [SettingsUISection("General", "MacFog")]
        [SettingsUISlider(min = -1, max = 1, step = 0.02f)]
        public float volumetricFogBudget { get => m_FogBudget; set { m_FogBudget = value < 0 ? -1 : value; ApplySave(); } }

        // Visual effect graphs (boat foam, smoke, fire) step on Unity's fixed 1/60 s clock: at 30 rendered fps that is two
        // GPU simulation steps per frame. Thirty Hz steps them once per 1/30 s; particles move the same distance per second.
        public enum EffectsRate { Game, ThirtyHz }
        EffectsRate m_Vfx = EffectsRate.ThirtyHz;
        [SettingsUISection("General", "MacFog")]
        public EffectsRate effectsSimulationRate { get => m_Vfx; set { m_Vfx = value; ApplySave(); } }

        // HDRP re-renders and convolves the sky cubemaps every frame while the time of day moves (~2 ms on M1 Pro).
        // Throttled: four times a second (HDRP's own Realtime update mode with an update period).
        public enum SkyRefresh { EveryFrame, Throttled }
        SkyRefresh m_Sky = SkyRefresh.Throttled;
        [SettingsUISection("General", "MacFog")]
        public SkyRefresh skyRefresh { get => m_Sky; set { m_Sky = value; m_SkyT = -100f; ApplySave(); } }

        [SettingsUISection("General", "MacShadows")]
        [SettingsUISlider(min = -1, max = 4, step = 1)]
        public int shadowCascades { get => m_Cascades; set { m_Cascades = value; ApplySave(); } }

        [SettingsUISection("General", "MacShadows")]
        [SettingsUISlider(min = -1, max = 2000, step = 50)]
        public float shadowDistance { get => m_Distance; set { m_Distance = value < 0 ? -1 : Mathf.Max(50, Mathf.Round(value / 50) * 50); ApplySave(); } }

        [SettingsUISection("General", "MacShadows")]
        public ShadowFiltering shadowFiltering { get => m_Filtering; set { m_Filtering = value; ApplySave(rebuild: true); } }

        [SettingsUISection("General", "MacShadows")]
        [SettingsUISlider(min = -1, max = 64, step = 1)]
        public int softShadowBlockerSamples { get => m_Blocker; set { m_Blocker = value; ApplySave(); } }

        [SettingsUISection("General", "MacShadows")]
        [SettingsUISlider(min = -1, max = 64, step = 1)]
        public int softShadowFilterSamples { get => m_Filter; set { m_Filter = value; ApplySave(); } }

        [SettingsUISection("General", "MacShadows")]
        public CascadeRefresh farCascadeRefresh { get => m_Refresh; set { m_Refresh = value; ApplySave(); } }

        [SettingsUISection("General", "MacFog")]
        [SettingsUISlider(min = -1, max = 2000, step = 50)]
        public float volumetricFogDistance { get => m_FogDepth; set { m_FogDepth = value < 0 ? -1 : Mathf.Max(50, Mathf.Round(value / 50) * 50); ApplySave(); } }

        // Simple: tree leaves cast no shadows; crowns with gaps cast instead (TreeShadows). Read when trees are first drawn.
        public enum TreeShadowMode { Simple, Game }
        TreeShadowMode m_TreeShadows = TreeShadowMode.Game;  // ver 4: the stand-in crowns looked wrong (hard blobs, darker exposure)
        [SettingsUISection("General", "MacShadows")]
        public TreeShadowMode treeShadows { get => m_TreeShadows; set { m_TreeShadows = value; ApplySave(); } }
        internal bool SimpleTreeShadows => m_TreeShadows == TreeShadowMode.Simple;

        // Balanced: trees switch to their impostor card sooner than the game (TreeLod bias 1.0 since 12-13); everything else keeps the
        // game's level of detail. Read when the game starts.
        // Rich: whitecap foam on open water and a smoother, more mirror-like far surface (sun glare) on the game's HDRP ocean.
        // A/B water-ab 2026-12-13: no measurable cost. Game: the game's values. Waves stay as the game's weather sets them.
        public enum WaterLook { Rich, Game }
        WaterLook m_WaterLook = WaterLook.Rich;
        [SettingsUISection("General", "MacShadows")]
        public WaterLook waterDetail { get => m_WaterLook; set { m_WaterLook = value; m_WaterLookSet.Clear(); ApplySave(); } }
        readonly System.Collections.Generic.Dictionary<int, (bool, float, float, float, float)> m_WaterLookSet = new System.Collections.Generic.Dictionary<int, (bool, float, float, float, float)>();
        float m_WaterLookT = -100f, m_WaterScanT;
        UnityEngine.Rendering.HighDefinition.WaterSurface[] m_WaterSurfaces;
        void WaterLookTick()
        {
            if (Time.realtimeSinceStartup - m_WaterLookT < 1f) return;
            m_WaterLookT = Time.realtimeSinceStartup;
            try
            {
                // surfaces are rescanned only every 30 s (FindObjectsOfType walks every object); properties are written only on change
                if (m_WaterSurfaces == null || Time.realtimeSinceStartup - m_WaterScanT > 30f)
                { m_WaterScanT = Time.realtimeSinceStartup; m_WaterSurfaces = UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.HighDefinition.WaterSurface>(); }
                foreach (var w in m_WaterSurfaces)
                {
                    if (w == null) { m_WaterSurfaces = null; break; }
                    int id = w.GetInstanceID();
                    if (!m_WaterLookSet.TryGetValue(id, out var orig))
                    {
                        orig = (w.foam, w.simulationFoamAmount, w.startSmoothness, w.endSmoothness, w.smoothnessFadeDistance);
                        m_WaterLookSet[id] = orig;
                        if (m_WaterLook == WaterLook.Rich) Debug.Log($"[cs2-mac] water detail Rich on {w.name}: foam {orig.Item2:F2} -> 0.70, smoothness {orig.Item3:F2}/{orig.Item4:F2} -> 0.97/0.93");
                    }
                    bool rich = m_WaterLook == WaterLook.Rich;
                    bool foam = rich || orig.Item1; float amount = rich ? Mathf.Max(orig.Item2, 0.7f) : orig.Item2, s0 = rich ? Mathf.Max(orig.Item3, 0.97f) : orig.Item3,
                          s1 = rich ? Mathf.Max(orig.Item4, 0.93f) : orig.Item4, fade = rich ? orig.Item5 * 2f : orig.Item5;
                    if (w.foam != foam) w.foam = foam;
                    if (w.simulationFoamAmount != amount) w.simulationFoamAmount = amount;
                    if (w.startSmoothness != s0) w.startSmoothness = s0;
                    if (w.endSmoothness != s1) w.endSmoothness = s1;
                    if (w.smoothnessFadeDistance != fade) w.smoothnessFadeDistance = fade;
                }
            }
            catch (Exception e) { m_WaterLook = WaterLook.Game; Debug.LogWarning("[cs2-mac] water detail: " + e.Message); }
        }

        public enum TreeDetail { Balanced, Game }
        TreeDetail m_TreeDetail = TreeDetail.Balanced;
        [SettingsUISection("General", "MacShadows")]
        public TreeDetail treeDetail { get => m_TreeDetail; set { m_TreeDetail = value; ApplySave(); } }
        static readonly string s_TreeLodEnv = Environment.GetEnvironmentVariable("CS2_MAC_TREELOD");
        internal float TreeLodBias => float.TryParse(s_TreeLodEnv, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var b) ? b
                                      : m_TreeDetail == TreeDetail.Balanced ? 1.0f : 0f;   // 1.0 since 12-13 (tlod runs: close forest 55.5 -> 48.0 ms, same look at zoom 60/150/350)

        // Sun shadow map size per cascade. The game's High is 4096 (an 8192 atlas); -1 = the game's value.
        int m_SunRes = kSunResDefault;
        [SettingsUISection("General", "MacShadows")]
        [SettingsUISlider(min = -1, max = 4096, step = 1024)]
        public int sunShadowResolution { get => m_SunRes; set { m_SunRes = value <= 0 ? -1 : Mathf.Clamp(Mathf.ClosestPowerOfTwo(value), 1024, 4096); ApplySave(); } }
        static readonly string s_SunResEnv = Environment.GetEnvironmentVariable("CS2_MAC_SUNRES");
        float m_SunResT = -100f;
        void SunResolution()
        {
            if (Time.realtimeSinceStartup - m_SunResT < 1f) return;
            m_SunResT = Time.realtimeSinceStartup;
            try
            {
                int want = int.TryParse(s_SunResEnv, out var e) ? e : m_SunRes;
                if (want <= 0) return;
                var sq = SharedSettings.instance?.graphics?.GetQualitySetting<ShadowsQualitySettings>();
                if (sq == null || sq.directionalShadowResolution == want) return;
                Debug.Log($"[cs2-mac] sun shadow resolution {sq.directionalShadowResolution} -> {want}");
                sq.directionalShadowResolution = want; sq.Apply();
            }
            catch (Exception ex) { m_SunRes = -1; Debug.LogWarning("[cs2-mac] sun shadow resolution: " + ex.Message); }
        }

        // The game fades shadows over the outer part of the last cascade only, which shows as a border when zoomed out.
        // Soft: that fade is wider and the range a bit longer.
        public enum ShadowEdgeMode { Soft, Game }
        ShadowEdgeMode m_ShadowEdge = ShadowEdgeMode.Soft;
        [SettingsUISection("General", "MacShadows")]
        public ShadowEdgeMode shadowEdge { get => m_ShadowEdge; set { m_ShadowEdge = value; ApplySave(); } }
        static readonly string s_EdgeEnv = Environment.GetEnvironmentVariable("CS2_MAC_SHADOWEDGE");
        Game.Rendering.CameraUpdateSystem m_CamSys; FieldInfo m_CamShadowF; float m_EdgeLog = -100f;
        // every frame, after the game has written its own values for the camera height (CameraUpdateSystem.UpdateShadows)
        void ShadowEdge()
        {
            try
            {
                var edge = Enum.TryParse<ShadowEdgeMode>(s_EdgeEnv, out var e) ? e : m_ShadowEdge;
                if (edge != ShadowEdgeMode.Soft) return;
                var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
                m_CamSys ??= world?.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>();
                m_CamShadowF ??= typeof(Game.Rendering.CameraUpdateSystem).GetField("m_ShadowSettings", kAny);
                if (m_CamSys == null || !(m_CamShadowF?.GetValue(m_CamSys) is HDShadowSettings s) || !s.maxShadowDistance.overrideState) return;
                if (m_Distance > 0) return;  // the player's own distance
                // written by the game every frame: scale once per write
                float d = s.maxShadowDistance.value;
                if (Mathf.Abs(d - m_EdgeSet) < 0.01f) return;
                const float kLonger = 1.3f;
                m_EdgeSet = d * kLonger;
                s.maxShadowDistance.value = m_EdgeSet;
                // splits are fractions of the range: keep the near cascades where the game put them
                s.cascadeShadowSplit0.value /= kLonger; s.cascadeShadowSplit1.value /= kLonger; s.cascadeShadowSplit2.value /= kLonger;
                s.cascadeShadowBorder3.value = Mathf.Max(s.cascadeShadowBorder3.value, 0.7f);
                if (Time.realtimeSinceStartup - m_EdgeLog > 30f) { m_EdgeLog = Time.realtimeSinceStartup; Debug.Log($"[cs2-mac] shadow range {d:F0} -> {m_EdgeSet:F0} m, last fade {s.cascadeShadowBorder3.value:F2}"); }
            }
            catch (Exception ex) { m_ShadowEdge = ShadowEdgeMode.Game; Debug.LogWarning("[cs2-mac] shadow edge: " + ex.Message); }
        }
        float m_EdgeSet = -1f;

        // The game's widgets call ApplyAndSave after each change; the setters above already applied and saved.
        public override void ApplyAndSave() { }

        public override void SetDefaults()
        {
            m_Cascades = -1; m_Distance = -1; m_Filtering = ShadowFiltering.Game; m_Blocker = -1; m_Filter = -1;
            m_Refresh = CascadeRefresh.Staggered; m_FogDepth = -1; m_Stage = UpscaleStage.AfterPost; m_TerrainMatch = true;
            m_Output = OutputResolution.TwoThirds; m_DynMin = 0.5f; m_DynMax = 0.75f; m_TreeShadows = TreeShadowMode.Game; m_ShadowEdge = ShadowEdgeMode.Soft;
            m_TreeDetail = TreeDetail.Balanced; m_SunRes = kSunResDefault; m_Cascades = kCascadesDefault; m_WaterLook = WaterLook.Rich; m_FgSize = FrameGenSize.Auto; m_GenAuto = 1f;
        }

        // ---- persistence ----
        [Serializable] class Data { public bool profileDone, motionBlurSaved; public int treeShadows = 1, shadowEdge, treeDetail, sunRes = -1, waterLook; public int ver = 1, cascades = -1, blocker = -1, filter = -1, filtering, refresh = (int)CascadeRefresh.Staggered, stage = (int)UpscaleStage.AfterPost; public bool terrainMatch = true, frameGen = true, effectsMatch = true; public int output = (int)OutputResolution.TwoThirds, clouds = (int)CloudQuality.Fast, water = (int)WaterRate.EverySecondFrame, fgSize = (int)FrameGenSize.Auto, sky = (int)SkyRefresh.Throttled, ssr = 24, vfx = (int)EffectsRate.ThirtyHz, targetFps = 60, profile = 0; public bool dynRes = true; public float dynMin = 0.5f, dynMax = 0.75f; public float fogBudget = 0.2f, distance = -1, fogDepth = -1; }

        // 2: staggered cascades default; 3: native output, MetalFX renders 75% of it (user's choice 2026-12-12);
        // 4: 3/4 output with 50-75% render for 60 fps shown, game tree shadows, tree impostor bias, sun shadow size (note 214)
        const int kVer = 7;
        // ver 5 (2026-12-13): sun shadow map 2048 and 3 cascades. Same look in close (forest zoom 60) and far (250, 700 m)
        // captures; -6..-7 ms open views, -27 ms close forest at 3/4 output (runs shz-250/700, v4-60).
        const int kSunResDefault = 2048, kCascadesDefault = 3;
        static string FilePath => Path.Combine(Application.persistentDataPath, "MacGraphics.json");

        static MacGraphicsSettings Load()
        {
            var s = new MacGraphicsSettings();
            try
            {
                if (File.Exists(FilePath))
                {
                    var d = JsonUtility.FromJson<Data>(File.ReadAllText(FilePath));
                    s.m_Cascades = d.cascades; s.m_Distance = d.distance; s.m_Filtering = (ShadowFiltering)d.filtering;
                    s.m_Blocker = d.blocker; s.m_Filter = d.filter; s.m_Refresh = (CascadeRefresh)d.refresh; s.m_FogDepth = d.fogDepth; s.m_Stage = (UpscaleStage)d.stage; s.m_TerrainMatch = d.terrainMatch; s.m_FrameGen = d.frameGen; s.m_Output = (OutputResolution)d.output; s.m_EffectsMatch = d.effectsMatch; s.m_Clouds = (CloudQuality)d.clouds; s.m_Water = (WaterRate)d.water; s.m_FgSize = (FrameGenSize)d.fgSize; s.m_Sky = (SkyRefresh)d.sky; s.m_SsrSteps = d.ssr; s.m_FogBudget = d.fogBudget; s.m_Vfx = (EffectsRate)d.vfx; if (d.ver < 2) s.m_Refresh = CascadeRefresh.Staggered; s.m_DynRes = d.dynRes; s.m_DynMin = d.dynMin; s.m_DynMax = d.dynMax; s.m_TargetFps = d.targetFps; s.m_Profile = (RenderProfile)d.profile; s.m_ProfileDone = d.profileDone; s.m_MotionBlurDone = d.motionBlurSaved; s.m_TreeShadows = (TreeShadowMode)d.treeShadows; s.m_ShadowEdge = (ShadowEdgeMode)d.shadowEdge; s.m_TreeDetail = (TreeDetail)d.treeDetail; s.m_SunRes = d.sunRes; s.m_WaterLook = (WaterLook)d.waterLook;
                    if (d.ver < 3) { s.m_Output = OutputResolution.Native; s.m_DynMin = s.m_DynMax = 0.75f; }
                    if (d.ver < 4)
                    {
                        s.m_Output = OutputResolution.ThreeQuarter; s.m_DynMin = 0.5f; s.m_DynMax = 0.75f; s.m_TreeShadows = TreeShadowMode.Game;
                        s.m_TreeDetail = TreeDetail.Balanced; s.m_SunRes = kSunResDefault; s.m_Cascades = kCascadesDefault; s.m_DynRes = true;
                        Debug.Log("[cs2-mac] MacGraphics.json ver " + d.ver + " -> 4: 3/4 output, render 50-75%, game tree shadows, tree detail Balanced");
                    }
                    if (d.ver < 5)
                    {
                        s.m_SunRes = kSunResDefault; s.m_Cascades = kCascadesDefault; s.m_WaterLook = WaterLook.Rich;
                        Debug.Log("[cs2-mac] MacGraphics.json ver " + d.ver + " -> 5: sun shadows " + kSunResDefault + ", " + kCascadesDefault + " cascades");
                    }
                    if (d.ver < 6)
                    {
                        s.m_FgSize = FrameGenSize.Auto;
                        Debug.Log("[cs2-mac] MacGraphics.json ver " + d.ver + " -> 6: frame generation size Auto");
                    }
                    if (d.ver < 7)
                    {
                        s.m_Output = OutputResolution.TwoThirds;
                        Debug.Log("[cs2-mac] MacGraphics.json ver " + d.ver + " -> 7: output two thirds (2304x1446 on the built-in panel)");
                    }
                }
            }
            catch (Exception e) { Debug.LogWarning("[cs2-mac] MacGraphics.json: " + e.Message); }
            return s;
        }

        void Save()
        {
            var d = new Data { ver = kVer, cascades = m_Cascades, distance = m_Distance, filtering = (int)m_Filtering, blocker = m_Blocker,
                               filter = m_Filter, refresh = (int)m_Refresh, fogDepth = m_FogDepth, stage = (int)m_Stage, terrainMatch = m_TerrainMatch, frameGen = m_FrameGen, output = (int)m_Output, effectsMatch = m_EffectsMatch, clouds = (int)m_Clouds, water = (int)m_Water, fgSize = (int)m_FgSize, sky = (int)m_Sky, ssr = m_SsrSteps, fogBudget = m_FogBudget, vfx = (int)m_Vfx, dynRes = m_DynRes, dynMin = m_DynMin, dynMax = m_DynMax, targetFps = m_TargetFps, profile = (int)m_Profile, profileDone = m_ProfileDone, motionBlurSaved = m_MotionBlurDone, treeShadows = (int)m_TreeShadows, shadowEdge = (int)m_ShadowEdge, treeDetail = (int)m_TreeDetail, sunRes = m_SunRes, waterLook = (int)m_WaterLook };
            try { File.WriteAllText(FilePath, JsonUtility.ToJson(d, true)); } catch (Exception e) { Debug.LogWarning("[cs2-mac] save: " + e.Message); }
        }

        void ApplySave(bool rebuild = false) { Apply(); if (rebuild) RebuildPipeline(); Save(); }

        // ---- apply ----
        static readonly BindingFlags kAny = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        HDShadowSettings m_GameCascades; int m_GameCascadeCount = -1; float m_GameDistance = -1;
        HDAdditionalLightData m_Sun; int m_SunBlocker = -1, m_SunFilter = -1;
        int m_StaggerFrame; bool m_StaggerHooked;

        public override void Apply()
        {
            try
            {
                m_GameCascades ??= typeof(ShadowsQualitySettings).GetField("m_CascadeShadows", kAny)?.GetValue(null) as HDShadowSettings;
                if (m_GameCascades != null)
                {
                    if (m_GameCascadeCount < 0) { m_GameCascadeCount = m_GameCascades.cascadeShadowSplitCount.value; m_GameDistance = m_GameCascades.maxShadowDistance.value; }
                    m_GameCascades.cascadeShadowSplitCount.overrideState = true;
                    m_GameCascades.cascadeShadowSplitCount.value = m_Cascades > 0 ? m_Cascades : m_GameCascadeCount;
                    m_GameCascades.maxShadowDistance.overrideState = true;
                    m_GameCascades.maxShadowDistance.value = m_Distance > 0 ? m_Distance : m_GameDistance;
                }
                FindSun();
                if (m_Sun != null)
                {
                    if (m_SunBlocker < 0) { m_SunBlocker = m_Sun.blockerSampleCount; m_SunFilter = m_Sun.filterSampleCount; }
                    m_Sun.blockerSampleCount = m_Blocker > 0 ? m_Blocker : m_SunBlocker;
                    m_Sun.filterSampleCount = m_Filter > 0 ? m_Filter : m_SunFilter;
                    bool stagger = m_Refresh == CascadeRefresh.Staggered;
                    m_Sun.shadowUpdateMode = stagger ? ShadowUpdateMode.OnDemand : ShadowUpdateMode.EveryFrame;
                    if (stagger && !m_StaggerHooked) { RenderPipelineManager.beginContextRendering += Stagger; m_StaggerHooked = true; }
                    if (!stagger && m_StaggerHooked) { RenderPipelineManager.beginContextRendering -= Stagger; m_StaggerHooked = false; }
                }
                ApplyFogDepth();
                ApplyUpscaleStage();
                if (int.TryParse(Environment.GetEnvironmentVariable("CS2_MAC_QUEUED"), out var mq) && mq > 0)
                {
                    Debug.Log($"[cs2-mac] maxQueuedFrames {QualitySettings.maxQueuedFrames} -> {mq}");
                    QualitySettings.maxQueuedFrames = mq;
                }
                if (!m_TerrainHooked)
                {
                    RenderPipelineManager.beginContextRendering += TerrainPatch; RenderPipelineManager.beginContextRendering += FrameGen;
                    Application.onBeforeRender += WaterBefore; RenderPipelineManager.endContextRendering += WaterAfter;
                    m_TerrainHooked = true;
                }
                Debug.Log($"[cs2-mac] graphics applied: stage={EffectiveStage} cascades={m_Cascades} distance={m_Distance} filtering={m_Filtering} pcss={m_Blocker}/{m_Filter} refresh={m_Refresh} fogDepth={m_FogDepth} frameGen={m_FrameGen} output={m_Output} effectsMatch={m_EffectsMatch} clouds={m_Clouds} water={m_Water}");
            }
            catch (Exception e) { Debug.LogWarning("[cs2-mac] apply: " + e); }
        }

        void FindSun()
        {
            if (m_Sun != null) return;
            foreach (var l in UnityEngine.Object.FindObjectsOfType<HDAdditionalLightData>())
            {
                var light = l.GetComponent<Light>();
                if (light != null && light.type == LightType.Directional && light.shadows != LightShadows.None) { m_Sun = l; break; }
            }
        }

        void Stagger(ScriptableRenderContext ctx, System.Collections.Generic.List<Camera> cams)
        {
            if (m_Sun == null) return;
            m_Sun.RequestSubShadowMapRendering(0);
            int n = Math.Max(2, m_GameCascades != null ? m_GameCascades.cascadeShadowSplitCount.value : 4);
            m_Sun.RequestSubShadowMapRendering(1 + (m_StaggerFrame++ % (n - 1)));
        }

        Fog m_GameFog; float m_GameFogDepth = -1;
        void ApplyFogDepth()
        {
            m_GameFog ??= typeof(VolumetricsQualitySettings).GetField("m_FogComponent", kAny)?.GetValue(null) as Fog;
            if (m_GameFog == null) return;
            if (m_GameFogDepth < 0) m_GameFogDepth = m_GameFog.depthExtent.value;
            m_GameFog.depthExtent.overrideState = true;
            m_GameFog.depthExtent.value = m_FogDepth > 0 ? m_FogDepth : m_GameFogDepth;
        }

        UpscaleStage EffectiveStage => Enum.TryParse<UpscaleStage>(Environment.GetEnvironmentVariable("CS2_MAC_UPSCALE_STAGE"), out var e) ? e : m_Stage;

        // The injection point lives in the asset's RenderPipelineSettings.dynamicResolutionSettings (structs, so copy, edit, store
        // back). HDRP reads it every frame and resets the upscaler history when it changes; no pipeline rebuild.
        void ApplyUpscaleStage()
        {
            var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset;
            var f = typeof(HDRenderPipelineAsset).GetField("m_RenderPipelineSettings", kAny);
            if (asset == null || f == null) return;
            var st = (RenderPipelineSettings)f.GetValue(asset);
            var want = (DynamicResolutionHandler.UpsamplerScheduleType)(int)EffectiveStage;
            if (st.dynamicResolutionSettings.DLSSInjectionPoint == want) return;
            st.dynamicResolutionSettings.DLSSInjectionPoint = want;
            f.SetValue(asset, st);
        }

        bool m_TerrainHooked; TerrainRendering m_Terrain; float m_TerrainSet = -1;
        static readonly bool s_NoTerrainMatch = Environment.GetEnvironmentVariable("CS2_MAC_TERRAIN_MATCH") == "0";
        // Every frame (cheap): the game's own Apply may rewrite the value, and the render scale follows the MetalFX mode.
        void TerrainPatch(ScriptableRenderContext ctx, System.Collections.Generic.List<Camera> cams)
        {
            m_Terrain ??= typeof(TerrainQualitySettings).GetField("m_TerrainRenderingComponent", kAny)?.GetValue(null) as TerrainRendering;
            if (m_Terrain == null) return;
            var q = SharedSettings.instance?.graphics?.GetQualitySetting<TerrainQualitySettings>();
            if (q == null) return;
            float game = q.targetPatchSize, want = game;
            if (m_TerrainMatch && !s_NoTerrainMatch && SharedSettings.instance.graphics.isDlssActive)
            {
                var cam = Camera.main;
                var hd = cam != null ? HDCamera.GetOrCreate(cam) : null;
                float scale = hd != null && cam.pixelHeight > 0 ? (float)hd.actualHeight / cam.pixelHeight : 1f;
                if (scale > 0.05f && scale < 0.999f) want = Mathf.Min(64f, game / scale);
            }
            if (Mathf.Abs(m_Terrain.targetPatchSize.value - want) > 0.01f || !m_Terrain.targetPatchSize.overrideState)
            {
                m_Terrain.targetPatchSize.overrideState = true; m_Terrain.targetPatchSize.value = want;
                if (Mathf.Abs(want - m_TerrainSet) > 0.01f) { m_TerrainSet = want; Debug.Log($"[cs2-mac] terrain patch size {game} -> {want:F1} px (output)"); }
            }
        }

        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2FG_SetEnabled(int on);
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2FG_SetGenScale(float f);
        float m_FgSizeSet = -1;
        float m_SkyT = -100f; int m_SkyCount; float m_VfxStep0 = -1, m_VfxMax0;
        ScreenSpaceReflection m_GameSsr; FieldInfo m_SsrIterF; int m_SsrSet = -2; float m_FogSet = -2;
        // re-applied twice a second: the game's own Apply (preset change) rewrites these components
        void ApplySsrFog()
        {
            m_GameSsr ??= typeof(SSRQualitySettings).GetField("m_SSRComponent", kAny)?.GetValue(null) as ScreenSpaceReflection;
            m_SsrIterF ??= typeof(ScreenSpaceReflection).GetField("m_RayMaxIterations", kAny);
            if (m_GameSsr != null && m_SsrIterF?.GetValue(m_GameSsr) is MinIntParameter it)
            {
                var game = SharedSettings.instance?.graphics?.GetQualitySetting<SSRQualitySettings>();
                int want = m_SsrSteps > 0 ? m_SsrSteps : (game != null ? game.maxRaySteps : it.value);
                if (it.value != want || !it.overrideState) { it.overrideState = true; it.value = want; }
                if (want != m_SsrSet) { m_SsrSet = want; Debug.Log($"[cs2-mac] SSR ray steps {want}"); }
            }
            m_GameFog ??= typeof(VolumetricsQualitySettings).GetField("m_FogComponent", kAny)?.GetValue(null) as Fog;
            var vq = SharedSettings.instance?.graphics?.GetQualitySetting<VolumetricsQualitySettings>();
            if (m_GameFog != null && vq != null)
            {
                float b = m_FogBudget > 0 ? m_FogBudget : vq.budget, r = m_FogBudget > 0 ? 0.5f : vq.resolutionDepthRatio;
                if (typeof(Fog).GetField("m_VolumetricFogBudget", kAny)?.GetValue(m_GameFog) is ClampedFloatParameter bp && (bp.value != b || !bp.overrideState)) { bp.overrideState = true; bp.value = b; }
                if (m_GameFog.m_ResolutionDepthRatio.value != r || !m_GameFog.m_ResolutionDepthRatio.overrideState) { m_GameFog.m_ResolutionDepthRatio.overrideState = true; m_GameFog.m_ResolutionDepthRatio.value = r; }
                if (b != m_FogSet) { m_FogSet = b; Debug.Log($"[cs2-mac] volumetric fog budget {b} depth ratio {r}"); }
            }
        }
        // every 10 s (profiles appear when a city loads): the game's sky components get Realtime + 0.25 s update period, or back
        void ApplySky()
        {
            if (Time.realtimeSinceStartup - m_SkyT < 10f) return;
            m_SkyT = Time.realtimeSinceStartup;
            int n = 0; bool thr = m_Sky == SkyRefresh.Throttled;
            foreach (var prof in Resources.FindObjectsOfTypeAll<VolumeProfile>())
                foreach (var c in prof.components)
                    if (c is SkySettings sky)
                    {
                        sky.updateMode.overrideState = thr; sky.updateMode.value = thr ? EnvironmentUpdateMode.Realtime : EnvironmentUpdateMode.OnChanged;
                        sky.updatePeriod.overrideState = thr; sky.updatePeriod.value = thr ? 0.25f : 0f; n++;
                    }
            if (n != m_SkyCount) { m_SkyCount = n; Debug.Log($"[cs2-mac] sky refresh {m_Sky}: {n} sky components"); }
        }
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2FG_SetCamera(float nearP, float farP, float fovDeg, float aspect, int w, int h);
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2FG_Stats(out float real, out float gen, out float shown);
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2FG_Totals(out long real, out long shown);
        static readonly string s_FgEnv = Environment.GetEnvironmentVariable("CS2_FG");
        int m_FgState = -1; float m_FgLog; bool m_FgBroken;
        // Every frame: whether frame generation runs (option, MetalFX active) and the camera it interpolates for.
        // read by the performance HUD (MacHud)
        internal bool FrameGenActive => m_FgState == 1;
        internal float CurrentRenderScale => (SharedSettings.instance?.graphics?.isDlssActive ?? false) ? (m_DynScale > 0 ? m_DynScale : 0) : 0;
        internal string UpscalerName => (SharedSettings.instance?.graphics?.isDlssActive ?? false) ? "MetalFX" : "";
        void FrameGen(ScriptableRenderContext ctx, System.Collections.Generic.List<Camera> cams)
        {
            if (m_FgBroken) return;
            try
            {
                // in a city or the editor only: menus gain nothing from it and the presenter covered the menu when its link stalled
                var gm = Game.SceneFlow.GameManager.instance;
                bool inWorld = gm != null && (gm.gameMode & Game.GameMode.GameOrEditor) != 0 && !gm.isGameLoading;
                bool on = s_FgEnv == "1" || (s_FgEnv != "0" && m_FrameGen && inWorld && (SharedSettings.instance?.graphics?.isDlssActive ?? false));
                on = FgGuard(on);
                if ((on ? 1 : 0) != m_FgState) { m_FgState = on ? 1 : 0; CS2FG_SetEnabled(m_FgState); Debug.Log("[cs2-mac] frame generation " + (on ? "on" : "off")); }
                PerfUpkeep();
                DynRes(on);
                if (!on) return;
                var cam = Camera.main;
                if (cam != null) CS2FG_SetCamera(cam.nearClipPlane, cam.farClipPlane, cam.fieldOfView, cam.aspect, Screen.width, Screen.height);
                if (Time.realtimeSinceStartup - m_FgLog > 5f)
                {
                    m_FgLog = Time.realtimeSinceStartup; CS2FG_Stats(out var r, out var g, out var sh);
                    Debug.Log($"[cs2-mac] frame generation: rendered {r:F1} fps, generated {g:F1} fps, displayed {sh:F1} fps");
                }
            }
            catch (Exception e) { m_FgBroken = true; Debug.LogWarning("[cs2-mac] frame generation: " + e.Message); }
        }

        // ---- dynamic render resolution (MetalFX) ----
        // Holds a frame-time target by moving the MetalFX render scale between min and max (per axis) twice a second, the way
        // console and Cyberpunk-style dynamic resolution works. HDRP keeps one MetalFX context as long as the size stays at or
        // below the size it was created at, so the controller starts at the maximum.
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2MFX_SetDynamicScale(float s);
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2MFX_SetDynamicMax(float s);
        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern float CS2MFX_GetContextScale();
        float m_DynSpareT = -1;
        bool m_DynRes = true; float m_DynMin = 0.5f, m_DynMax = 0.75f; int m_TargetFps = 60;
        [SettingsUISection("General", "MacUpscaling")]
        public bool dynamicResolution { get => m_DynRes; set { m_DynRes = value; ApplySave(); } }
        [SettingsUISection("General", "MacUpscaling")]
        [SettingsUISlider(min = 30, max = 120, step = 5)]
        public int targetFrameRate { get => m_TargetFps; set { m_TargetFps = value; ApplySave(); } }
        [SettingsUISection("General", "MacUpscaling")]
        [SettingsUISlider(min = 0.4f, max = 1f, step = 0.05f)]
        public float dynamicResolutionMin { get => m_DynMin; set { m_DynMin = Mathf.Clamp(value, 0.34f, 1f); ApplySave(); } }
        [SettingsUISection("General", "MacUpscaling")]
        [SettingsUISlider(min = 0.4f, max = 1f, step = 0.05f)]
        public float dynamicResolutionMax { get => m_DynMax; set { m_DynMax = Mathf.Clamp(value, 0.34f, 1f); ApplySave(); } }
        float m_DynScale = -1, m_DynEma, m_DynT, m_DynLog; bool m_DynBroken;
        static readonly string s_DynEnv = Environment.GetEnvironmentVariable("CS2_MAC_DYNRES");  // "0" off, or a fixed scale
        void DynRes(bool fgOn)
        {
            if (m_DynBroken) return;
            try
            {
                bool mfx = SharedSettings.instance?.graphics?.isDlssActive ?? false;
                float fixedS = float.TryParse(s_DynEnv, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fe) ? fe : -1;
                if (!mfx || !m_DynRes || s_DynEnv == "0" || fixedS > 0)
                {
                    float want = mfx && fixedS > 0 ? fixedS : 0f;
                    if (m_DynScale != want) { m_DynScale = want; CS2MFX_SetDynamicScale(want); Debug.Log($"[cs2-mac] dynamic resolution off (scale {want})"); }
                    return;
                }
                float lo = Mathf.Min(m_DynMin, m_DynMax), hi = Mathf.Max(m_DynMin, m_DynMax);
                if (m_DynScale <= 0) { m_DynScale = hi; m_DynEma = 0; CS2MFX_SetDynamicScale(m_DynScale); Debug.Log($"[cs2-mac] dynamic resolution {lo:F2}-{hi:F2}, target {m_TargetFps} fps shown"); }
                float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.25f) * 1000f;
                m_DynEma = m_DynEma <= 0 ? dt : m_DynEma * 0.9f + dt * 0.1f;
                // rendered-frame budget: with frame generation every rendered frame is shown twice; 8% margin
                float target = (fgOn ? 2000f : 1000f) / Mathf.Max(20, m_TargetFps) * 0.92f;
                if (Time.realtimeSinceStartup - m_DynT < 0.5f) return;
                m_DynT = Time.realtimeSinceStartup;
                CS2MFX_SetDynamicMax(hi);
                float ratio = m_DynEma / target, ns = m_DynScale;
                // 0.05 steps (frame generation rebuilds its interpolator per input size); down at once, up only with clear spare time
                if (ratio > 1.03f) ns = m_DynScale - 0.05f;
                // up when the predicted time at the next step still fits (frame time ~ scale^1.5: part of the frame is fixed)
                else if (m_DynEma * Mathf.Pow((m_DynScale + 0.05f) / m_DynScale, 1.5f) <= target) ns = m_DynScale + 0.05f;
                ns = Mathf.Clamp(Mathf.Round(ns * 20f) / 20f, lo, hi);
                // Auto frame generation size: down only once the render scale is at its floor, up before the render scale
                if (fgOn && m_FgSize == FrameGenSize.Auto && Time.realtimeSinceStartup - m_GenAutoT > 4f)
                {
                    float g = m_GenAuto;
                    if (ratio > 1.03f && m_DynScale <= lo + 0.001f && g > 0.5f) g = g > 0.8f ? 0.75f : 0.5f;
                    // Full costs ~3.5 ms more than 3/4, 3/4 ~3 ms more than Half (per rendered frame)
                    else if (g < 1f && m_DynEma + 3.5f <= target * 0.97f) { g = g < 0.6f ? 0.75f : 1f; ns = m_DynScale; }
                    if (g != m_GenAuto)
                    {
                        m_GenAuto = g; m_GenAutoT = Time.realtimeSinceStartup;
                        try { CS2FG_SetGenScale(g); m_FgSizeSet = g; } catch (Exception) { }
                        Debug.Log($"[cs2-mac] frame generation size (auto) {g:F2} at render scale {m_DynScale:F2}, frame {m_DynEma:F1} ms (target {target:F1})");
                    }
                }
                // above the size HDRP built its MetalFX context at, HDRP rebuilds it (history reset): go there only after 5 s of
                // spare time, straight to the maximum, so it happens rarely
                float ctx = CS2MFX_GetContextScale();
                if (ns > m_DynScale && ctx > 0 && ns > ctx + 0.01f)
                {
                    if (m_DynSpareT < 0) m_DynSpareT = Time.realtimeSinceStartup;
                    if (Time.realtimeSinceStartup - m_DynSpareT >= 5f) { ns = hi; m_DynSpareT = -1; Debug.Log($"[cs2-mac] dynamic resolution: context {ctx:F2} -> {hi:F2}"); }
                    else ns = Mathf.Max(m_DynScale, Mathf.Floor(ctx * 20f) / 20f);
                }
                else if (ns <= m_DynScale) m_DynSpareT = -1;
                if (ns != m_DynScale) { m_DynScale = ns; CS2MFX_SetDynamicScale(ns); }
                if (Time.realtimeSinceStartup - m_DynLog > 10f) { m_DynLog = Time.realtimeSinceStartup; Debug.Log($"[cs2-mac] dynamic resolution scale {m_DynScale:F2} frame {m_DynEma:F1} ms (target {target:F1})"); }
            }
            catch (Exception e) { m_DynBroken = true; Debug.LogWarning("[cs2-mac] dynamic resolution: " + e.Message); }
        }

        // Safety net: frame generation must never show fewer frames than are rendered. If the presenter's frames do not reach
        // the screen (seen 2026-12-13: 27 rendered, 8 shown), Unity presents its own frames again; retried every 2 minutes.
        long m_FgReal0 = -1, m_FgShown0; float m_FgCheckT, m_FgOffUntil = -1f, m_FgOnT; int m_FgBad;
        bool FgGuard(bool on)
        {
            float now = Time.realtimeSinceStartup;
            if (s_FgEnv == "1") return on;
            if (m_FgOffUntil > now) return false;
            if (!on || m_FgState != 1) { m_FgReal0 = -1; m_FgBad = 0; m_FgOnT = now; return on; }
            // grace after turning on: the presenter's display link can stall once while it starts or the window changes screen
            if (now - m_FgOnT < 8f || now - m_FgCheckT < 1.5f) return on;
            m_FgCheckT = now;
            try
            {
                CS2FG_Totals(out var real, out var shown);
                if (m_FgReal0 >= 0)
                {
                    long r = real - m_FgReal0, sh = shown - m_FgShown0;
                    // 0.6x for 3 checks (~4.5 s): the failures this is for show 0-0.3x (lock screen, covered window); a camera
                    // jump or a screen change dips briefly (ext4k-3: 15 of 23 once) and must not cost the player FG
                    m_FgBad = r >= 8 && sh < r * 0.6f ? m_FgBad + 1 : 0;
                    if (m_FgBad >= 3)
                    {
                        m_FgOffUntil = now + 30f; m_FgBad = 0; m_FgReal0 = -1;
                        Debug.LogWarning($"[cs2-mac] frame generation showed {sh} of {r} rendered frames: off for 30 s, Unity presents directly");
                        return false;
                    }
                }
                m_FgReal0 = real; m_FgShown0 = shown;
            }
            catch (Exception) { }
            return on;
        }

        // ---- water simulation every second frame ----
        Game.Simulation.WaterSystem m_WaterSys; bool m_WaterOff, m_WaterOv; int m_WaterFrames, m_WaterSkips; float m_WaterLog;
        static readonly string s_WaterEnv = Environment.GetEnvironmentVariable("CS2_MAC_WATER");
        void WaterBefore()
        {
            UIAssets.Poll(); InputDiag.Tick(); MacInput.Tick(); MacHud.Tick(); TreeShadows.Tick(); TreeLod.Tick(); ShadowEdge(); SunResolution(); WaterLookTick();
            try
            {
                var rate = Enum.TryParse<WaterRate>(s_WaterEnv, out var we) ? we : m_Water;
                if (rate != WaterRate.EverySecondFrame) return;
                m_WaterSys ??= Unity.Entities.World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<Game.Simulation.WaterSystem>();
                var w = m_WaterSys;
                if (w == null || !w.Loaded || !w.Enabled) return;
                m_WaterFrames++;
                if ((m_WaterFrames & 1) == 1) { w.Enabled = false; m_WaterOff = true; m_WaterSkips++; }
                else
                {
                    w.TimeStepOverride = 0f;
                    float st = w.GetTimeStep();
                    if (st > 0f && st < 1f) { w.TimeStepOverride = Mathf.Min(1f, st * 2f); m_WaterOv = true; }
                }
                if (Time.realtimeSinceStartup - m_WaterLog > 30f) { m_WaterLog = Time.realtimeSinceStartup; Debug.Log($"[cs2-mac] water simulation every second frame ({m_WaterSkips} skipped, step {w.TimeStepOverride:F3})"); }
            }
            catch (Exception e) { m_Water = WaterRate.EveryFrame; Debug.LogWarning("[cs2-mac] water rate: " + e.Message); }
        }
        void WaterAfter(ScriptableRenderContext ctx, System.Collections.Generic.List<Camera> cams)
        {
            if (m_WaterSys == null) return;
            if (m_WaterOff) { m_WaterSys.Enabled = true; m_WaterOff = false; }
            if (m_WaterOv) { m_WaterSys.TimeStepOverride = 0f; m_WaterOv = false; }
        }

        [System.Runtime.InteropServices.DllImport("NVUnityPlugin")] static extern void CS2_SafeSize(out int w, out int h);
        static bool SafeSize(out int w, out int h)
        {
            w = h = 0;
            try { CS2_SafeSize(out w, out h); } catch (Exception) { }
            return w > 0 && h > 0;
        }

        // Motion blur smears everything that moves, on top of the upscaler. Switched off once; turning it on again in
        // Options > Graphics stays.
        bool m_MotionBlurDone;
        void MotionBlurOnce()
        {
            if (m_MotionBlurDone) return;
            var gs = SharedSettings.instance?.graphics;
            var mb = gs?.GetQualitySetting<MotionBlurQualitySettings>();
            if (mb == null) return;
            m_MotionBlurDone = true;
            mb.SetLevel(QualitySetting.Level.Disabled, false); mb.ApplyAndSave();
            Debug.Log("[cs2-mac] motion blur off (once)");
            Save();
        }

        // ---- output resolution, shadow size, clouds (checked twice a second; the game's own Apply may rewrite them) ----
        float m_UpkeepT; int m_LastW, m_LastH, m_RefW, m_RefH; int m_HalfFromW, m_HalfFromH; bool m_Halved; int m_ShadowSet = -1;
        static readonly string s_OutEnv = Environment.GetEnvironmentVariable("CS2_MAC_OUTPUT");
        static readonly string s_SuperEnv = Environment.GetEnvironmentVariable("CS2_MAC_SUPERSAMPLE");
        int m_SuperW, m_GresNote;
        VolumetricClouds m_GameClouds; int m_CloudSteps0 = -1, m_CloudLight0; bool m_CloudOv0, m_CloudLOv0, m_CloudsSet;
        void PerfUpkeep()
        {
            if (Time.realtimeSinceStartup - m_UpkeepT < 0.5f) return;
            m_UpkeepT = Time.realtimeSinceStartup;
            var mode = Screen.fullScreenMode;
            bool full = mode == FullScreenMode.FullScreenWindow || mode == FullScreenMode.ExclusiveFullScreen;
            var disp = Screen.currentResolution;
            // the panel's own pixel size (Screen.currentResolution follows the game's resolution in fullscreen)
            int dispW = Display.main.systemWidth, dispH = Display.main.systemHeight;
            var output = Enum.TryParse<OutputResolution>(s_OutEnv, out var oe) ? oe : m_Output;
            var gres = SharedSettings.instance?.graphics?.resolution;
            // the fullscreen size the player chose (on notched panels it is shorter than the panel); half of it keeps the aspect
            int baseW = gres.HasValue && gres.Value.width >= 1280 ? gres.Value.width : dispW, baseH = gres.HasValue && gres.Value.width >= 1280 ? gres.Value.height : dispH;
            // Fullscreen covers only the area below the notch. A size with the whole panel's shape (e.g. 2624x1696) leaves
            // bars left and right that nothing draws into, so old frames stay smeared there.
            int safeW = 0, safeH = 0;
            bool haveSafe = full && SafeSize(out safeW, out safeH);
            // Fullscreen: the output always follows the screen (its area below the notch), never the game's saved resolution.
            // That setting goes stale when the window visits another screen: on 12-13 the game saved 1920x1200 after a
            // test on an external display, and since its shape is within 1% of the panel's, the output became 1440x900.
            // The Mac "Output resolution" option is the control for the size.
            if (haveSafe)
            {
                if ((baseW != (safeW & ~1) || baseH != (safeH & ~1)) && m_GresNote != baseW * 100000 + baseH)
                { m_GresNote = baseW * 100000 + baseH; Debug.Log($"[cs2-mac] game resolution setting {baseW}x{baseH} not used in fullscreen: output follows the screen {safeW}x{safeH}"); }
                baseW = safeW & ~1; baseH = safeH & ~1;
            }
            // Small, low-density screens (e.g. a 1920x1080 external display): the pipeline still works at about the built-in
            // panel's size (2x = 3840x2160 for 1080p, the screen's own shape) and macOS scales the result down, so the picture
            // is supersampled instead of rendered at 3/4 of 1080p. CS2_MAC_SUPERSAMPLE=0 turns it off.
            if (haveSafe && safeW < 2560 && s_SuperEnv != "0")
            {
                int k = Mathf.Max(1, Mathf.CeilToInt(3456f / safeW));
                baseW = (safeW * k) & ~1; baseH = (safeH * k) & ~1;
                if (baseW != m_SuperW) { m_SuperW = baseW; Debug.Log($"[cs2-mac] screen {safeW}x{safeH}: pipeline at {k}x = {baseW}x{baseH}, scaled down by macOS"); }
            }
            if (full && baseW >= 1280)
            {
                int w = baseW, h = baseH;
                if (output == OutputResolution.Half) { w = baseW / 2; h = baseH / 2; }
                else if (output == OutputResolution.TwoThirds) { w = (baseW * 2 / 3) & ~1; h = (baseH * 2 / 3) & ~1; }
                else if (output == OutputResolution.ThreeQuarter) { w = (baseW * 3 / 4) & ~1; h = (baseH * 3 / 4) & ~1; }
                if (Screen.width > w + 1 || Screen.width < w - 1 || Screen.height > h + 1 || Screen.height < h - 1)
                {
                    if (!m_Halved) { m_HalfFromW = Screen.width; m_HalfFromH = Screen.height; }
                    m_Halved = output != OutputResolution.Native; Screen.SetResolution(w, h, mode, disp.refreshRateRatio);
                    Debug.Log($"[cs2-mac] output resolution -> {w}x{h} ({output}, from {baseW}x{baseH})");
                }
            }
            else
            {
                // windowed: back to the game's own resolution setting after a reduced size
                var gr = SharedSettings.instance?.graphics?.resolution;
                bool tiny = Screen.width < 640 || Screen.height < 400;
                if ((m_Halved || tiny) && gr.HasValue && gr.Value.width >= 640)
                {
                    var r = gr.Value;
                    Screen.SetResolution(r.width, r.height, full ? mode : FullScreenMode.Windowed, r.refreshRate);
                    Debug.Log($"[cs2-mac] output resolution {Screen.width}x{Screen.height} -> game setting {r.width}x{r.height}");
                }
                m_Halved = false;
            }
            // HDRP sizes its render targets from the largest screen size it has seen (3456x2168 at startup) and never shrinks
            // them: after halving, every pass loaded/stored attachments 4x the drawn area (tile GPU). Reset once the size is stable.
            // (RTHandles.maxWidth/Height = the size the targets are allocated for; the game's Apply can grow it again)
            if (Screen.width == m_LastW && Screen.height == m_LastH && (RTHandles.maxWidth > Screen.width + 1 || RTHandles.maxHeight > Screen.height + 1)
                && RenderPipelineManager.currentPipeline is UnityEngine.Rendering.HighDefinition.HDRenderPipeline hdrp)
            {
                hdrp.ResetRTHandleReferenceSize(Screen.width, Screen.height);
                m_RefW = Screen.width; m_RefH = Screen.height;
                Debug.Log($"[cs2-mac] render target reference size reset to {Screen.width}x{Screen.height} (now {RTHandles.maxWidth}x{RTHandles.maxHeight})");
            }
            m_LastW = Screen.width; m_LastH = Screen.height;
            // shadow resolution follows output/display width
            var sq = SharedSettings.instance?.graphics?.GetQualitySetting<ShadowsQualitySettings>();
            FindSun();
            if (sq != null && m_Sun != null && sq.enabled)
            {
                int game = sq.directionalShadowResolution, want = game;
                float scale = dispW > 0 ? Mathf.Min(1f, (float)Screen.width / dispW) : 1f;
                // shadow texel size is a world-space property: keep the game's resolution at any output size (512 looked blocky)
                if (want != m_ShadowSet) { m_Sun.SetShadowResolutionOverride(true); m_Sun.SetShadowResolution(want); m_ShadowSet = want; Debug.Log($"[cs2-mac] sun shadow resolution {game} -> {want}"); }
            }
            float gsz = m_FgSize == FrameGenSize.Half ? 0.5f : m_FgSize == FrameGenSize.ThreeQuarter ? 0.75f : m_FgSize == FrameGenSize.Auto ? m_GenAuto : 1f;
            if (gsz != m_FgSizeSet) { try { CS2FG_SetGenScale(gsz); m_FgSizeSet = gsz; Debug.Log("[cs2-mac] frame generation size " + gsz); } catch (Exception) { m_FgSizeSet = gsz; } }
            ApplyProfile();
            MotionBlurOnce();
            ApplySky();
            ApplySsrFog();
            if (m_VfxStep0 < 0) { m_VfxStep0 = UnityEngine.VFX.VFXManager.fixedTimeStep; m_VfxMax0 = UnityEngine.VFX.VFXManager.maxDeltaTime; }
            float vstep = m_Vfx == EffectsRate.ThirtyHz ? Mathf.Max(m_VfxStep0, 1f / 30f) : m_VfxStep0;
            if (UnityEngine.VFX.VFXManager.fixedTimeStep != vstep)
            {
                UnityEngine.VFX.VFXManager.fixedTimeStep = vstep;
                Debug.Log($"[cs2-mac] effects step {vstep:F4} s (game {m_VfxStep0:F4}, max delta {m_VfxMax0:F4})");
            }
            // clouds
            m_GameClouds ??= typeof(CloudsQualitySettings).GetField("m_VolumetricClouds", kAny)?.GetValue(null) as VolumetricClouds;
            if (m_GameClouds != null)
            {
                bool fast = m_Clouds == CloudQuality.Fast;
                if (fast && !m_CloudsSet)
                {
                    m_CloudOv0 = m_GameClouds.numPrimarySteps.overrideState; m_CloudSteps0 = m_GameClouds.numPrimarySteps.value;
                    m_CloudLOv0 = m_GameClouds.numLightSteps.overrideState; m_CloudLight0 = m_GameClouds.numLightSteps.value;
                    m_GameClouds.numPrimarySteps.overrideState = true; m_GameClouds.numPrimarySteps.value = 32;
                    m_GameClouds.numLightSteps.overrideState = true; m_GameClouds.numLightSteps.value = 3;
                    m_CloudsSet = true; Debug.Log($"[cs2-mac] clouds fast: steps {m_CloudSteps0}/{m_CloudLight0} -> 32/3");
                }
                else if (!fast && m_CloudsSet)
                {
                    m_GameClouds.numPrimarySteps.value = m_CloudSteps0; m_GameClouds.numPrimarySteps.overrideState = m_CloudOv0;
                    m_GameClouds.numLightSteps.value = m_CloudLight0; m_GameClouds.numLightSteps.overrideState = m_CloudLOv0;
                    m_CloudsSet = false; Debug.Log("[cs2-mac] clouds: game quality");
                }
            }
        }

        // Shadow filtering is fixed when HDRP creates its pipeline; change the asset value and recreate the pipeline.
        HDShadowFilteringQuality m_GameFilter = (HDShadowFilteringQuality)(-1);
        void RebuildPipeline()
        {
            try
            {
                var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as HDRenderPipelineAsset;
                var f = typeof(HDRenderPipelineAsset).GetField("m_RenderPipelineSettings", kAny);
                if (asset == null || f == null) return;
                var st = (RenderPipelineSettings)f.GetValue(asset);
                if ((int)m_GameFilter < 0) m_GameFilter = st.hdShadowInitParams.shadowFilteringQuality;
                var want = m_Filtering == ShadowFiltering.Soft ? HDShadowFilteringQuality.Medium
                         : m_Filtering == ShadowFiltering.ContactHardening ? HDShadowFilteringQuality.High : m_GameFilter;
                if (st.hdShadowInitParams.shadowFilteringQuality == want) return;
                st.hdShadowInitParams.shadowFilteringQuality = want; f.SetValue(asset, st);
                var qa = QualitySettings.renderPipeline;
                if (qa != null) { QualitySettings.renderPipeline = null; QualitySettings.renderPipeline = qa; }
                else { var ga = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline; UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = null; UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = ga; }
                m_Sun = null; FindSun(); Apply();
                Debug.Log("[cs2-mac] shadow filtering -> " + want + " (pipeline recreated)");
            }
            catch (Exception e) { Debug.LogWarning("[cs2-mac] rebuild: " + e); }
        }
    }
}
