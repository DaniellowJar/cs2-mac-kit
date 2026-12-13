using System;
using System.Collections.Generic;
using Colossal;

namespace Cs2Mac
{
    // Relabels the game's upscaler option (HDRP's DLSS slot, implemented on Mac by MetalFX) through the game's own
    // localization sources, like a mod would; Locale.cok stays untouched. Started from DLSSPass.SetupFeature (patched).
    public static class MacUpscalerLabels
    {
        private static bool s_Started, s_Done;

        public static void Start()
        {
            if (s_Started) return;
            s_Started = true;
            UnityEngine.Application.onBeforeRender += Poll;
        }

        private static void Poll()
        {
            if (s_Done) return;
            var lm = Game.SceneFlow.GameManager.instance?.localizationManager;
            if (lm == null) return;
            string[] locales = lm.GetSupportedLocales();
            if (locales == null || locales.Length == 0) return;
            foreach (var id in locales) lm.AddSource(id, new Source(id == "en-US"));
            lm.ReloadActiveLocale();
            s_Done = true;
            UnityEngine.Application.onBeforeRender -= Poll;
            UnityEngine.Debug.Log("[cs2-mac] Mac labels installed for " + locales.Length + " locales");
        }

        private sealed class Source : IDictionarySource
        {
            private readonly bool m_English;
            public Source(bool english) { m_English = english; }

            public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
            {
                yield return new KeyValuePair<string, string>("Options.DLSSQUALITY[MaximumQuality]", "MFX2");
                yield return new KeyValuePair<string, string>("Options.DLSSQUALITY[Balanced]", "MFX3");
                yield return new KeyValuePair<string, string>("Options.DLSSQUALITY[MaximumPerformance]", "MFX4");
                yield return new KeyValuePair<string, string>("Options.DLSSQUALITY[UltraPerformance]", m_English ? "MFX8 (not recommended)" : "MFX8");
                yield return new KeyValuePair<string, string>("Options.OPTION[GraphicsSettings.dlssQuality]", "MetalFX Upscaling");
                yield return new KeyValuePair<string, string>("Options.OPTION[DynamicResolutionScaleSettings.dlssQuality]", "MetalFX Upscaling");
                yield return new KeyValuePair<string, string>("Options.DYNRESUPSCALEFILTER[DLSS]", "Apple MetalFX Upscaling");
                yield return new KeyValuePair<string, string>("Options.OPTION[DynamicResolutionScaleSettings.dlssQuality]", "MetalFX Quality");
                if (m_English)
                {
                    foreach (var kv in English) yield return kv;
                    const string d = "Renders fewer pixels and rebuilds a sharp full-resolution image with Apple MetalFX. " +
                                     "MFX2 renders half the pixels, MFX3 a third, MFX4 a quarter, MFX8 an eighth (visibly softer). " +
                                     "Replaces anti-aliasing while active.";
                    yield return new KeyValuePair<string, string>("Options.OPTION_DESCRIPTION[GraphicsSettings.dlssQuality]", d);
                }
            }

            static KeyValuePair<string, string> E(string k, string v) => new KeyValuePair<string, string>(k, v);
            static readonly KeyValuePair<string, string>[] English =
            {
                E("Options.BENCHMARK_WINDOWS_BUILD", "macOS build (Apple silicon)"),
                E("Options.GROUP[Graphics.MacShadows]", "Apple silicon / Metal: Shadows"),
                E("Options.GROUP[Graphics.MacFog]", "Apple silicon / Metal: Fog"),
                E("Options.GROUP[Graphics.MacUpscaling]", "Apple silicon / Metal: Upscaling"),
                E("Options.OPTION[MacGraphicsSettings.upscaleStage]", "MetalFX stage"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.upscaleStage]", "Where MetalFX upscales the image. Before post-processing: depth of field, motion blur and bloom run at full screen resolution (sharpest, slowest). After post-processing: they run at the render resolution and MetalFX upscales the finished image (much faster)."),
                E("Options.UPSCALESTAGE[BeforePost]", "Before post-processing"),
                E("Options.UPSCALESTAGE[AfterDepthOfField]", "After depth of field"),
                E("Options.UPSCALESTAGE[AfterPost]", "After post-processing"),
                E("Options.OPTION[MacGraphicsSettings.terrainMatchesRenderResolution]", "Terrain detail follows render resolution"),
                E("Options.OPTION[MacGraphicsSettings.outputResolution]", "Fullscreen output resolution"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.outputResolution]", "Half draws the game at half the display's pixel size and lets macOS scale it to the screen. Much faster, slightly softer. Applies in fullscreen only."),
                E("Options.OUTPUTRESOLUTION[Native]", "Native"),
                E("Options.OUTPUTRESOLUTION[Half]", "Half (fast)"),
                E("Options.OUTPUTRESOLUTION[ThreeQuarter]", "Three quarters (sharp)"),
                E("Options.OUTPUTRESOLUTION[TwoThirds]", "Two thirds (balanced)"),
                E("Options.OPTION[MacGraphicsSettings.effectsFollowOutputResolution]", "Shadows follow output resolution"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.effectsFollowOutputResolution]", "Sizes the sun's shadow maps for the output resolution, so shadows keep the same sharpness per pixel at a lower cost."),
                E("Options.OPTION[MacGraphicsSettings.cloudQuality]", "Volumetric cloud quality"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.cloudQuality]", "Fast uses fewer ray-marching steps for the volumetric clouds."),
                E("Options.CLOUDQUALITY[Game]", "Game"),
                E("Options.CLOUDQUALITY[Fast]", "Fast"),
                E("Options.OPTION[MacGraphicsSettings.waterSimulation]", "Water simulation rate"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.waterSimulation]", "Every second frame runs the GPU water simulation half as often with twice the time step, the same water time for half the cost (as the game does by itself at a lower frame rate)."),
                E("Options.WATERRATE[EveryFrame]", "Every frame"),
                E("Options.WATERRATE[EverySecondFrame]", "Every second frame"),
                E("Options.OPTION[MacGraphicsSettings.renderProfile]", "Render setup"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.renderProfile]", "Apple silicon: one setup tuned for this Mac. All effects at High, MetalFX always on and dynamic resolution holding the frame rate; the game's quality presets then do not change rendering. Game settings: use the game's own presets."),
                E("Options.RENDERPROFILE[AppleSilicon]", "Apple silicon (tuned)"),
                E("Options.RENDERPROFILE[GameSettings]", "Game settings"),
                E("Options.OPTION[MacGraphicsSettings.dynamicResolution]", "Dynamic resolution"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.dynamicResolution]", "Changes the MetalFX render resolution twice a second to hold the target frame rate: sharper in quiet scenes, lower only when the scene gets heavy. Replaces the fixed MetalFX quality modes while on."),
                E("Options.OPTION[MacGraphicsSettings.targetFrameRate]", "Target frame rate"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.targetFrameRate]", "Frames per second on screen that dynamic resolution aims for (with frame generation, half of them are rendered)."),
                E("Options.OPTION[MacGraphicsSettings.dynamicResolutionMin]", "Lowest render scale"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.dynamicResolutionMin]", "Smallest render size per axis dynamic resolution may use. Below 0.5 the image gets grainy."),
                E("Options.OPTION[MacGraphicsSettings.dynamicResolutionMax]", "Highest render scale"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.dynamicResolutionMax]", "Largest render size per axis dynamic resolution may use."),
                E("Options.OPTION[MacGraphicsSettings.frameGenerationSize]", "Frame generation size"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.frameGenerationSize]", "Size the in-between frames are generated at before they are scaled to the screen. Full looks best; smaller is faster but every second frame is softer. Auto uses Full and goes smaller only when the render size is already at its minimum."),
                E("Options.FRAMEGENSIZE[Full]", "Full"),
                E("Options.FRAMEGENSIZE[ThreeQuarter]", "Three quarters"),
                E("Options.FRAMEGENSIZE[Half]", "Half"),
                E("Options.FRAMEGENSIZE[Auto]", "Auto (Full when there is time)"),
                E("Options.OPTION[MacGraphicsSettings.skyRefresh]", "Sky lighting refresh"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.skyRefresh]", "Throttled updates the sky's reflection and ambient lighting four times a second instead of every frame. The sky changes slowly, so it looks the same."),
                E("Options.SKYREFRESH[EveryFrame]", "Every frame"),
                E("Options.SKYREFRESH[Throttled]", "Four times a second"),
                E("Options.OPTION[MacGraphicsSettings.ssrRaySteps]", "Reflection ray steps"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.ssrRaySteps]", "Steps per screen-space reflection ray. -1 keeps the game's value."),
                E("Options.OPTION[MacGraphicsSettings.volumetricFogBudget]", "Volumetric fog detail"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.volumetricFogBudget]", "Size of the volumetric fog grid. The fog is smooth haze, so a coarser grid looks the same and costs much less. -1 keeps the game's value."),
                E("Options.OPTION[MacGraphicsSettings.effectsSimulationRate]", "Effects simulation rate"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.effectsSimulationRate]", "Particle effects (foam, smoke, fire) step 30 times a second instead of 60."),
                E("Options.EFFECTSRATE[Game]", "Game"),
                E("Options.EFFECTSRATE[ThirtyHz]", "30 per second"),
                E("Options.OPTION[MacGraphicsSettings.frameGeneration]", "MetalFX frame generation"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.frameGeneration]", "Shows a generated frame between every two rendered frames, so the game appears up to twice as smooth. Needs MetalFX upscaling. Adds about half a frame of latency."),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.terrainMatchesRenderResolution]", "The terrain sizes its triangles in screen pixels. With MetalFX the scene renders at a lower resolution, so without this the terrain uses up to four times more triangles than the rendered image can show."),
                E("Options.OPTION[MacGraphicsSettings.shadowCascades]", "Sun shadow cascades"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.shadowCascades]", "Number of sun shadow cascades. -1 keeps the game's value for the chosen shadow quality."),
                E("Options.OPTION[MacGraphicsSettings.shadowDistance]", "Sun shadow distance"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.shadowDistance]", "How far from the camera sun shadows are drawn, in metres. -1 keeps the game's value."),
                E("Options.OPTION[MacGraphicsSettings.shadowFiltering]", "Shadow edge filtering"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.shadowFiltering]", "Soft: fixed-width soft edges (cheaper). Contact hardening: edges sharpen near the caster (PCSS). Changing it recreates the render pipeline (a short hitch)."),
                E("Options.SHADOWFILTERING[Game]", "Game default"),
                E("Options.SHADOWFILTERING[Soft]", "Soft"),
                E("Options.SHADOWFILTERING[ContactHardening]", "Contact hardening"),
                E("Options.OPTION[MacGraphicsSettings.softShadowBlockerSamples]", "Contact-hardening blocker samples"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.softShadowBlockerSamples]", "Samples used to find the shadow caster distance. -1 keeps the game's value."),
                E("Options.OPTION[MacGraphicsSettings.softShadowFilterSamples]", "Contact-hardening filter samples"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.softShadowFilterSamples]", "Samples used to blur the shadow edge. -1 keeps the game's value."),
                E("Options.OPTION[MacGraphicsSettings.treeShadows]", "Tree shadows"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.treeShadows]", "Game: every leaf casts its shadow. Simple: stand-in crowns cast instead (faster, but looks worse). Takes effect after a restart."),
                E("Options.TREESHADOWMODE[Simple]", "Simple (fast)"),
                E("Options.TREESHADOWMODE[Game]", "Every leaf"),
                E("Options.OPTION[MacGraphicsSettings.waterDetail]", "Water detail"),
                E("Options.WATERLOOK[Rich]", "Rich (foam, glare)"),
                E("Options.WATERLOOK[Game]", "Game"),
                E("Options.TREEDETAIL[Balanced]", "Balanced"),
                E("Options.TREEDETAIL[Game]", "Game"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.waterDetail]", "Rich: whitecap foam on open water and stronger sun glare on distant water. Game: the game's own water look."),
                E("Options.OPTION[MacGraphicsSettings.treeDetail]", "Tree detail distance"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.treeDetail]", "Balanced: distant trees switch to their simple card a bit closer, which makes forests much faster. Takes effect after a restart."),
                E("Options.OPTION[MacGraphicsSettings.sunShadowResolution]", "Sun shadow resolution"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.sunShadowResolution]", "Size of each sun shadow cascade. -1 uses the game's value (4096 at High)."),
                E("Options.OPTION[MacGraphicsSettings.shadowEdge]", "Far shadow edge"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.shadowEdge]", "Soft: shadows reach further and fade out gradually when zoomed out."),
                E("Options.SHADOWEDGEMODE[Soft]", "Soft fade"),
                E("Options.SHADOWEDGEMODE[Game]", "Game"),
                E("Options.OPTION[MacGraphicsSettings.farCascadeRefresh]", "Distant shadow refresh"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.farCascadeRefresh]", "Staggered: the nearest cascade updates every frame, the distant ones take turns."),
                E("Options.CASCADEREFRESH[EveryFrame]", "Every frame"),
                E("Options.CASCADEREFRESH[Staggered]", "Staggered"),
                E("Options.OPTION[MacGraphicsSettings.volumetricFogDistance]", "Volumetric fog distance"),
                E("Options.OPTION_DESCRIPTION[MacGraphicsSettings.volumetricFogDistance]", "Depth covered by the volumetric fog grid, in metres. -1 keeps the game's value."),
                E("Options.OPTION[DynamicResolutionScaleSettings.enabled]", "Dynamic resolution"),
                E("Options.OPTION[DepthOfFieldQualitySettings.enabled]", "Depth of field"),
                E("Options.OPTION[ExtraQualitySettings.enabled]", "Extra quality settings"),
                E("Options.OPTION[FogQualitySettings.enabled]", "Fog"),
                E("Options.OPTION[MotionBlurQualitySettings.enabled]", "Motion blur"),
                E("Options.OPTION[SSAOQualitySettings.enabled]", "Ambient occlusion (SSAO)"),
                E("Options.OPTION[SSGIQualitySettings.enabled]", "Screen space global illumination"),
                E("Options.OPTION[SSRQualitySettings.enabled]", "Screen space reflections"),
                E("Options.OPTION[ShadowsQualitySettings.enabled]", "Shadows"),
                E("Options.OPTION[VolumetricsQualitySettings.enabled]", "Volumetric fog and lights"),
                E("Options.OPTION[VolumetricsQualitySettings.denoisingMode]", "Volumetric fog denoising"),
                E("Options.OPTION_DESCRIPTION[VolumetricsQualitySettings.denoisingMode]", "Reprojection reuses earlier frames (smoother, more memory); Gaussian blurs the current frame (lighter)."),
                E("Options.FOGDENOISINGMODE[None]", "None"),
                E("Options.FOGDENOISINGMODE[Reprojection]", "Reprojection"),
                E("Options.FOGDENOISINGMODE[Gaussian]", "Gaussian"),
                E("Options.FOGDENOISINGMODE[Both]", "Both"),
                E("Options.OPTION_DESCRIPTION[DynamicResolutionScaleSettings.dlssQuality]", "Sets the Apple MetalFX upscaling quality profile."),
            };

            public void Unload() { }
        }
    }
}
