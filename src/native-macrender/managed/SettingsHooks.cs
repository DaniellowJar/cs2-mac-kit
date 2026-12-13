using System;
using System.Collections;
using System.Reflection;
using Game.Settings;
using Game.UI.Menu;

namespace Cs2Mac
{
    // Single entry point the patched Game.dll calls after any Options page is built (Setting.GetPageData and its
    // overrides). New or changed Mac options are added here in C#; no further IL patching for settings edits.
    public static class SettingsHooks
    {
        public static void OnPageData(AutomaticSettings.SettingPageData page, Setting setting)
        {
            try
            {
                if (page == null) return;
                MacUpscalerLabels.Start();
                if (setting is GraphicsSettings)
                {
                    MacGraphicsSettings.Instance.Apply();
                    AddHiddenGameItems(page, setting);
                    AutomaticSettings.FillSettingsPage(page, MacGraphicsSettings.Instance);
                }
            }
            catch (Exception e) { UnityEngine.Debug.LogWarning("[cs2-mac] settings hook: " + e); }
        }

        // Called at the end of Game.Settings.ScreenHelper.RebuildResolutions (patched). Unity on macOS lists the current
        // window size with refresh rate 0/1, while the game's current value carries the display's rate (120 Hz), so the
        // Screen Resolution dropdown found no matching item and showed an empty label. Give such entries the display's rate.
        public static void OnResolutionsRebuilt()
        {
            try
            {
                var t = typeof(ScreenHelper);
                const BindingFlags st = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                var rate = UnityEngine.Screen.currentResolution.refreshRateRatio;
                int fixedN = 0;
                foreach (var name in new[] { "resolutions", "simpleResolutions" })
                {
                    var pi = t.GetProperty(name, st);
                    if (!(pi?.GetValue(null) is ScreenResolution[] arr)) continue;
                    var list = new System.Collections.Generic.List<ScreenResolution>();
                    foreach (var r0 in arr)
                    {
                        var r = r0;
                        if (r.refreshRate.denominator == 0 || r.refreshRate.numerator == 0) { r.refreshRate = rate; fixedN++; }
                        if (!list.Contains(r)) list.Add(r);
                    }
                    pi.SetValue(null, list.ToArray());
                }
                if (fixedN > 0) UnityEngine.Debug.Log("[cs2-mac] resolutions: gave " + fixedN + " entries the display refresh rate " + rate.value.ToString("0.##") + " Hz");
            }
            catch (Exception e) { UnityEngine.Debug.LogWarning("[cs2-mac] resolutions hook: " + e); }
        }

        // The game marks some of its own render settings [SettingsUIHidden] (SSAO/SSR/SSGI/fog/motion blur/DOF/shadow
        // master toggles, fog denoising). Show them in the advanced view under each setting's own group.
        static void AddHiddenGameItems(AutomaticSettings.SettingPageData page, Setting graphics)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var list = graphics.GetType().GetProperty("qualitySettings", any)?.GetValue(graphics) as IEnumerable;
            if (list == null) { UnityEngine.Debug.LogWarning("[cs2-mac] qualitySettings not found"); return; }
            int n = 0;
            foreach (var o in list)
            {
                if (!(o is Setting qs)) continue;
                foreach (var pi in qs.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (pi.DeclaringType != qs.GetType() || pi.GetCustomAttribute<SettingsUIHiddenAttribute>() == null || pi.GetCustomAttribute<SettingsUIDeveloperAttribute>() != null) continue;
                    var proxy = new AutomaticSettings.ProxyProperty(pi);
                    var wt = AutomaticSettings.GetWidgetType(proxy);
                    if (wt == AutomaticSettings.WidgetType.None) continue;
                    var sec = pi.GetCustomAttribute<SettingsUISectionAttribute>() ?? qs.GetType().GetCustomAttribute<SettingsUISectionAttribute>();
                    string tab = sec?.tab ?? "General", sg = sec?.simpleGroup ?? qs.GetType().Name, ag = sec?.advancedGroup ?? sg;
                    var item = new AutomaticSettings.SettingItemData(wt, qs, proxy, page.prefix) { isAdvanced = true, simpleGroup = sg, advancedGroup = ag };
                    page[tab].AddItem(item); page.AddGroup(sg); page.AddGroup(ag); n++;
                }
            }
            UnityEngine.Debug.Log("[cs2-mac] hidden game graphics items shown: " + n);
        }
    }
}
