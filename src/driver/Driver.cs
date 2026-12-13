// Test driver only: starts New Game through the game's own UI event and saves what the game itself
// presents. It draws nothing.
using System;
using System.Linq;
using System.Collections;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;


public static class Cs2Bytes
{
    public static unsafe byte[] Of<T>(Unity.Collections.NativeList<T> l) where T : unmanaged
    {
        int n = l.Length * sizeof(T); var b = new byte[n];
        if (n > 0) System.Runtime.InteropServices.Marshal.Copy((IntPtr)Unity.Collections.LowLevel.Unsafe.NativeListUnsafeUtility.GetUnsafeReadOnlyPtr(l), b, 0, n);
        return b;
    }
    public static unsafe int Size<T>() where T : unmanaged => sizeof(T);
}

public static class Cs2Unb { public static unsafe IntPtr Unb(object o) { return (IntPtr)System.Reflection.Pointer.Unbox(o); } }

public static class Cs2DriverBoot
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    public static void EarlyBurst()
    {
        // scaffolding: load the AOT-compiled Burst library before anything reads BurstCompiler.IsEnabled (it is cached on first read)
        var lib = Environment.GetEnvironmentVariable("CS2_DRIVER_BURSTLIB");
        if (string.IsNullOrEmpty(lib)) return;
        try
        {
            var bf = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var rt = Type.GetType("Unity.Burst.BurstRuntime, Unity.Burst");
            var ok = rt?.GetMethod("LoadAdditionalLibrary", bf)?.Invoke(null, new object[] { lib });
            Debug.Log("[DRIVER] EARLY BURST load=" + ok);
        }
        catch (Exception e) { Debug.Log("[DRIVER] EARLY BURST ERR " + e.Message); }
    }
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    public static void Boot()
    {
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_OUT") == null) return;
        var go = new GameObject("Cs2Driver");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.AddComponent<Cs2Driver>();
        Debug.Log("[DRIVER] boot");
    }
}

public sealed class Cs2Driver : MonoBehaviour
{
    [DllImport("cohtml_Unity3DPlugin")] static extern bool cs2_webkit_host_eval(string javascript);

    static bool terrainDumpDone, terrainDump2Done;
    static string TStats(Unity.Collections.NativeArray<ushort> a)
    {
        int mn = 65535, mx = 0; var seen = new System.Collections.Generic.HashSet<ushort>(); long sum = 0; int odd = 0;
        for (int i = 0; i < a.Length; i++) { ushort v = a[i]; if (v < mn) mn = v; if (v > mx) mx = v; sum += v; if ((v & 0xFF) != 0) odd++; if (seen.Count < 70000) seen.Add(v); }
        return $"n={a.Length} min={mn} max={mx} mean={(a.Length > 0 ? sum / (double)a.Length : 0):F1} distinct={seen.Count} lowByteNonZero={odd}";
    }
    static void TerrainDump(string pre = "t-", bool copytest = true)
    {
        var dir = Environment.GetEnvironmentVariable("CS2_DRIVER_OUT") ?? "/tmp";
        var w0 = Unity.Entities.World.DefaultGameObjectInjectionWorld;
        var ter = w0.GetExistingSystemManaged<Game.Simulation.TerrainSystem>();
        var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var hd = ter.GetHeightData(true);
        var cpu = (Unity.Collections.NativeArray<ushort>)typeof(Game.Simulation.TerrainSystem).GetField("m_CPUHeights", bf).GetValue(ter);
        Log($"TDUMP cpu {TStats(cpu)} res={hd.resolution} scale={hd.scale} offset={hd.offset} heightScaleOffset={ter.heightScaleOffset}");
        if (cpu.IsCreated) System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, pre + "cpu.u16"), cpu.Reinterpret<byte>(2).ToArray());
        foreach (var lf in new[] { "m_LaneCullList", "m_BuildingCullList", "m_TriangleCullList", "m_EdgeCullList" })
        {
            try
            {
                var fi = typeof(Game.Simulation.TerrainSystem).GetField(lf, bf); var lv = fi.GetValue(ter);
                var et = fi.FieldType.GetGenericArguments()[0];
                var bytes = (byte[])typeof(Cs2Bytes).GetMethod("Of").MakeGenericMethod(et).Invoke(null, new[] { lv });
                int sz = (int)typeof(Cs2Bytes).GetMethod("Size").MakeGenericMethod(et).Invoke(null, null);
                int nan = 0, inf = 0, nf = bytes.Length / 4; float mn = float.MaxValue, mx = float.MinValue;
                for (int i = 0; i < nf; i++) { float f = BitConverter.ToSingle(bytes, i * 4); if (float.IsNaN(f)) nan++; else if (float.IsInfinity(f)) inf++; else { if (f < mn) mn = f; if (f > mx) mx = f; } }
                Log($"TDUMP {lf} {et.Name} count={(sz > 0 ? bytes.Length / sz : 0)} size={sz} floats: nan={nan} inf={inf} min={mn} max={mx}");
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"{pre}{lf}.bin"), bytes);
            }
            catch (Exception e) { Log($"TDUMP {lf} ERR {e.Message}"); }
        }
        if (copytest) try
        {
            // CopyTexture test: same call shape as TerrainSystem.DrawHeightAdjustments (array slice region -> temp 2D RT)
            var casc = typeof(Game.Simulation.TerrainSystem).GetField("m_HeightmapCascade", bf).GetValue(ter) as RenderTexture;
            foreach (var region in new[] { true, false })
            {
                var cb = new UnityEngine.Rendering.CommandBuffer { name = "cs2 copytest" };
                int id = Shader.PropertyToID("_Cs2CopyTest");
                cb.GetTemporaryRT(id, casc.width, casc.height, 0, FilterMode.Point, casc.graphicsFormat);
                var dst = new RenderTexture(casc.width, casc.height, 0, casc.graphicsFormat) { filterMode = FilterMode.Point }; dst.Create();
                if (region) { cb.CopyTexture(casc, 1, 0, 512, 512, 2048, 2048, id, 0, 0, 512, 512); cb.CopyTexture(id, 0, 0, 512, 512, 2048, 2048, dst, 0, 0, 512, 512); }
                else { cb.CopyTexture(casc, 1, id, 0); cb.CopyTexture(id, dst); }
                cb.ReleaseTemporaryRT(id);
                Graphics.ExecuteCommandBuffer(cb);
                var r1 = UnityEngine.Rendering.AsyncGPUReadback.Request(dst); r1.WaitForCompletion();
                var r2 = UnityEngine.Rendering.AsyncGPUReadback.Request(casc, 0, 0, casc.width, 0, casc.height, 1, 1); r2.WaitForCompletion();
                var a = r1.GetData<ushort>(); var b = r2.GetData<ushort>(); int same = 0, zero = 0, tot = 0;
                for (int y = 600; y < 2400; y += 7) for (int x = 600; x < 2400; x += 7) { int i = y * casc.width + x; tot++; if (a[i] == b[i]) same++; if (a[i] == 0) zero++; }
                Log($"COPYTEST region={region} samples={tot} same={same} zero={zero}");
                dst.Release();
            }
        }
        catch (Exception e) { Log("COPYTEST ERR " + e.Message); }
        foreach (var fname in new[] { "m_Heightmap", "m_HeightmapCascade", "m_DownscaledHeightmap", "m_WorldMapEditable" })
        {
            var rt = typeof(Game.Simulation.TerrainSystem).GetField(fname, bf).GetValue(ter) as RenderTexture;
            if (rt == null) { Log($"TDUMP {fname} null"); continue; }
            int layers = rt.dimension == UnityEngine.Rendering.TextureDimension.Tex2DArray ? rt.volumeDepth : 1;
            Log($"TDUMP {fname} {rt.width}x{rt.height} layers={layers} fmt={rt.graphicsFormat} dim={rt.dimension} mips={rt.mipmapCount} filter={rt.filterMode}");
            for (int l = 0; l < layers; l++)
            {
                var req = layers > 1 ? UnityEngine.Rendering.AsyncGPUReadback.Request(rt, 0, 0, rt.width, 0, rt.height, l, 1) : UnityEngine.Rendering.AsyncGPUReadback.Request(rt);
                req.WaitForCompletion();
                if (req.hasError) { Log($"TDUMP {fname}[{l}] readback error"); continue; }
                var data = req.GetData<ushort>();
                Log($"TDUMP {fname}[{l}] {TStats(data)}");
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"{pre}{fname}-{l}.u16"), data.Reinterpret<byte>(2).ToArray());
            }
        }
            try
        {
            var tms = w0.GetExistingSystemManaged<Game.Rendering.TerrainMaterialSystem>();
            foreach (var sname in new[] { "m_SplatMap", "m_SplatWorldMap" })
            {
                var srt = typeof(Game.Rendering.TerrainMaterialSystem).GetField(sname, bf).GetValue(tms) as RenderTexture;
                if (srt == null) { Log($"TDUMP {sname} null"); continue; }
                var sr = UnityEngine.Rendering.AsyncGPUReadback.Request(srt); sr.WaitForCompletion();
                if (sr.hasError) { Log($"TDUMP {sname} readback error"); continue; }
                var sd = sr.GetData<byte>(); long sum = 0; for (int i = 0; i < sd.Length; i += 97) sum += sd[i];
                Log($"TDUMP {sname} {srt.width}x{srt.height} fmt={srt.graphicsFormat} bytes={sd.Length} sampledSum={sum}");
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"{pre}{sname}.rgba8"), sd.ToArray());
            }
        }
        catch (Exception ex) { Log("TDUMP splat ERR " + ex.Message); }
    }

    static void Log(string s) => Debug.Log("[DRIVER] " + s);
    float menuAt = -1, cityAt = -1;
    bool saveAsDone;
    bool hooked;

    [DllImport("NVUnityPlugin")] static extern void CS2FG_SetEnabled(int on);
    [DllImport("NVUnityPlugin")] static extern void CS2FG_SetGenScale(float f);

    // the batch system picks each object's LODs when the object or the camera changes: make it pick again
    static void RefreshTrees(Unity.Entities.World world)
    {
        var tq = world.EntityManager.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Objects.Tree>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Transform>());
        world.EntityManager.AddComponent<Game.Common.BatchesUpdated>(tq);
    }

    // the steps of the game's own "Continue", for a save picked by its file name
    static void LoadSave(string name)
    {
        var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
        Game.Assets.SaveGameMetadata pick = null;
        foreach (var a in Colossal.IO.AssetDatabase.AssetDatabase.global.AllAssets())
            if (a is Game.Assets.SaveGameMetadata m && (m.name == name || m.target?.displayName == name)) { pick = m; break; }
        if (pick == null) { Log("LOADSAVE not found: " + name); return; }
        var maps = world.GetOrCreateSystemManaged<Game.UI.MapMetadataSystem>();
        maps.mapName = pick.target.mapName; maps.prefabReferences = pick.target.prefabReferences;
        Log($"LOADSAVE {pick.name} map={pick.target.mapName}");
        Game.SceneFlow.GameManager.instance.Load(Game.GameMode.Game, Colossal.Serialization.Entities.Purpose.LoadGame, pick);
    }

    static readonly int Fps = int.Parse(Environment.GetEnvironmentVariable("CS2_DRIVER_FPS") ?? "10");
    void LateUpdate()
    {
        QualitySettings.vSyncCount = 0; Application.targetFrameRate = Fps;   // keep GPU duty low
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_KEEPSIZE") != "1" && (Screen.width > 700 || Screen.fullScreen)) Screen.SetResolution(640, 360, FullScreenMode.Windowed);
    }

    static bool selfTested;
    bool displayMoved;
    // CS2_DRIVER_DISPLAY=<index or part of the name>: move the game window to that screen once it is up (-monitor is ignored on macOS)
    System.Collections.IEnumerator MoveToDisplay(string want)
    {
        var list = new System.Collections.Generic.List<DisplayInfo>();
        Screen.GetDisplayLayout(list);
        int pick = -1;
        for (int i = 0; i < list.Count; i++)
        {
            Log($"display {i}: {list[i].name} {list[i].width}x{list[i].height} @{list[i].refreshRate.value:F0} Hz" + (list[i].Equals(Screen.mainWindowDisplayInfo) ? " (game window)" : ""));
            if (pick < 0 && (want == i.ToString() || (want.Length > 1 && (list[i].name ?? "").IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0))) pick = i;
        }
        if (pick < 0) { Log("display '" + want + "' not found"); yield break; }
        if (list[pick].Equals(Screen.mainWindowDisplayInfo)) { Log("game window already on display " + pick); yield break; }
        var d = list[pick];
        yield return Screen.MoveMainWindowTo(in d, new Vector2Int(0, 0));
        Log($"moved game window to display {pick} ({d.name}); screen now {Screen.width}x{Screen.height}");
    }

    void Update()
    {
        if (!displayMoved && Time.frameCount > 30 && Environment.GetEnvironmentVariable("CS2_DRIVER_DISPLAY") is string dw && dw.Length > 0)
        { displayMoved = true; StartCoroutine(MoveToDisplay(dw)); }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_SELFTEST") == "1")
        {
            if (!selfTested && Time.frameCount > 20 && Time.realtimeSinceStartup > 12)
            {
                selfTested = true;
                StartCoroutine(CameraTest());
            }
            return;
        }
        var gm = Game.SceneFlow.GameManager.instance;
        if (hooked || gm == null) return;
        hooked = true;
        gm.onGameLoadingComplete += (purpose, mode) =>
        {
            Log($"loadingComplete purpose={purpose} mode={mode} t={Time.realtimeSinceStartup:F0}");
            if (mode == Game.GameMode.MainMenu && menuAt < 0) menuAt = Time.realtimeSinceStartup;
            if (mode == Game.GameMode.Game && cityAt < 0) cityAt = Time.realtimeSinceStartup;
        };
        StartCoroutine(Run());
    }

    // Diagnostic only: draw one quad with various shaders into an off-screen target and read it back.
    static string Read(RenderTexture rt)
    {
        var req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32);
        req.WaitForCompletion();
        if (req.hasError) return "readback error";
        var d = req.GetData<Color32>();
        int red = 0, bg = 0, other = 0;
        foreach (var p in d)
            if (p.r > 200 && p.g < 60 && p.b < 60) red++; else if (p.b > 200 && p.r < 60 && p.g < 60) bg++; else other++;
        var c = d[d.Length / 2 + rt.width / 2];
        return $"red={100 * red / d.Length}% clear={100 * bg / d.Length}% other={100 * other / d.Length}% centre=({c.r},{c.g},{c.b},{c.a})";
    }

    static void SelfTest()
    {
        var names = new System.Collections.Generic.SortedSet<string>();
        foreach (var sh in Resources.FindObjectsOfTypeAll<Shader>()) names.Add(sh.name);
        Log("loaded shaders: " + string.Join(" | ", names));
        var quad = new Mesh();
        quad.vertices = new[] { new Vector3(-.5f, -.5f, 0), new Vector3(-.5f, .5f, 0), new Vector3(.5f, .5f, 0), new Vector3(.5f, -.5f, 0) };
        quad.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
        quad.colors = new[] { Color.white, Color.white, Color.white, Color.white };
        quad.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
        quad.triangles = new[] { 0, 1, 2, 0, 2, 3, 2, 1, 0, 3, 2, 0 };
        var red = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        for (int y = 0; y < 4; y++) for (int x = 0; x < 4; x++) red.SetPixel(x, y, Color.red);
        red.Apply();
        var rt = new RenderTexture(64, 64, 24, RenderTextureFormat.ARGB32);
        rt.Create();
        void Clear() { RenderTexture.active = rt; GL.Clear(true, true, Color.blue); }

        Clear(); Log("clear only: " + Read(rt));
        Clear(); Graphics.Blit(red, rt); Log("Graphics.Blit (converted Hidden/BlitCopy): " + Read(rt));
        Clear(); Graphics.CopyTexture(red, 0, 0, 0, 0, 4, 4, rt, 0, 0, 0, 0); Log("CopyTexture 4x4 (no shader): " + Read(rt));
        foreach (var name in new[] { "Hidden/Internal-Colored", "Hidden/InternalErrorShader", "Sprites/Default", "Unlit/Texture", "Unlit/Color",
                                     "UI/Default", "Hidden/Internal-GUITexture", "Hidden/BlitCopy", "Legacy Shaders/Diffuse" })
        {
            var sh = Shader.Find(name);
            if (sh == null) { Log(name + ": not found"); continue; }
            var m = new Material(sh) { mainTexture = red };
            m.SetColor("_Color", Color.red);
            if (name == "Hidden/Internal-Colored") m.SetInt("_Cull", 0);
            Clear();
            var cmd = new UnityEngine.Rendering.CommandBuffer();
            cmd.SetRenderTarget(rt);
            cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-1, 1, -1, 1, -1, 1));
            cmd.DrawMesh(quad, Matrix4x4.identity, m, 0, 0);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Release();
            Log($"mesh with {name} supported={sh.isSupported} passes={m.passCount}: " + Read(rt));
            Clear();
            if (m.SetPass(0)) { Graphics.DrawMeshNow(quad, Matrix4x4.identity); Log($"  DrawMeshNow {name}: " + Read(rt)); }
            else Log($"  {name}: SetPass false");
        }
        var vp = GL.GetGPUProjectionMatrix(Matrix4x4.Ortho(-1, 1, -1, 1, -1, 1), true);
        var data = new byte[2912];
        void Put(int off, Matrix4x4 mx) { for (int i = 0; i < 16; i++) BitConverter.GetBytes(mx[i]).CopyTo(data, off + 4 * i); }
        Put(320, vp);
        var cb = new ComputeBuffer(2912 / 4, 4, ComputeBufferType.Constant);
        cb.SetData(data);
        foreach (var name in new[] { "HDRP/Unlit", "HDRP/Lit" })
        {
            var m = new Material(Shader.Find(name));
            m.SetColor("_UnlitColor", Color.red); m.SetInt("_CullMode", 0); m.SetInt("_CullModeForward", 0);
            m.SetInt("_ZTestDepthEqualForOpaque", 8); m.SetInt("_ZTestGBuffer", 8);
            for (int pass = 0; pass < m.passCount; pass++)
            {
                var cmd = new UnityEngine.Rendering.CommandBuffer();
                cmd.SetRenderTarget(rt);
                cmd.ClearRenderTarget(true, true, Color.blue, SystemInfo.usesReversedZBuffer ? 0f : 1f);
                cmd.SetGlobalConstantBuffer(cb, Shader.PropertyToID("ShaderVariablesGlobal"), 0, 2912);
                cmd.DrawMesh(quad, Matrix4x4.identity, m, 0, pass);
                Graphics.ExecuteCommandBuffer(cmd);
                cmd.Release();
                Log($"direct {name} pass {pass} {m.GetPassName(pass)}: " + Read(rt));
            }
        }
        cb.Release();
        RenderTexture.active = null;
    }

    // Diagnostic only: an HDRP camera of our own looking at a cube; count pixels that change when the cube is present.
    IEnumerator CameraTest()
    {
        var rt = new RenderTexture(128, 128, 24, RenderTextureFormat.ARGBHalf);
        rt.Create();
        var camGo = new GameObject("DriverTestCamera");
        var cam = camGo.AddComponent<Camera>();
        cam.targetTexture = rt; cam.depth = 50; cam.nearClipPlane = 0.1f; cam.farClipPlane = 100; cam.fieldOfView = 60;
        camGo.transform.position = new Vector3(5000, 5000, 5000);
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.transform.position = camGo.transform.position + Vector3.forward * 3f;
        cube.transform.rotation = Quaternion.Euler(20, 30, 0);
        cube.transform.localScale = Vector3.one * 2f;
        var renderer = cube.GetComponent<MeshRenderer>();
        Color[] Grab()
        {
            var req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            return req.GetData<Color>().ToArray();
        }
        var hd = camGo.AddComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>();
        hd.clearColorMode = UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData.ClearColorMode.Color;
        hd.backgroundColorHDR = new Color(0, 0, 1, 1);
        var F = typeof(UnityEngine.Rendering.HighDefinition.FrameSettingsField);
        var paths = new (string, string[])[] {
            ("default", new string[0]),
            ("no-DeferredTile", new[] { "DeferredTile" }),
            ("no-ComputeLight", new[] { "DeferredTile", "ComputeLightEvaluation", "ComputeLightVariants", "ComputeMaterialVariants" }),
            ("forward", new[] { "forward" }) };
        var m = new Material(Shader.Find("HDRP/Lit")); m.SetColor("_BaseColor", Color.green); m.SetColor("_EmissiveColor", new Color(0, 0.5f, 0, 1));
        UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(m);
        renderer.sharedMaterial = m; renderer.enabled = true;
        foreach (var (label, off) in paths)
        {
            hd.customRenderingSettings = true;
            var mask = new UnityEngine.Rendering.HighDefinition.FrameSettingsOverrideMask();
            void Set(UnityEngine.Rendering.HighDefinition.FrameSettingsField f, bool v) { mask.mask[(uint)f] = true; hd.renderingPathCustomFrameSettings.SetEnabled(f, v); }
            Set(UnityEngine.Rendering.HighDefinition.FrameSettingsField.Postprocess, false);
            foreach (var name in off)
            {
                if (name == "forward") { mask.mask[(uint)UnityEngine.Rendering.HighDefinition.FrameSettingsField.LitShaderMode] = true; hd.renderingPathCustomFrameSettings.litShaderMode = UnityEngine.Rendering.HighDefinition.LitShaderMode.Forward; }
                else if (Enum.IsDefined(F, name)) Set((UnityEngine.Rendering.HighDefinition.FrameSettingsField)Enum.Parse(F, name), false);
                else Log("no frame setting " + name);
            }
            hd.renderingPathCustomFrameSettingsOverrideMask = mask;
            for (int i = 0; i < 8; i++) yield return null;
            yield return new WaitForEndOfFrame();
            var px = Grab();
            var actual = UnityEngine.Rendering.HighDefinition.HDCamera.GetOrCreate(cam, 0).frameSettings;
            Log($"lighting {label}: cube={px[64 * 128 + 64]} background={px[0]} mode={actual.litShaderMode} deferredTile={actual.IsEnabled(UnityEngine.Rendering.HighDefinition.FrameSettingsField.DeferredTile)}");
        }
        var asset = (UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset)UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
        Log($"asset supportedLitShaderMode={asset.currentPlatformRenderPipelineSettings.supportedLitShaderMode}");
        Log("stop");
    }

    // Diagnostic only: the game's own camera with HDRP features switched off one after another (cumulative),
    // saving the presented frame after each step.
    // diagnostic: switch one HDRP frame setting or game system off at a time and measure frame time (GPU cost attribution)
    bool qseqStarted;
    // CS2_DRIVER_QSEQ="High,Medium" (+ CS2_DRIVER_QSEQ_MFX=<DlssQuality int>, default 4 = MFX4): for each preset, set it IN MEMORY
    // (SetLevel apply:false + Apply, never saved), settle 8 s, log "QSTEP <preset> avg/p95" over 20 s. Diagnostic only.
    IEnumerator QualitySeq(string seq)
    {
        var gs = Game.Settings.SharedSettings.instance.graphics;
        int mfx = int.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_QSEQ_MFX"), out var m) ? m : 4;
        float hold = float.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_QSEQ_HOLD"), out var h) ? h : 20f;
        foreach (var name in seq.Split(','))
        {
            if (Enum.TryParse<Game.Settings.QualitySetting.Level>(name.Trim(), out var lvl) && lvl < Game.Settings.QualitySetting.Level.Custom)
            {
                gs.SetLevel(lvl, false);
                foreach (var q in gs.EnumerateQualitySettings()) q.Apply();
            }
            gs.dlssQuality = (Game.Settings.GraphicsSettings.DlssQuality)mfx; gs.Apply();
            Log($"QSTEP set {name} mfx={gs.dlssQuality} active={gs.isDlssActive} res={Screen.width}x{Screen.height}");
            yield return new WaitForSecondsRealtime(8f);
            var dts = new System.Collections.Generic.List<float>(); float t0 = Time.realtimeSinceStartup;
            string[] recNames = { "CPU Main Thread Frame Time", "CPU Render Thread Frame Time", "GPU Frame Time", "Main Thread", "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForGfxCommandsFromMainThread", "Gfx.PresentFrame", "WaitForTargetFPS", "PlayerLoop" };
            var recs = new System.Collections.Generic.List<(string, Unity.Profiling.ProfilerRecorder)>();
            foreach (var rn in recNames) { var r = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Internal, rn, 600); if (!r.Valid) { r.Dispose(); r = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Render, rn, 600); } recs.Add((rn, r)); }
            var ftm = new FrameTiming[1]; double fMain = 0, fRender = 0, fGpu = 0; int fN = 0;
            while (Time.realtimeSinceStartup - t0 < hold)
            {
                yield return null; dts.Add(Time.unscaledDeltaTime * 1000f);
                FrameTimingManager.CaptureFrameTimings();
                if (FrameTimingManager.GetLatestTimings(1, ftm) > 0) { fMain += ftm[0].cpuMainThreadFrameTime; fRender += ftm[0].cpuRenderThreadFrameTime; fGpu += ftm[0].gpuFrameTime; fN++; }
            }
            var rs = new System.Text.StringBuilder();
            foreach (var (rn, r) in recs)
            {
                if (r.Valid && r.Count > 0) { double a = 0; int c = r.Count; for (int i = 0; i < c; i++) a += r.GetSample(i).Value; rs.Append($" [{rn}]={a / c / 1e6:F1}ms"); }
                else rs.Append($" [{rn}]=n/a");
                r.Dispose();
            }
            Log($"QSTEP {name} timers{rs} ftm(n={fN}) main={(fN > 0 ? fMain / fN : -1):F1} render={(fN > 0 ? fRender / fN : -1):F1} gpu={(fN > 0 ? fGpu / fN : -1):F1}");
            dts.Sort(); float sum = 0f; foreach (var x in dts) sum += x;
            Log($"QSTEP {name} frames={dts.Count} avg_ms={sum / dts.Count:F1} p95_ms={dts[(int)(dts.Count * 0.95f)]:F1} fps={1000f * dts.Count / sum:F1} focused={Application.isFocused}");
        }
        Log("QSTEP done");
    }

    IEnumerator FeatureScan()
    {
        var cam = Camera.main;
        var hd = cam.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>();
        string[] fields = { "ShadowMaps", "ContactShadows", "ScreenSpaceShadows", "SSAO", "SSR", "SSGI", "Volumetrics", "VolumetricClouds", "AtmosphericScattering",
            "MotionVectors", "ObjectMotionVectors", "Postprocess", "TransparentObjects", "Decals", "DecalLayers", "Refraction", "Distortion", "LowResTransparent",
            "ExposureControl", "Bloom", "MotionBlur", "DepthOfField", "Antialiasing", "SubsurfaceScattering", "Transmission", "LightLayers", "ReflectionProbe",
            "PlanarProbe", "SkyReflection", "DeferredTile", "ComputeLightEvaluation", "ComputeLightVariants", "ComputeMaterialVariants", "CustomPass",
            "Water", "TransparentPrepass", "TransparentPostpass", "ClearGBuffers", "ProbeVolume", "LensFlareDataDriven", "ScreenCoordOverride", "HighQualityLineRendering",
            "VirtualTexturing", "FullScreenDebug", "Tonemapping", "ChromaticAberration", "Vignette", "ColorGrading", "FilmGrain", "Dithering", "LensDistortion", "ColorAdjustments" };
        string[] systems = { "Game.Simulation.WaterSystem", "Game.Rendering.WaterRenderSystem", "Game.Effects.VFXSystem", "Game.Rendering.ClimateRenderSystem",
            "Game.Rendering.OverlayRenderSystem", "Game.Rendering.AreaBatchSystem", "Game.Rendering.ProceduralSkeletonSystem", "Game.Rendering.LightCullingSystem" };
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_FIELDS") is string ff && ff.Length > 0) fields = ff.Split(',');
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SYSTEMS") is string fsy && fsy.Length > 0) systems = fsy.Split(',');
        var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
        float Measure(int frames)
        {
            return 0f;
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_PRESET") is string fp && Enum.TryParse<Game.Settings.QualitySetting.Level>(fp, out var flvl))
        {
            var gp = Game.Settings.SharedSettings.instance.graphics; gp.SetLevel(flvl, false);   // in memory only, never saved
            foreach (var q in gp.EnumerateQualitySettings()) q.Apply();
            gp.Apply();
            Log("FSCAN preset " + flvl + $" asyncCompute={SystemInfo.supportsAsyncCompute} gfxJobs={SystemInfo.renderingThreadingMode} api={SystemInfo.graphicsDeviceType}");
            yield return new WaitForSecondsRealtime(5f);
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_MFX_BASE") is string mb && mb.Length > 0)
        {
            var g0 = Game.Settings.SharedSettings.instance.graphics; g0.dlssQuality = (Game.Settings.GraphicsSettings.DlssQuality)int.Parse(mb); g0.Apply();
            Log("FSCAN base upscaler " + g0.dlssQuality + " active=" + g0.isDlssActive);
            yield return new WaitForSeconds(3f);
        }
        if (float.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_BASERES"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var br) && br > 0.2f && br < 1f)
        {
            Screen.SetResolution((int)(Screen.width * br), (int)(Screen.height * br), Screen.fullScreenMode);
            yield return new WaitForSecondsRealtime(3f);
            Log($"FSCAN base resolution {Screen.width}x{Screen.height}");
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_GPUREC") == "1")
        {
            // per-pass GPU time from Unity's profiling recorders (HDRP ProfilingSampler names)
            var recs = new System.Collections.Generic.List<(string, UnityEngine.Profiling.Recorder)>();
            var idType = typeof(UnityEngine.Rendering.HighDefinition.HDRenderPipeline).Assembly.GetType("UnityEngine.Rendering.HighDefinition.HDProfileId");
            var names = new System.Collections.Generic.HashSet<string>(Enum.GetNames(idType));
            foreach (var n in new[] { "Directional Light Shadows rendering", "Punctual Lights Shadows rendering", "Cached Directional Lights Shadows rendering",
                "Blit Directional Mixed Cached Shadows", "TerrainSurfaceRenderingShadows", "RenderShadowMaps", "Inl_ExecuteRenderGraph" }) names.Add(n);
            foreach (var n in names) { var r = UnityEngine.Profiling.Recorder.Get(n); if (r.isValid) { r.enabled = true; recs.Add((n, r)); } }
            Log($"GPUREC supported={SystemInfo.supportsGpuRecorder} recorders={recs.Count}");
            for (int k = 0; k < 3; k++)
            {
                yield return new WaitForSeconds(2f);
                var rows = new System.Collections.Generic.List<(double, string, int)>();
                foreach (var (n, r) in recs) if (r.gpuElapsedNanoseconds > 0) rows.Add((r.gpuElapsedNanoseconds / 1e6, n, r.gpuSampleBlockCount));
                rows.Sort((a, b) => b.Item1.CompareTo(a.Item1));
                Log("GPUREC sample " + k + ": " + string.Join(" | ", rows.Take(45).Select(x => $"{x.Item2}={x.Item1:F2}ms/{x.Item3}")));
            }
        }
        if (float.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_ZOOM"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fz) && fz > 0)
        {
            var gpc = world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController;
            Log($"FSCAN camera pivot={gpc.pivot} zoom {gpc.zoom} -> {fz}");
            gpc.zoom = fz;
            yield return new WaitForSecondsRealtime(4f);
        }
        var items = new System.Collections.Generic.List<(string, Action, Action)>();
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_TREES") == "1")
        {
            var em = world.EntityManager;
            var tq = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Objects.Tree>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Transform>());
            var cells = new System.Collections.Generic.Dictionary<(int, int), (int n, Vector3 sum)>();
            using (var arr = tq.ToComponentDataArray<Game.Objects.Transform>(Unity.Collections.Allocator.TempJob))
                for (int i = 0; i < arr.Length; i++)
                {
                    var q = arr[i].m_Position; var k = ((int)Math.Floor(q.x / 200f), (int)Math.Floor(q.z / 200f));
                    cells.TryGetValue(k, out var v); cells[k] = (v.n + 1, v.sum + new Vector3(q.x, q.y, q.z));
                }
            try
            {
                var pq = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.TreeData>(), Unity.Entities.ComponentType.ReadOnly<Game.Prefabs.SubMesh>());
                using var tps = pq.ToEntityArray(Unity.Collections.Allocator.Temp);
                int shown = 0;
                foreach (var tp in tps)
                {
                    var subs = em.GetBuffer<Game.Prefabs.SubMesh>(tp, true);
                    for (int k = 0; k < subs.Length && shown < 40; k++, shown++)
                    {
                        var me = subs[k].m_SubMesh; var md = em.GetComponentData<Game.Prefabs.MeshData>(me);
                        string lods = "";
                        if (em.HasBuffer<Game.Prefabs.LodMesh>(me))
                            foreach (var lm in em.GetBuffer<Game.Prefabs.LodMesh>(me, true)) { var l2 = em.GetComponentData<Game.Prefabs.MeshData>(lm.m_LodMesh); lods += $" [{l2.m_IndexCount / 3}t min{l2.m_MinLod} sh{l2.m_ShadowLod} st={l2.m_State}]"; }
                        Log($"TREEMESH prefab={tp.Index} sub={k} tris={md.m_IndexCount / 3} minLod={md.m_MinLod} shadowLod={md.m_ShadowLod} lodBias={md.m_LodBias} shBias={md.m_ShadowBias} size={md.m_Bounds.max - md.m_Bounds.min} state={md.m_State} lods:{lods}");
                    }
                }
            }
            catch (Exception e) { Log("TREEMESH ERR " + e.Message); }
            var best = cells.Values.OrderByDescending(v => v.n).FirstOrDefault();
            Log($"FSCAN trees: {tq.CalculateEntityCount()} total, densest 200 m cell {best.n} at {(best.n > 0 ? best.sum / best.n : default)}");
            if (best.n > 0)
            {
                world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController.pivot = best.sum / best.n;
                yield return new WaitForSecondsRealtime(6f);
            }
            bool two = Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_2X2") == "1";
            Game.Settings.ShadowsQualitySettings sq2 = Game.Settings.SharedSettings.instance.graphics.GetQualitySetting<Game.Settings.ShadowsQualitySettings>();
            Action shOff = () => { sq2.enabled = false; sq2.Apply(); }, shOn = () => { sq2.enabled = true; sq2.Apply(); };
            if (two)
            {
                items.Add(("warm", () => { }, () => { }));
                items.Add(("b1", () => { }, () => { }));
                items.Add(("shadows-off", shOff, shOn));
                items.Add(("b2", () => { }, () => { }));
            }
            items.Add(("trees-hidden",
                () => { em.AddComponent<Game.Tools.Hidden>(tq); em.AddComponent<Game.Common.BatchesUpdated>(tq); },
                () => { em.RemoveComponent<Game.Tools.Hidden>(tq); em.AddComponent<Game.Common.BatchesUpdated>(tq); }));
            if (two)
            {
                items.Add(("b3", () => { }, () => { }));
                items.Add(("trees+shadows-off",
                    () => { em.AddComponent<Game.Tools.Hidden>(tq); em.AddComponent<Game.Common.BatchesUpdated>(tq); shOff(); },
                    () => { em.RemoveComponent<Game.Tools.Hidden>(tq); em.AddComponent<Game.Common.BatchesUpdated>(tq); shOn(); }));
            }
        }
        items.Add(("baseline", () => { }, () => { }));
        bool onlyExtra = Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_ONLY") == "1";
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_RES") == "1")
        {
            int w0 = Screen.width, h0 = Screen.height;
            var fm0 = Screen.fullScreenMode;
            items.Add(("res:0.75", () => Screen.SetResolution(w0 * 3 / 4, h0 * 3 / 4, fm0), () => Screen.SetResolution(w0, h0, fm0)));
            items.Add(("res:0.5", () => Screen.SetResolution(w0 / 2, h0 / 2, fm0), () => Screen.SetResolution(w0, h0, fm0)));
            items.Add(("baseline-res", () => { }, () => { }));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SHADOW") == "1")
        {
            Game.Settings.ShadowsQualitySettings sq = null;
            foreach (var q in Game.Settings.SharedSettings.instance.graphics.EnumerateQualitySettings()) if (q is Game.Settings.ShadowsQualitySettings x) sq = x;
            var csField = typeof(Game.Settings.ShadowsQualitySettings).GetField("m_CascadeShadows", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var cs = csField?.GetValue(null) as UnityEngine.Rendering.HighDefinition.HDShadowSettings;
            Log($"SHSCAN sq={(sq != null)} res={sq?.directionalShadowResolution} terrain={sq?.terrainCastShadows} cascades={(cs == null ? -1 : cs.cascadeShadowSplitCount.value)} maxDist={(cs == null ? -1 : cs.maxShadowDistance.value)} overrideCascades={cs?.cascadeShadowSplitCount.overrideState}");
            if (sq != null)
            {
                int r0 = sq.directionalShadowResolution;
                items.Add(("shadow-res2048", () => { sq.directionalShadowResolution = 2048; sq.Apply(); }, () => { sq.directionalShadowResolution = r0; sq.Apply(); }));
                items.Add(("shadow-res1024", () => { sq.directionalShadowResolution = 1024; sq.Apply(); }, () => { sq.directionalShadowResolution = r0; sq.Apply(); }));
                items.Add(("shadow-noterrain", () => { sq.terrainCastShadows = false; sq.Apply(); }, () => { sq.terrainCastShadows = true; sq.Apply(); }));
            }
            if (cs != null)
            {
                int c0 = cs.cascadeShadowSplitCount.value; bool o0 = cs.cascadeShadowSplitCount.overrideState;
                {
                    int c1 = cs.cascadeShadowSplitCount.value; bool o1 = cs.cascadeShadowSplitCount.overrideState; int r1 = sq != null ? sq.directionalShadowResolution : 4096;
                    items.Add(("shadow-combo", () => { if (sq != null) { sq.directionalShadowResolution = 2048; sq.Apply(); } cs.cascadeShadowSplitCount.overrideState = true; cs.cascadeShadowSplitCount.value = 3; },
                        () => { if (sq != null) { sq.directionalShadowResolution = r1; sq.Apply(); } cs.cascadeShadowSplitCount.value = c1; cs.cascadeShadowSplitCount.overrideState = o1; }));
                    items.Add(("shadow-combo-noterrain", () => { if (sq != null) { sq.directionalShadowResolution = 2048; sq.terrainCastShadows = false; sq.Apply(); } cs.cascadeShadowSplitCount.overrideState = true; cs.cascadeShadowSplitCount.value = 3; },
                        () => { if (sq != null) { sq.directionalShadowResolution = r1; sq.terrainCastShadows = true; sq.Apply(); } cs.cascadeShadowSplitCount.value = c1; cs.cascadeShadowSplitCount.overrideState = o1; }));
                }
                foreach (int n in new[] { 3, 2, 1 })
                    items.Add(($"shadow-cascades{n}", () => { cs.cascadeShadowSplitCount.overrideState = true; cs.cascadeShadowSplitCount.value = n; },
                        () => { cs.cascadeShadowSplitCount.value = c0; cs.cascadeShadowSplitCount.overrideState = o0; }));
            }
            UnityEngine.Rendering.HighDefinition.HDAdditionalLightData sun = null;
            foreach (var l in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.HighDefinition.HDAdditionalLightData>())
                if (l.GetComponent<Light>()?.type == LightType.Directional && l.GetComponent<Light>().shadows != LightShadows.None) sun = l;
            Log($"SHSCAN sun={(sun != null ? sun.name : "none")} mode={sun?.shadowUpdateMode}");
            if (sun != null)
            {
                int frame = 0;
                Action<UnityEngine.Rendering.ScriptableRenderContext, System.Collections.Generic.List<Camera>> req = (ctx, cams) =>
                {
                    sun.RequestSubShadowMapRendering(0);
                    sun.RequestSubShadowMapRendering(1 + (frame++ % 3));
                };
                items.Add(("shadow-stagger", () => { sun.shadowUpdateMode = UnityEngine.Rendering.HighDefinition.ShadowUpdateMode.OnDemand; UnityEngine.Rendering.RenderPipelineManager.beginContextRendering += req; },
                    () => { UnityEngine.Rendering.RenderPipelineManager.beginContextRendering -= req; sun.shadowUpdateMode = UnityEngine.Rendering.HighDefinition.ShadowUpdateMode.EveryFrame; }));
                items.Add(("shadow-stagger-near2", () => { sun.shadowUpdateMode = UnityEngine.Rendering.HighDefinition.ShadowUpdateMode.OnDemand;
                        UnityEngine.Rendering.RenderPipelineManager.beginContextRendering += req2; },
                    () => { UnityEngine.Rendering.RenderPipelineManager.beginContextRendering -= req2; sun.shadowUpdateMode = UnityEngine.Rendering.HighDefinition.ShadowUpdateMode.EveryFrame; }));
                void req2(UnityEngine.Rendering.ScriptableRenderContext ctx, System.Collections.Generic.List<Camera> cams)
                {
                    sun.RequestSubShadowMapRendering(0); sun.RequestSubShadowMapRendering(1);
                    sun.RequestSubShadowMapRendering(2 + (frame++ % 2));
                }
            }
            try
            {
                var bf = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var pipe = UnityEngine.Rendering.RenderPipelineManager.currentPipeline;
                var sm = pipe.GetType().GetField("m_ShadowManager", bf).GetValue(pipe);
                var ca = sm.GetType().GetField("m_CascadeAtlas", bf).GetValue(sm);
                System.Reflection.FieldInfo fcs = null;
                for (var t = ca.GetType(); t != null && fcs == null; t = t.BaseType) fcs = t.GetField("m_ClearStencil", bf);
                Log($"SHSCAN cascade atlas clearStencil={fcs?.GetValue(ca)}");
                if (fcs != null)
                    items.Add(("shadow-nostencilclear", () => fcs.SetValue(ca, false), () => fcs.SetValue(ca, true)));
            }
            catch (Exception e) { Log("SHSCAN reflect ERR " + e.Message); }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_SHADOW_DEPTH16") == "1")
            {
                var bf2 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset;
                var fset = typeof(UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset).GetField("m_RenderPipelineSettings", bf2);
                var st = (UnityEngine.Rendering.HighDefinition.RenderPipelineSettings)fset.GetValue(asset);
                Log($"SHSCAN asset dirBits={st.hdShadowInitParams.directionalShadowsDepthBits} filter={st.hdShadowInitParams.shadowFilteringQuality} punctualAtlas={st.hdShadowInitParams.punctualLightShadowAtlas.shadowAtlasResolution}/{st.hdShadowInitParams.punctualLightShadowAtlas.shadowAtlasDepthBits} maxReq={st.hdShadowInitParams.maxShadowRequests}");
                void SetBits(UnityEngine.Rendering.DepthBits b)
                {
                    var s2 = (UnityEngine.Rendering.HighDefinition.RenderPipelineSettings)fset.GetValue(asset);
                    s2.hdShadowInitParams.directionalShadowsDepthBits = b; fset.SetValue(asset, s2);
                    var qa = QualitySettings.renderPipeline; var ga = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline;
                    if (qa != null) { QualitySettings.renderPipeline = null; QualitySettings.renderPipeline = qa; }
                    else { UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = null; UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = ga; }
                    Log("SHSCAN pipeline rebuilt with directional depth bits " + b);
                }
                items.Add(("shadow-depth16", () => SetBits(UnityEngine.Rendering.DepthBits.Depth16), () => SetBits(UnityEngine.Rendering.DepthBits.Depth32)));
                items.Add(("baseline-after-depth", () => { }, () => { }));
            }
            if (sun != null)
            {
                int b0 = sun.blockerSampleCount, f0 = sun.filterSampleCount;
                Log($"SHSCAN pcss blocker={b0} filter={f0} minFilter={sun.minFilterSize} angle={sun.angularDiameter}");
                items.Add(("pcss-12-8", () => { sun.blockerSampleCount = 12; sun.filterSampleCount = 8; }, () => { sun.blockerSampleCount = b0; sun.filterSampleCount = f0; }));
                items.Add(("pcss-6-4", () => { sun.blockerSampleCount = 6; sun.filterSampleCount = 4; }, () => { sun.blockerSampleCount = b0; sun.filterSampleCount = f0; }));
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_SHADOW_FILTER") == "1")
            {
                var bf3 = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                var asset3 = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset;
                var fset3 = typeof(UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset).GetField("m_RenderPipelineSettings", bf3);
                void SetFilter(UnityEngine.Rendering.HighDefinition.HDShadowFilteringQuality q)
                {
                    var s3 = (UnityEngine.Rendering.HighDefinition.RenderPipelineSettings)fset3.GetValue(asset3);
                    s3.hdShadowInitParams.shadowFilteringQuality = q; fset3.SetValue(asset3, s3);
                    var qa = QualitySettings.renderPipeline; var ga = UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline;
                    if (qa != null) { QualitySettings.renderPipeline = null; QualitySettings.renderPipeline = qa; }
                    else { UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = null; UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = ga; }
                    Log("SHSCAN pipeline rebuilt with filter " + q + " current=" + (UnityEngine.Rendering.RenderPipelineManager.currentPipeline != null));
                }
                items.Add(("filter-medium", () => SetFilter(UnityEngine.Rendering.HighDefinition.HDShadowFilteringQuality.Medium), () => SetFilter(UnityEngine.Rendering.HighDefinition.HDShadowFilteringQuality.High)));
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_SHADOW_ONLY_STAGGER") == "1") { items.Clear(); items.Add(("baseline", () => { }, () => { })); }
            if (sun != null && Environment.GetEnvironmentVariable("CS2_DRIVER_SHADOW_STAGGER_STAY") == "1")
            {
                int fr2 = 0;
                Action<UnityEngine.Rendering.ScriptableRenderContext, System.Collections.Generic.List<Camera>> rq = (c, l) => { sun.RequestSubShadowMapRendering(0); sun.RequestSubShadowMapRendering(1 + (fr2++ % 3)); };
                items.Add(("stagger-stay", () => { sun.shadowUpdateMode = UnityEngine.Rendering.HighDefinition.ShadowUpdateMode.OnDemand; UnityEngine.Rendering.RenderPipelineManager.beginContextRendering += rq; }, () => { }));
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_SHADOW_ONLY_STAGGER") != "1")
            items.Add(("shadow-off", () => { sq.enabled = false; sq.Apply(); }, () => { sq.enabled = true; sq.Apply(); }));
            items.Add(("baseline-shadow", () => { }, () => { }));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_MFX") == "1")
        {
            var gs = Game.Settings.SharedSettings.instance.graphics;
            try
            {
                var asset = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline as UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset;
                var drs = asset.currentPlatformRenderPipelineSettings.dynamicResolutionSettings;
                Log($"MFX diag: DLSSDetected={UnityEngine.Rendering.HighDefinition.HDDynamicResolutionPlatformCapabilities.DLSSDetected} assetDRS={drs.enabled} upscalers={(drs.advancedUpscalersByPriority == null ? "null" : string.Join(",", drs.advancedUpscalersByPriority))} camAllowDynRes={cam.allowDynamicResolution} hdAllowDLSS={hd.allowDeepLearningSuperSampling} dlssSetting={gs.dlssQuality} active={gs.isDlssActive}");
            }
            catch (Exception e) { Log("MFX diag ERR " + e); }
            void Q(Game.Settings.GraphicsSettings.DlssQuality q) { gs.dlssQuality = q; gs.Apply(); Log($"MFX set {q} active={gs.isDlssActive} canRender={hd.GetType().GetField("cameraCanRenderDLSS", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(hd)}"); }
            var off = Game.Settings.GraphicsSettings.DlssQuality.Off;
            items.Add(("mfx:MaximumQuality(MFX2)", () => Q(Game.Settings.GraphicsSettings.DlssQuality.MaximumQuality), () => Q(off)));
            items.Add(("mfx:Balanced(MFX3)", () => Q(Game.Settings.GraphicsSettings.DlssQuality.Balanced), () => Q(off)));
            items.Add(("mfx:MaximumPerformance(MFX4)", () => Q(Game.Settings.GraphicsSettings.DlssQuality.MaximumPerformance), () => Q(off)));
            items.Add(("mfx:UltraPerformance(MFX8)", () => Q(Game.Settings.GraphicsSettings.DlssQuality.UltraPerformance), () => Q(off)));
            items.Add(("baseline-mfx", () => { }, () => { }));
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_MFX_STAY") is string stay && stay.Length > 0)
                items.Add(("mfx-stay", () => Q((Game.Settings.GraphicsSettings.DlssQuality)int.Parse(stay)), () => { }));
            fields = new string[0]; systems = new string[0];
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_LAYERS") == "1")
        {
            int mask0 = cam.cullingMask;
            for (int b = 0; b < 32; b++)
            {
                if ((mask0 & (1 << b)) == 0) continue;
                int bit = b; string ln = LayerMask.LayerToName(bit);
                items.Add(("layer:" + bit + ":" + ln, () => cam.cullingMask = mask0 & ~(1 << bit), () => cam.cullingMask = mask0));
            }
            items.Add(("baseline-layers", () => { }, () => { }));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_TERRAIN") == "1")
        {
            var tr = typeof(Game.Settings.TerrainQualitySettings).GetField("m_TerrainRenderingComponent", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(null) as UnityEngine.Rendering.HighDefinition.TerrainRendering;
            if (tr == null) Log("FSCAN no TerrainRendering component");
            else
            {
                bool en0 = tr.enable.value, eo = tr.enable.overrideState, to = tr.finalTessellation.overrideState, po = tr.targetPatchSize.overrideState;
                int t0 = tr.finalTessellation.value; float p0 = tr.targetPatchSize.value;
                Log($"FSCAN terrain base enable={en0}/{eo} tess={t0}/{to} patch={p0}/{po}");
                void Set(int t, float pp) { tr.finalTessellation.overrideState = true; tr.finalTessellation.value = t; tr.targetPatchSize.overrideState = true; tr.targetPatchSize.value = pp; }
                Action back = () => { tr.enable.value = en0; tr.enable.overrideState = eo; tr.finalTessellation.value = t0; tr.finalTessellation.overrideState = to; tr.targetPatchSize.value = p0; tr.targetPatchSize.overrideState = po; };
                items.Add(("terrain:off", () => { tr.enable.overrideState = true; tr.enable.value = false; }, back));
                items.Add(("baseline-t", () => { }, () => { }));
                items.Add(("terrain:tess3", () => Set(3, p0), back));
                items.Add(("terrain:tess2", () => Set(2, p0), back));
                items.Add(("terrain:patch16", () => Set(t0, 16), back));
                items.Add(("terrain:patch24", () => Set(t0, 24), back));
                items.Add(("terrain:patch32", () => Set(t0, 32), back));
                items.Add(("terrain:t3p24", () => Set(3, 24), back));
                items.Add(("baseline-terrain", () => { }, () => { }));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_MACOPT") is string mo && mo.Length > 0)
        {
            // name=offValue: flips a Cs2Mac.MacGraphicsSettings property for one step (A/B inside the run)
            var mt = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("Cs2Mac.MacGraphicsSettings")).FirstOrDefault(t => t != null);
            var inst = mt?.GetField("Instance")?.GetValue(null);
            foreach (var spec in mo.Split(','))
            {
                var kv = spec.Split('='); var pi = mt?.GetProperty(kv[0]);
                if (inst == null || pi == null) { Log("FSCAN no mac option " + kv[0]); continue; }
                var v0 = pi.GetValue(inst); var v1 = pi.PropertyType.IsEnum ? Enum.Parse(pi.PropertyType, kv[1]) : Convert.ChangeType(kv[1], pi.PropertyType);
                items.Add(("mac:" + spec, () => pi.SetValue(inst, v1), () => pi.SetValue(inst, v0)));
                items.Add(("baseline-mac", () => { }, () => { }));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_STACK") is string stk && stk.Length > 0)
        {
            // all listed frame settings off at once (one step), then the same with half output resolution
            var fl = new System.Collections.Generic.List<UnityEngine.Rendering.HighDefinition.FrameSettingsField>();
            foreach (var n in stk.Split(',')) if (Enum.TryParse<UnityEngine.Rendering.HighDefinition.FrameSettingsField>(n, out var f)) fl.Add(f); else Log("FSCAN no field " + n);
            Action on = () => { hd.customRenderingSettings = true; var mask = hd.renderingPathCustomFrameSettingsOverrideMask;
                foreach (var f in fl) { mask.mask[(uint)f] = true; hd.renderingPathCustomFrameSettings.SetEnabled(f, false); } hd.renderingPathCustomFrameSettingsOverrideMask = mask; };
            Action offA = () => { var mask = hd.renderingPathCustomFrameSettingsOverrideMask; foreach (var f in fl) mask.mask[(uint)f] = false; hd.renderingPathCustomFrameSettingsOverrideMask = mask; };
            int sw = Screen.width, sh = Screen.height; var sm = Screen.fullScreenMode;
            items.Add(("stack", on, offA));
            items.Add(("res:0.5", () => Screen.SetResolution(sw / 2, sh / 2, sm), () => Screen.SetResolution(sw, sh, sm)));
            items.Add(("stack+res:0.5", () => { on(); Screen.SetResolution(sw / 2, sh / 2, sm); }, () => { offA(); Screen.SetResolution(sw, sh, sm); }));
            items.Add(("stack+res:0.5+noopaque", () => { on(); var mask = hd.renderingPathCustomFrameSettingsOverrideMask; mask.mask[(uint)UnityEngine.Rendering.HighDefinition.FrameSettingsField.OpaqueObjects] = true; hd.renderingPathCustomFrameSettingsOverrideMask = mask; hd.renderingPathCustomFrameSettings.SetEnabled(UnityEngine.Rendering.HighDefinition.FrameSettingsField.OpaqueObjects, false); Screen.SetResolution(sw / 2, sh / 2, sm); },
                () => { offA(); var mask = hd.renderingPathCustomFrameSettingsOverrideMask; mask.mask[(uint)UnityEngine.Rendering.HighDefinition.FrameSettingsField.OpaqueObjects] = false; hd.renderingPathCustomFrameSettingsOverrideMask = mask; Screen.SetResolution(sw, sh, sm); }));
            items.Add(("baseline-stack", () => { }, () => { }));
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_LOD") is string lods && lods.Length > 0)
            {
                var rsys = world.GetExistingSystemManaged<Game.Rendering.RenderingSystem>();
                float lod0 = rsys.levelOfDetail; bool cf0 = rsys.lodCrossFade;
                Log($"FSCAN lod base={lod0} crossfade={cf0}");
                Action lodBack = () => { rsys.levelOfDetail = lod0; rsys.lodCrossFade = cf0; };
                items.Add(("nofade", () => rsys.lodCrossFade = false, lodBack));
                foreach (var ls in lods.Split(','))
                {
                    float lv = float.Parse(ls, System.Globalization.CultureInfo.InvariantCulture);
                    items.Add(("lod:" + ls + "+nofade", () => { rsys.levelOfDetail = lv; rsys.lodCrossFade = false; }, lodBack));
                    items.Add(("stack+res:0.5+lod:" + ls, () => { on(); Screen.SetResolution(sw / 2, sh / 2, sm); rsys.levelOfDetail = lv; rsys.lodCrossFade = false; }, () => { offA(); Screen.SetResolution(sw, sh, sm); lodBack(); }));
                }
                items.Add(("baseline-lod", () => { }, () => { }));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_MIPBIAS") is string mbs && mbs.Length > 0)
        {
            float mb0 = hd.materialMipBias;
            Log($"FSCAN materialMipBias base={mb0}");
            foreach (var v in mbs.Split(','))
            {
                float fv = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                items.Add(("mipbias:" + v, () => hd.materialMipBias = fv, () => hd.materialMipBias = mb0));
            }
            items.Add(("baseline-mip", () => { }, () => { }));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_QLEVEL") is string ql && ql.Length > 0)
        {
            // each of the game's quality sub-settings set to the given level for one step (in memory, never saved)
            var lv = (Game.Settings.QualitySetting.Level)Enum.Parse(typeof(Game.Settings.QualitySetting.Level), ql);
            foreach (var q in Game.Settings.SharedSettings.instance.graphics.EnumerateQualitySettings())
            {
                var qq = q; var cur = qq.GetLevel();
                if (cur == lv) continue;
                items.Add(($"q:{qq.GetType().Name.Replace("QualitySettings", "")}={ql}", () => { qq.SetLevel(lv, false); qq.Apply(); }, () => { qq.SetLevel(cur, false); qq.Apply(); }));
            }
            items.Add(("baseline-q", () => { }, () => { }));
        }
        if (onlyExtra) { fields = new string[0]; systems = new string[0]; }
        foreach (var name in fields)
        {
            if (!Enum.TryParse<UnityEngine.Rendering.HighDefinition.FrameSettingsField>(name, out var f)) { Log("FSCAN no field " + name); continue; }
            items.Add(("fs:" + name, () => {
                hd.customRenderingSettings = true; var mask = hd.renderingPathCustomFrameSettingsOverrideMask; mask.mask[(uint)f] = true;
                hd.renderingPathCustomFrameSettingsOverrideMask = mask; hd.renderingPathCustomFrameSettings.SetEnabled(f, false); },
              () => { var mask = hd.renderingPathCustomFrameSettingsOverrideMask; mask.mask[(uint)f] = false; hd.renderingPathCustomFrameSettingsOverrideMask = mask; }));
        }
        foreach (var tn in systems)
        {
            var ty = typeof(Game.SceneFlow.GameManager).Assembly.GetType(tn);
            var sys = ty == null ? null : world.GetExistingSystemManaged(ty);
            if (sys == null) { Log("FSCAN no system " + tn); continue; }
            items.Add(("sys:" + tn, () => sys.Enabled = false, () => sys.Enabled = true));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SHADOWBIAS") is string sbs && sbs.Length > 0)
        {
            var rs2 = world.GetExistingSystemManaged<Game.Rendering.RenderingSystem>();
            int b0 = rs2.shadowBias;
            Log($"FSCAN shadowBias base={b0} levelOfDetail={rs2.levelOfDetail}");
            foreach (var v in sbs.Split(','))
            {
                int iv = int.Parse(v);
                items.Add(("shadowbias:" + v, () => { rs2.shadowBias = iv; RefreshTrees(world); }, () => { rs2.shadowBias = b0; RefreshTrees(world); }));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_FG") == "1")
        {
            Action full = () => { CS2FG_SetEnabled(1); CS2FG_SetGenScale(1f); };
            items.Add(("fg-warm", full, full));
            items.Add(("fg-off", () => CS2FG_SetEnabled(0), full));
            items.Add(("fg-full", full, full));
            items.Add(("fg-075", () => CS2FG_SetGenScale(0.75f), full));
            items.Add(("fg-050", () => CS2FG_SetGenScale(0.5f), full));
            items.Add(("fg-off2", () => CS2FG_SetEnabled(0), full));
            items.Add(("fg-full2", full, full));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SHCULL") is string scl && scl.Length > 0)
        {
            var sqc = Game.Settings.SharedSettings.instance.graphics.GetQualitySetting<Game.Settings.ShadowsQualitySettings>();
            float h0 = sqc.shadowCullingThresholdHeight, v0 = sqc.shadowCullingThresholdVolume;
            Log($"FSCAN shadow culling base height={h0} volume={v0} res={sqc.directionalShadowResolution}");
            foreach (var v in scl.Split(','))
            {
                float fv = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                items.Add(("shcull:" + v, () => { sqc.shadowCullingThresholdHeight = fv; sqc.shadowCullingThresholdVolume = fv; }, () => { sqc.shadowCullingThresholdHeight = h0; sqc.shadowCullingThresholdVolume = v0; }));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_LODF") is string lfs && lfs.Length > 0)
        {
            var rs3 = world.GetExistingSystemManaged<Game.Rendering.RenderingSystem>();
            float lf0 = rs3.levelOfDetail;
            Log($"FSCAN levelOfDetail base={lf0} crossfade={rs3.lodCrossFade}");
            foreach (var v in lfs.Split(','))
            {
                float fv = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                items.Add(("lodf:" + v, () => rs3.levelOfDetail = fv, () => rs3.levelOfDetail = lf0));
            }
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_ZOOMS") is string zs && zs.Length > 0)
        {
            var gpz = world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController;
            float z0 = gpz.zoom;
            foreach (var v in zs.Split(','))
            {
                float zv = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                items.Add(("zoom:" + v, () => gpz.zoom = zv, () => gpz.zoom = z0));
            }
        }
        // tool:zone (zoning grid along roads, first residential zone), tool:tiles (map tile purchase grid)
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_TOOLS") == "1")
        {
            var ts = world.GetExistingSystemManaged<Game.Tools.ToolSystem>();
            var ps = world.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
            var all = typeof(Game.Prefabs.PrefabSystem).GetField("m_Prefabs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(ps) as System.Collections.Generic.List<Game.Prefabs.PrefabBase>;
            var zone = all?.OfType<Game.Prefabs.ZonePrefab>().OrderBy(z => z.name.Contains("Residential") ? 0 : 1).FirstOrDefault();
            Log("FSCAN tool zone prefab: " + (zone?.name ?? "none"));
            if (zone != null) items.Add(("tool:zone", () => ts.ActivatePrefabTool(zone), () => ts.ActivatePrefabTool(null)));
            if (zone != null && Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_ZONEALL") == "1") ts.ActivatePrefabTool(zone);
            var mt = world.GetExistingSystemManaged<Game.Simulation.MapTilePurchaseSystem>();
            if (mt != null) items.Add(("tool:tiles", () => mt.selecting = true, () => mt.selecting = false));
            // tool:place: building placement preview of a prefab not yet in the city (placeholder-mesh check, asset panel icons)
            var pn = Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_PLACE") ?? "Hospital01";
            var bp = all?.FirstOrDefault(x => x != null && x.name == pn);
            Log("FSCAN tool place prefab: " + (bp?.name ?? "none (" + pn + ")"));
            if (bp != null) items.Add(("tool:place", () => ts.ActivatePrefabTool(bp), () => ts.ActivatePrefabTool(null)));
        }
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_DRS") is string drsl && drsl.Length > 0)
        {
            var hf = Type.GetType("Cs2Mac.PerfHooks, Cs2Mac")?.GetField("s_DrsOverride");
            foreach (var v in drsl.Split(','))
            {
                float dv = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                items.Add(("drs:" + v, () => hf?.SetValue(null, dv), () => hf?.SetValue(null, -1f)));
            }
        }
        // view:pitch/yaw[/zoom] steps (camera angle sweep, e.g. over water); pitch 0 = horizon, 90 = straight down
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_VIEWS") is string vws && vws.Length > 0)
        {
            var gpv = world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController;
            var r0 = gpv.rotation; float zz0 = gpv.zoom;
            foreach (var v in vws.Split(','))
            {
                var p = v.Split('/').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                items.Add(("view:" + v.Replace('/', '_'), () => { gpv.rotation = new Vector3(p[0], p[1], 0f); if (p.Length > 2) gpv.zoom = p[2]; },
                           () => { gpv.rotation = r0; gpv.zoom = zz0; }));
            }
        }
        // water:foam / water:waves / water:glare / water:all: HDRP WaterSurface look A/B (CS2_DRIVER_FSCAN_WATER=1)
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_WATER") == "1")
        {
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_WATERVIEW") is string wv && wv.Length > 0)
            {
                var g = world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController;
                var q = wv.Split('/').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                g.rotation = new Vector3(q[0], q[1], 0f); if (q.Length > 2) g.zoom = q[2];
            }
            var ws = UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.HighDefinition.WaterSurface>(true);
            foreach (var w in ws) Log($"WATERVALS {w.name} wind={w.largeWindSpeed} chaos={w.largeChaos} ripples={w.ripples}/{w.ripplesWindSpeed} foam={w.foam}/{w.simulationFoamAmount} foamTex={(w.foamTexture ? w.foamTexture.name : "none")} smooth={w.startSmoothness}/{w.endSmoothness} fade={w.smoothnessFadeStart}/{w.smoothnessFadeDistance} caustics={w.caustics} tip={w.directLightTipScattering} body={w.directLightBodyScattering} rep={w.repetitionSize}");
            var saved = ws.Select(w => (w.largeWindSpeed, w.largeChaos, w.ripplesWindSpeed, w.foam, w.simulationFoamAmount, w.startSmoothness, w.endSmoothness, w.smoothnessFadeStart, w.smoothnessFadeDistance)).ToArray();
            System.Action restore = () => { for (int i = 0; i < ws.Length; i++) { var w = ws[i]; var v = saved[i]; w.largeWindSpeed = v.Item1; w.largeChaos = v.Item2; w.ripplesWindSpeed = v.Item3; w.foam = v.Item4; w.simulationFoamAmount = v.Item5; w.startSmoothness = v.Item6; w.endSmoothness = v.Item7; w.smoothnessFadeStart = v.Item8; w.smoothnessFadeDistance = v.Item9; } };
            System.Action foam = () => { foreach (var w in ws) { w.foam = true; w.simulationFoamAmount = Mathf.Max(w.simulationFoamAmount, 0.7f); } };
            System.Action waves = () => { foreach (var w in ws) { w.largeWindSpeed *= 1.6f; w.largeChaos = Mathf.Max(w.largeChaos, 0.9f); w.ripplesWindSpeed *= 1.5f; } };
            System.Action glare = () => { foreach (var w in ws) { w.startSmoothness = Mathf.Max(w.startSmoothness, 0.97f); w.endSmoothness = Mathf.Max(w.endSmoothness, 0.93f); w.smoothnessFadeDistance *= 2f; } };
            items.Add(("water:foam", foam, restore));
            items.Add(("water:waves", waves, restore));
            items.Add(("water:glare", glare, restore));
            items.Add(("water:all", () => { foam(); waves(); glare(); }, restore));
        }
        items.Add(("baseline-end", () => { }, () => { }));
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_STEPS") is string only && only.Length > 0)
        { var keep = new System.Collections.Generic.HashSet<string>(only.Split('|')); items = items.Where(x => keep.Contains(x.Item1)).ToList(); }
        foreach (var (label, off, on) in items)
        {
            try { off(); } catch (Exception e) { Log("FSCAN off ERR " + label + " " + e.Message); }
            for (int i = 0; i < 25; i++) yield return null;
            // the window can be moved back to the built-in screen after loading (fullscreen, activation): put it back on the
            // requested screen before each step and log where it is, so a step that ran on the wrong screen is visible
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_DISPLAY") is string dws && dws.Length > 0)
            {
                var cur = Screen.mainWindowDisplayInfo;
                bool onIt = dws == "0" || dws == "1" ? false : (cur.name ?? "").IndexOf(dws, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!onIt) { yield return MoveToDisplay(dws); for (int i = 0; i < 60; i++) yield return null; }
                Log($"FSCAN window on {Screen.mainWindowDisplayInfo.name} ({Screen.mainWindowDisplayInfo.width}x{Screen.mainWindowDisplayInfo.height} @{Screen.mainWindowDisplayInfo.refreshRate.value:F0} Hz), screen {Screen.width}x{Screen.height}");
            }
            float sum = 0f; int n = 0; float t0 = Time.realtimeSinceStartup;
            float holdS = float.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_HOLD"), out var hs) ? hs : 4f;
            string[] wn = { "Gfx.WaitForPresentOnGfxThread", "Gfx.WaitForGfxCommandsFromMainThread", "Gfx.WaitForRenderThread", "Gfx.PresentFrame", "PlayerLoop", "Main Thread" };
            var wr = new System.Collections.Generic.List<(string, Unity.Profiling.ProfilerRecorder)>();
            foreach (var rn in wn) { var r = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Render, rn, 1000); if (!r.Valid) { r.Dispose(); r = Unity.Profiling.ProfilerRecorder.StartNew(Unity.Profiling.ProfilerCategory.Internal, rn, 1000); } wr.Add((rn, r)); }
            Log("FSCAN begin " + label);
            float panSpeed = float.TryParse(Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_PAN"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ps) ? ps : 0f;
            var panCtl = panSpeed != 0f ? world.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController : null;
            var panStart = panCtl != null ? panCtl.pivot : Vector3.zero;
            while (Time.realtimeSinceStartup - t0 < holdS)
            {
                yield return null; sum += Time.unscaledDeltaTime * 1000f; n++;
                if (panCtl != null) { float ph = (Time.realtimeSinceStartup - t0) * panSpeed; float tri = Mathf.PingPong(ph, 60f) - 30f; panCtl.pivot = panStart + new Vector3(tri, 0f, tri * 0.3f); }
            }
            var wsb = new System.Text.StringBuilder();
            foreach (var (rn, r) in wr) { if (r.Valid && r.Count > 0) { double a = 0; for (int i = 0; i < r.Count; i++) a += r.GetSample(i).Value; wsb.Append($" {rn}={a / r.Count / 1e6:F1}"); } r.Dispose(); }
            Log($"FSCAN {label} avg_ms={(sum / Math.Max(1, n)):F1} frames={n}{wsb}");
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SHOT") == "1" && Environment.GetEnvironmentVariable("CS2_DRIVER_OUT") is string sdir)
            { yield return new WaitForEndOfFrame(); try { Shot(sdir, "fscan-" + label.Replace(':', '_').Replace('+', '_')); } catch (Exception e) { Log("FSCAN shot ERR " + e.Message); } }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_SHOT2") == "1" && Environment.GetEnvironmentVariable("CS2_DRIVER_OUT") is string sdir2)
            { yield return new WaitForEndOfFrame(); try { Shot(sdir2, "fscan2-" + label.Replace(':', '_').Replace('+', '_')); } catch (Exception e) { Log("FSCAN shot2 ERR " + e.Message); } }
            try { on(); } catch (Exception e) { Log("FSCAN on ERR " + label + " " + e.Message); }
        }
        Log("FSCAN done");
        if (Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN_QUIT") == "1") { Log("FSCAN quitting via Application.Quit"); Application.Quit(); }
    }
    IEnumerator Variants(string dir)
    {
        var cam = Camera.main;
        var hd = cam.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>();
        Log($"main camera hd={hd != null} custom={hd?.customRenderingSettings} clear={hd?.clearColorMode}");
        var steps = new (string, UnityEngine.Rendering.HighDefinition.FrameSettingsField[])[] {
            ("baseline", new UnityEngine.Rendering.HighDefinition.FrameSettingsField[0]),
            ("no-deferred-tile", new[] { UnityEngine.Rendering.HighDefinition.FrameSettingsField.DeferredTile }),
            ("no-fog", new[] { UnityEngine.Rendering.HighDefinition.FrameSettingsField.AtmosphericScattering, UnityEngine.Rendering.HighDefinition.FrameSettingsField.Volumetrics }),
            ("no-clouds", new[] { UnityEngine.Rendering.HighDefinition.FrameSettingsField.VolumetricClouds }),
            ("no-post", new[] { UnityEngine.Rendering.HighDefinition.FrameSettingsField.Postprocess }),
            ("blue-clear", new UnityEngine.Rendering.HighDefinition.FrameSettingsField[0]) };
        int n = 0;
        foreach (var (label, off) in steps)
        {
            if (off.Length > 0)
            {
                hd.customRenderingSettings = true;
                var mask = hd.renderingPathCustomFrameSettingsOverrideMask;
                foreach (var f in off)
                {
                    mask.mask[(uint)f] = true;
                    hd.renderingPathCustomFrameSettings.SetEnabled(f, false);
                }
                hd.renderingPathCustomFrameSettingsOverrideMask = mask;
            }
            if (label == "blue-clear") { hd.clearColorMode = UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData.ClearColorMode.Color; hd.backgroundColorHDR = new Color(0, 0, 1, 1); }
            for (int i = 0; i < 8; i++) yield return null;
            yield return new WaitForEndOfFrame();
            var tex = ScreenCapture.CaptureScreenshotAsTexture();
            var px = tex.GetPixels32();
            var colours = new System.Collections.Generic.HashSet<int>();
            long lum = 0; int blue = 0;
            foreach (var p in px) { colours.Add(p.r << 16 | p.g << 8 | p.b); lum += (p.r + p.g + p.b) / 3; if (p.b > 150 && p.r < 40 && p.g < 40) blue++; }
            Log($"variant {n} {label}: meanLum={lum / px.Length} colours={colours.Count} blue={100 * blue / px.Length}% camera={cam.transform.position:F0} mainSame={cam == Camera.main}");
            File.WriteAllBytes(Path.Combine(dir, $"variant-{n}-{label}.png"), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
            n++;
        }
        try { TerrainReport(cam); } catch (Exception e) { Log("terrain ERR " + e); }
        // back to the game's own settings, keeping only the tiled-lighting workaround
        hd.clearColorMode = UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData.ClearColorMode.Sky;
        {
            var mask = new UnityEngine.Rendering.HighDefinition.FrameSettingsOverrideMask();
            mask.mask[(uint)UnityEngine.Rendering.HighDefinition.FrameSettingsField.DeferredTile] = true;
            hd.renderingPathCustomFrameSettingsOverrideMask = mask;
        }
        for (int k = 0; k < 3; k++)
        {
            for (int i = 0; i < 60; i++) yield return null;
            yield return new WaitForEndOfFrame();
            Shot(dir, "workaround-only-" + k);
        }
        Log("variants done");
    }

    static object Field(object o, string name)
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        for (var t = o as Type ?? o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, all); if (f != null) return f.GetValue(o is Type ? null : o);
            var p = t.GetProperty(name, all | System.Reflection.BindingFlags.DeclaredOnly); if (p != null) return p.GetValue(o is Type ? null : o);
        }
        return null;
    }

    static string Words(object buffer, int n)
    {
        if (buffer == null) return "none";
        var b = (ComputeBuffer)buffer;
        var d = new uint[Math.Min(n, b.count * b.stride / 4)];
        b.GetData(d, 0, 0, d.Length);
        return $"[{b.count}x{b.stride}] " + string.Join(",", d);
    }

    // Diagnostic: the conditions HDRP's terrain path needs, and what its compute passes produced.
    static void TerrainReport(Camera cam)
    {
        var surfaces = Resources.FindObjectsOfTypeAll<UnityEngine.Rendering.HighDefinition.TerrainSurface>();
        var hdCam = UnityEngine.Rendering.HighDefinition.HDCamera.GetOrCreate(cam, 0);
        var stack = (UnityEngine.Rendering.VolumeStack)Field(hdCam, "volumeStack");
        var comp = stack?.GetComponent(typeof(UnityEngine.Rendering.HighDefinition.TerrainSurface).Assembly.GetType("UnityEngine.Rendering.HighDefinition.TerrainRendering"));
        Log($"terrain surfaces={surfaces.Length} volumeComponent={comp != null} enable={(comp == null ? "?" : Field(Field(comp, "enable"), "value"))}");
        foreach (var s in surfaces)
        {
            var m = (Material)Field(s, "material");
            Log($"terrain surface '{s.name}' active={s.isActiveAndEnabled} material={(m == null ? "null" : m.shader.name)} supported={m?.shader.isSupported} gbufferPass={m?.FindPass("GBuffer")} depthPass={m?.FindPass("DepthOnly")}");
            var cbt = Field(s, "cbt");
            if (cbt == null) { Log("terrain cbt=null"); continue; }
            Log($"terrain cbt valid={Field(cbt, "IsValid")} meshletTris={Field(cbt, "MeshletTriCount")}");
            foreach (var pc in (System.Collections.IEnumerable)Field(cbt, "m_PerCameraDataArray"))
                Log($"terrain camera={(Field(pc, "CameraObject") as Camera)?.name} drawArgs={Words(Field(pc, "DrawIndirectArgs"), 8)} dispatchArgs={Words(Field(pc, "SubdivisionDispatchIndirectArgs"), 6)} heap={Words(Field(pc, "CbtHeapBuffer"), 8)}");
        }
    }

    static void Stats(string label, Texture2D tex)
    {
        var px = tex.GetPixels32();
        var colours = new System.Collections.Generic.HashSet<int>();
        int blue = 0, red = 0, green = 0;
        foreach (var p in px) { colours.Add(p.r << 16 | p.g << 8 | p.b); if (p.b > 150 && p.r < 40 && p.g < 40) blue++; else if (p.r > 120 && p.g < 60 && p.b < 60) red++; else if (p.g > p.r + 30 && p.g > p.b + 30) green++; }
        Log($"{label}: colours={colours.Count} blue={100.0 * blue / px.Length:F2}% red={100.0 * red / px.Length:F2}% green={100.0 * green / px.Length:F2}%");
    }

    static void Shot(string dir, string label)
    {
        var tex = ScreenCapture.CaptureScreenshotAsTexture();
        Stats(label, tex);
        File.WriteAllBytes(Path.Combine(dir, label + ".png"), tex.EncodeToPNG());
        UnityEngine.Object.Destroy(tex);
    }

    // The one render setting this test changes on the game's camera: HDRP tiled compute lighting off,
    // because it currently produces no colour in this port.

    // Diagnostic: dump the AppKit window / view hierarchy through the Objective-C runtime (no pixels).
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr objc_getClass(string n);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr sel_registerName(string n);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr Msg(IntPtr o, IntPtr s);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr MsgI(IntPtr o, IntPtr s, long i);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern long MsgL(IntPtr o, IntPtr s);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr object_getClassName(IntPtr o);
    static IntPtr Sel(string n) { return sel_registerName(n); }
    static string Cls(IntPtr o) { return o == IntPtr.Zero ? "nil" : System.Runtime.InteropServices.Marshal.PtrToStringAnsi(object_getClassName(o)); }
    static string NS(IntPtr str) { return str == IntPtr.Zero ? "" : System.Runtime.InteropServices.Marshal.PtrToStringAnsi(Msg(str, Sel("UTF8String"))); }

    // ---- INPUT BRIDGE (test scaffolding, CS2_DRIVER_INPUTBRIDGE=1) -------------------------------------------------------
    // The replacement UI plugin hosts the page in a WKWebView that sits on top of Unity's view and swallows mouse, scroll and
    // key events, so the game never sees them. This makes the web view transparent to AppKit hit-testing / first responder and
    // forwards Unity's mouse to the page as DOM pointer events (the original engine fed Unity input to the Cohtml view).
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib")] static extern IntPtr class_replaceMethod(IntPtr cls, IntPtr name, IntPtr imp, string types);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] static extern IntPtr MsgP(IntPtr o, IntPtr s, IntPtr a);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)] delegate IntPtr HitTestImp(IntPtr self, IntPtr cmd, double x, double y);
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)] delegate byte BoolImp(IntPtr self, IntPtr cmd);
    static HitTestImp s_hitImp; static BoolImp s_noImp; static bool ibPatched; static float ibJsAt = -99f, ibNextTry; static bool ibErrLogged;
    static bool ibL, ibR, ibM; static Vector2 ibLast = new Vector2(-1, -1);
    const string IB_JS = "(function(){if(window.__cs2in)return;var last=null,dn=null,dnb=-1;function el(u,v){return document.elementFromPoint(u*innerWidth,v*innerHeight)||document.body}"
      + "function mk(t,type,u,v,o){var x=u*innerWidth,y=v*innerHeight;var C=type.indexOf('pointer')==0?PointerEvent:MouseEvent;t.dispatchEvent(new C(type,Object.assign({bubbles:true,cancelable:true,view:window,clientX:x,clientY:y,screenX:x,screenY:y,pointerId:1,pointerType:'mouse',isPrimary:true,button:0,buttons:0},o||{})))}"
      + "function hov(t,u,v,b){if(t===last)return;if(last){mk(last,'pointerout',u,v,{relatedTarget:t,buttons:b});mk(last,'mouseout',u,v,{relatedTarget:t,buttons:b})}mk(t,'pointerover',u,v,{relatedTarget:last,buttons:b});mk(t,'mouseover',u,v,{relatedTarget:last,buttons:b});last=t}"
      + "window.__cs2in={m:function(u,v,b){var t=el(u,v);hov(t,u,v,b);mk(t,'pointermove',u,v,{buttons:b});mk(t,'mousemove',u,v,{buttons:b})},"
      + "d:function(u,v,btn,b){var t=el(u,v);hov(t,u,v,b);dn=t;dnb=btn;try{var a=[],q=t,i=0;while(q&&i<5){a.push((q.tagName||'')+'.'+String(q.className&&q.className.baseVal!==undefined?q.className.baseVal:q.className).slice(0,50));q=q.parentElement;i++}var r=t.getBoundingClientRect();window.webkit.messageHandlers.cs2.postMessage({type:'cs2hit',x:Math.round(u*innerWidth),y:Math.round(v*innerHeight),iw:innerWidth,ih:innerHeight,path:a.join(' < '),rect:[r.left|0,r.top|0,r.width|0,r.height|0],pe:getComputedStyle(t).pointerEvents})}catch(e){}mk(t,'pointerdown',u,v,{button:btn,buttons:b});mk(t,'mousedown',u,v,{button:btn,buttons:b})},"
      + "u:function(u,v,btn,b){var t=el(u,v);mk(t,'pointerup',u,v,{button:btn,buttons:b});mk(t,'mouseup',u,v,{button:btn,buttons:b});if(btn==0&&dn&&(dn===t||dn.contains(t)||t.contains(dn)))mk(t,'click',u,v,{button:0,buttons:b});if(btn==2)mk(t,'contextmenu',u,v,{button:2,buttons:b});dn=null},"
      + "w:function(u,v,dx,dy){var t=el(u,v);var x=u*innerWidth,y=v*innerHeight;t.dispatchEvent(new WheelEvent('wheel',{bubbles:true,cancelable:true,view:window,clientX:x,clientY:y,deltaX:dx,deltaY:dy,deltaMode:0}))}};})();";

    static float symNext;
    static bool fscanStarted;
    [DllImport("__Internal")] static extern IntPtr mono_domain_get();
    [DllImport("__Internal")] static extern IntPtr mono_jit_info_table_find(IntPtr domain, IntPtr addr);
    [DllImport("__Internal")] static extern IntPtr mono_jit_info_get_method(IntPtr ji);
    [DllImport("__Internal")] static extern IntPtr mono_method_full_name(IntPtr method, bool signature);
    // diagnostic: resolve JIT code addresses (from `sample` of this process) to managed method names
    static void ResolveSyms(string dir)
    {
        var inp = System.IO.Path.Combine(dir, "resolve.txt");
        if (!System.IO.File.Exists(inp)) return;
        var lines = System.IO.File.ReadAllLines(inp); System.IO.File.Delete(inp);
        var d = mono_domain_get(); var sb = new System.Text.StringBuilder();
        foreach (var l in lines)
        {
            var h = l.Trim(); if (h.Length == 0) continue;
            long a = Convert.ToInt64(h.StartsWith("0x") ? h.Substring(2) : h, 16);
            var ji = mono_jit_info_table_find(d, (IntPtr)a);
            string name = ji == IntPtr.Zero ? "?" : Marshal.PtrToStringAnsi(mono_method_full_name(mono_jit_info_get_method(ji), false));
            sb.Append(h).Append('\t').Append(name).Append('\n');
        }
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "resolved.txt"), sb.ToString());
        Log("SYMS resolved " + lines.Length);
    }
    static void InputBridgeTick(float t)
    {
        try
        {
            if (!ibPatched)
            {
                if (t < ibNextTry) return; ibNextTry = t + 1f;
                var wk = objc_getClass("WKWebView");
                if (wk == IntPtr.Zero) return;
                s_hitImp = (self, cmd, x, y) => IntPtr.Zero;
                s_noImp = (self, cmd) => 0;
                var r1 = class_replaceMethod(wk, Sel("hitTest:"), System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(s_hitImp), "@@:{CGPoint=dd}");
                var r2 = class_replaceMethod(wk, Sel("acceptsFirstResponder"), System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(s_noImp), "c@:");
                ibPatched = true;
                Log($"INPUTBRIDGE patched WKWebView hitTest/acceptsFirstResponder (replaced hit={r1 != IntPtr.Zero} first={r2 != IntPtr.Zero})");
            }
            // give keyboard focus back to Unity's view (the window's content view)
            var app = Msg(objc_getClass("NSApplication"), Sel("sharedApplication"));
            var wins = Msg(app, Sel("windows"));
            long n = MsgL(wins, Sel("count"));
            for (long i = 0; i < n; i++)
            {
                var w = MsgI(wins, Sel("objectAtIndex:"), i);
                var fr = Msg(w, Sel("firstResponder"));
                if (Cls(fr).Contains("WKWebView") || Cls(fr).Contains("WKContent")) { MsgP(w, Sel("makeFirstResponder:"), Msg(w, Sel("contentView"))); Log("INPUTBRIDGE moved first responder from " + Cls(fr) + " to contentView"); }
            }
            if (t > ibJsAt + 5f) { ibJsAt = t; cs2_webkit_host_eval(IB_JS); }
            var ms = UnityEngine.InputSystem.Mouse.current; if (ms == null || Screen.width <= 0) return;
            var p = ms.position.ReadValue(); float u = p.x / Screen.width, v = 1f - p.y / Screen.height;
            if (u < 0f || u > 1f || v < 0f || v > 1f) return;
            bool l = ms.leftButton.isPressed, r = ms.rightButton.isPressed, m = ms.middleButton.isPressed;
            int mask = (l ? 1 : 0) | (r ? 2 : 0) | (m ? 4 : 0);
            var sb = new System.Text.StringBuilder();
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            string U = u.ToString("F5", ci), V = v.ToString("F5", ci);
            if (l != ibL) sb.Append(l ? $"__cs2in.d({U},{V},0,{mask});" : $"__cs2in.u({U},{V},0,{mask});");
            if (r != ibR) sb.Append(r ? $"__cs2in.d({U},{V},2,{mask});" : $"__cs2in.u({U},{V},2,{mask});");
            if (m != ibM) sb.Append(m ? $"__cs2in.d({U},{V},1,{mask});" : $"__cs2in.u({U},{V},1,{mask});");
            var sc = ms.scroll.ReadValue();
            if (sc.sqrMagnitude > 0f) { float k = Mathf.Abs(sc.y) < 40f ? 20f : 1f; sb.Append($"__cs2in.w({U},{V},{(-sc.x * k).ToString("F1", ci)},{(-sc.y * k).ToString("F1", ci)});"); }
            if (p != ibLast && sb.Length == 0) sb.Append($"__cs2in.m({U},{V},{mask});");
            ibL = l; ibR = r; ibM = m; ibLast = p;
            if (sb.Length > 0) cs2_webkit_host_eval("window.__cs2in&&(function(){" + sb + "})();");
        }
        catch (Exception e) { if (!ibErrLogged) { ibErrLogged = true; Log("INPUTBRIDGE ERR " + e); } }
    }
    static void DumpViews()
    {
        var app = Msg(objc_getClass("NSApplication"), Sel("sharedApplication"));
        var wins = Msg(app, Sel("windows"));
        long n = MsgL(wins, Sel("count"));
        Log($"VIEWS windows={n} key={Cls(Msg(app, Sel("keyWindow")))} main={Cls(Msg(app, Sel("mainWindow")))}");
        for (long i = 0; i < n; i++)
        {
            var w = MsgI(wins, Sel("objectAtIndex:"), i);
            var cv = Msg(w, Sel("contentView"));
            long subs = cv == IntPtr.Zero ? 0 : MsgL(Msg(cv, Sel("subviews")), Sel("count"));
            Log($"VIEWS win{i} class={Cls(w)} title='{NS(Msg(w, Sel("title")))}' visible={MsgL(w, Sel("isVisible"))} level={MsgL(w, Sel("level"))} contentView={Cls(cv)} subviews={subs}");
            for (long j = 0; j < subs; j++)
            {
                var v = MsgI(Msg(cv, Sel("subviews")), Sel("objectAtIndex:"), j);
                long ss = MsgL(Msg(v, Sel("subviews")), Sel("count"));
                Log($"VIEWS   win{i}.sub{j} class={Cls(v)} hidden={MsgL(v, Sel("isHidden"))} subviews={ss} layer={Cls(Msg(v, Sel("layer")))}");
            }
        }
    }
    static void TiledLightingOff()
    {
        var hd = Camera.main.GetComponent<UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData>();
        hd.customRenderingSettings = true;
        var mask = hd.renderingPathCustomFrameSettingsOverrideMask;
        mask.mask[(uint)UnityEngine.Rendering.HighDefinition.FrameSettingsField.DeferredTile] = true;
        hd.renderingPathCustomFrameSettingsOverrideMask = mask;
        hd.renderingPathCustomFrameSettings.SetEnabled(UnityEngine.Rendering.HighDefinition.FrameSettingsField.DeferredTile, false);
        Log("tiled lighting off on the game camera (only override)");
    }

    static bool waterDiag;
    static int viewsDone;
    static int domDone;
    static int uiStep;
    static int kbdDone;
    static int keysDone;
    static System.Collections.Generic.List<float> perfDt = new System.Collections.Generic.List<float>(); static float perfNext; static bool expDone; static bool saveFixDone; static float allocNext;
    static int ilMoves, ilScrolls, ilLeftDown, ilRightDown, ilErr; static bool ilLeft, ilRight, ilMid; static bool[] ilKeys = new bool[8]; static float ilNext; static UnityEngine.Vector2 lastMouse;
    static void Counts()
    {
        try
        {
            var em = Unity.Entities.World.DefaultGameObjectInjectionWorld.EntityManager;
            int Count<T>() { using var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<T>()); return q.CalculateEntityCountWithoutFiltering(); }
            var w = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            var sim = w.GetExistingSystemManaged<Game.Simulation.SimulationSystem>();
            var tm = w.GetExistingSystemManaged<Game.Simulation.TimeSystem>();
            Log($"SIMSTATE frameIndex={sim.frameIndex} speed={sim.selectedSpeed} smooth={sim.smoothSpeed} timeOfDay={tm.normalizedTime:F5} date={tm.normalizedDate:F5} year={tm.year}");
            if (!waterDiag)
            {
                waterDiag = true;
                try
                {
                    var asset = (UnityEngine.Rendering.HighDefinition.HDRenderPipelineAsset)UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                    var fs = UnityEngine.Rendering.HighDefinition.HDCamera.GetOrCreate(Camera.main, 0).frameSettings;
                    var surf = UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.HighDefinition.WaterSurface>();
                    Log($"WATERDIAG supportWater={asset.currentPlatformRenderPipelineSettings.supportWater} cameraWater={fs.IsEnabled(UnityEngine.Rendering.HighDefinition.FrameSettingsField.Water)} surfaces={surf.Length}");
                    var hc = UnityEngine.Rendering.HighDefinition.HDCamera.GetOrCreate(Camera.main, 0);
                    var wr = hc.volumeStack.GetComponent<UnityEngine.Rendering.HighDefinition.WaterRendering>();
                    Log($"WATERDIAG volume WaterRendering.enable={wr.enable.value} active={wr.active} transparentObjects={fs.IsEnabled(UnityEngine.Rendering.HighDefinition.FrameSettingsField.TransparentObjects)}");
                    foreach (var ws in surf) Log($"WATERDIAG surface {ws.name} type={ws.surfaceType} geometry={ws.geometryType} active={ws.gameObject.activeInHierarchy} enabled={ws.enabled} pos={ws.transform.position} material={(ws.customMaterial ? ws.customMaterial.name + "/" + ws.customMaterial.shader.name : "none")}");
                }
                catch (Exception e) { Log("WATERDIAG ERR " + e.Message); }
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_WATERY") == "1")
            {
                try
                {
                    var wsys = w.GetExistingSystemManaged<Game.Simulation.WaterSystem>();
                    foreach (var ws2 in UnityEngine.Object.FindObjectsOfType<UnityEngine.Rendering.HighDefinition.WaterSurface>())
                    { var pp = ws2.transform.position; ws2.transform.position = new Vector3(pp.x, wsys.SeaLevel, pp.z); Log($"WATERY surface y {pp.y} -> {wsys.SeaLevel}"); }
                }
                catch (Exception e) { Log("WATERY ERR " + e.Message); }
            }
            Log($"counts entities={em.UniversalQuery.CalculateEntityCountWithoutFiltering()} netEdges={Count<Game.Net.Edge>()} trees={Count<Game.Objects.Tree>()} buildings={Count<Game.Buildings.Building>()}");
        }
        catch (Exception e) { Log("counts ERR " + e.Message); }
    }

    static void Progress()
    {
        try
        {
            var gm = Game.SceneFlow.GameManager.instance;
            var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
            var tss = world?.GetExistingSystemManaged<Colossal.IO.AssetDatabase.VirtualTexturing.TextureStreamingSystem>();
            Log($"progress state={gm.state} mode={gm.gameMode} frame={Time.frameCount} " +
                (tss == null ? "tss=none" : $"vtAssets={tss.VTMaterialAssetsProgression:F2} vtDup={tss.VTMaterialDuplicatesProgression:F2}"));
            if (gm.gameMode == Game.GameMode.Game) Counts();
        }
        catch (Exception e) { Log("progress ERR " + e.Message); }
    }

    // Diagnostic only (not game content): two plain cubes in front of the camera to test the basic draw path.
    static void TestCubes()
    {
        var cam = Camera.main;
        int i = 0;
        foreach (var name in new[] { "HDRP/Unlit", "HDRP/Lit" })
        {
            var sh = Shader.Find(name);
            Log($"test shader {name} found={sh != null} supported={sh?.isSupported}");
            if (sh == null) continue;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "DriverTestCube";
            go.transform.position = cam.transform.position + cam.transform.forward * 30f + cam.transform.right * (i++ == 0 ? -5f : 5f);
            go.transform.localScale = Vector3.one * 6f;
            var m = new Material(sh);
            m.SetColor(name == "HDRP/Unlit" ? "_UnlitColor" : "_BaseColor", name == "HDRP/Unlit" ? new Color(8, 0, 0, 1) : Color.green);
            var r = go.GetComponent<MeshRenderer>();
            r.sharedMaterial = m;
            Log($"test cube {name} at {go.transform.position:F0} passes={m.passCount} layer={go.layer}");
        }
    }

    // Diagnostic: statistics (and an auto-exposed PNG) of every live screen-sized render texture, to find the
    // stage at which the picture is lost. These are intermediate buffers, not the presented frame.
    static void DumpBuffers(string dir, int pass)
    {
        var cam = Camera.main;
        if (pass == 0)
        {
            int ok = 0; var no = new System.Collections.Generic.List<string>();
            foreach (var sh in Resources.FindObjectsOfTypeAll<Shader>()) if (sh.isSupported) ok++; else no.Add(sh.name);
            Log($"shaders supported={ok} unsupported={no.Count}: {string.Join(" | ", no)}");
        }
        Log($"camera enabled={cam?.enabled} mask={cam?.cullingMask:X} near={cam?.nearClipPlane} far={cam?.farClipPlane} fov={cam?.fieldOfView} forward={cam?.transform.forward} target={cam?.targetTexture}");
        foreach (var c in Camera.allCameras) Log($"active camera {c.name} depth={c.depth} type={c.cameraType} rect={c.pixelRect}");
        int i = 0;
        foreach (var rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
        {
            bool exposure = rt.name.IndexOf("xposure", StringComparison.Ordinal) >= 0;
            if (!rt.IsCreated() || (!exposure && (rt.width < 320 || rt.height < 180))) continue;
            var dim = rt.dimension;
            if (dim != UnityEngine.Rendering.TextureDimension.Tex2D && dim != UnityEngine.Rendering.TextureDimension.Tex2DArray) continue;
            var head = $"rt{pass}.{i++} '{rt.name}' {rt.width}x{rt.height} {rt.graphicsFormat} depth={rt.depthStencilFormat}";
            if (rt.graphicsFormat == UnityEngine.Experimental.Rendering.GraphicsFormat.None) { Log(head + " (depth only, not read)"); continue; }
            var req = UnityEngine.Rendering.AsyncGPUReadback.Request(rt, 0, 0, rt.width, 0, rt.height, 0, 1, TextureFormat.RGBAFloat);
            req.WaitForCompletion();
            if (req.hasError) { Log(head + " readback error"); continue; }
            var d = req.GetData<float>();
            long n = d.Length / 4, nonzero = 0, bad = 0; double sum = 0; float max = 0;
            var distinct = new System.Collections.Generic.HashSet<(float, float, float)>();
            for (int k = 0; k < n; k++)
            {
                float r = d[4 * k], g = d[4 * k + 1], b = d[4 * k + 2];
                if (float.IsNaN(r + g + b) || float.IsInfinity(r + g + b)) { bad++; continue; }
                float m = Mathf.Max(Mathf.Abs(r), Mathf.Max(Mathf.Abs(g), Mathf.Abs(b)));
                if (m > 0) nonzero++;
                sum += m; if (m > max) max = m;
                if (k % 7 == 0 && distinct.Count < 5000) distinct.Add((r, g, b));
            }
            double mean = sum / Math.Max(1, n);
            Log($"{head} nonzero={100.0 * nonzero / n:F1}% mean={mean:G3} max={max:G3} nan={100.0 * bad / n:F1}% distinct={distinct.Count}");
            if (exposure && n > 0) Log($"{head} first={d[0]:G4},{d[1]:G4},{d[2]:G4},{d[3]:G4}");
            if (distinct.Count < 8 || rt.width < 320) continue;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            var px = new Color32[n];
            float scale = mean > 0 ? (float)(0.6 / mean) : 1;
            byte Map(float v) { v = float.IsNaN(v) ? 0 : Mathf.Max(0, v * scale); return (byte)(255 * Mathf.Pow(v / (1 + v), 0.4545f)); }
            for (int k = 0; k < n; k++) px[k] = new Color32(Map(d[4 * k]), Map(d[4 * k + 1]), Map(d[4 * k + 2]), 255);
            tex.SetPixels32(px);
            File.WriteAllBytes(Path.Combine(dir, $"rt{pass}-{i - 1:D3}.png"), tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }
        Log($"buffers pass {pass} done: {i}");
    }

    IEnumerator Run()
    {
        try
        {
            var bc = Type.GetType("Unity.Burst.BurstCompiler, Unity.Burst");
            var bf = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var opts = bc?.GetField("Options", bf)?.GetValue(null);
            Log($"BURST supported={bc?.GetMethod("IsLoadAdditionalLibrarySupported", bf)?.Invoke(null, null)} opts.Enable={opts?.GetType().GetProperty("EnableBurstCompilation")?.GetValue(opts)} _IsEnabled={bc?.GetField("_IsEnabled", bf)?.GetValue(null)}");
            var lib = Environment.GetEnvironmentVariable("CS2_DRIVER_BURSTLIB");
            if (!string.IsNullOrEmpty(lib))
            {
                var rt = Type.GetType("Unity.Burst.BurstRuntime, Unity.Burst");
                var ok = (object)"already";
                Log($"BURST LoadAdditionalLibrary({lib}) = {ok}");
                opts?.GetType().GetProperty("EnableBurstCompilation")?.SetValue(opts, true);
                var en = bc?.GetProperty("IsEnabled", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null);
                            var hp = Type.GetType("Unity.Burst.BurstCompilerHelper, Unity.Burst");
                            var gen = hp?.GetField("IsBurstGenerated", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.GetValue(null);
                            Log($"BURST IsEnabled={en} IsBurstGenerated={gen}");
                Log($"BURST after load _IsEnabled={bc?.GetField("_IsEnabled", bf)?.GetValue(null)} IsEnabled={bc?.GetProperty("IsEnabled", bf)?.GetValue(null)}");
            }
        }
        catch (Exception e) { Log("BURST probe ERR " + e.Message); }
        try
        {
            var bf2 = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var rt2 = Type.GetType("Unity.Burst.BurstRuntime, Unity.Burst");
            var te = Type.GetType("Unity.Collections.AllocatorManager+SharedStatics+TableEntry, Unity.Collections");
            var h = rt2?.GetMethod("GetHashCode64", bf2, null, new[] { typeof(Type) }, null)?.Invoke(null, new object[] { te });
            Log($"BURST hash TableEntry managed={(h == null ? "null" : ((long)h).ToString("X"))} compiled=EDFCCB8B263B8F83 type={te}");
        }
        catch (Exception e) { Log("BURST hash ERR " + e.Message); }
        var dir = Environment.GetEnvironmentVariable("CS2_DRIVER_OUT");
        var map = Environment.GetEnvironmentVariable("CS2_DRIVER_NEWGAME");
        int shot = 0;
        float next = 0;
        bool sent = false;
        bool noGraphics = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
        bool direct = Environment.GetEnvironmentVariable("CS2_DRIVER_DIRECT") == "1";
        float report = 0;
        int dumps = 0;
        bool cubes = false;
        bool variants = false;
        bool unpaused = false;
        int tourIdx = 0;
        System.Collections.Generic.List<(float x, float z, float zoom)> waterSpots = null;
        System.Collections.Generic.List<(float x, float y, float z)> bldgSpots = null;
        while (true)
        {
            if (noGraphics) yield return null; else yield return new WaitForEndOfFrame();
            float t = Time.realtimeSinceStartup;
            if (cityAt >= 0 && !variants && t > cityAt + 15f)
            {
                variants = true;
                if (Environment.GetEnvironmentVariable("CS2_DRIVER_KEEPTILED") == "1") Log("tiled lighting left at the game default (no override)");
                else if (Environment.GetEnvironmentVariable("CS2_DRIVER_CLEAN") == "1") TiledLightingOff();
                else StartCoroutine(Variants(dir));
            }
            if (cityAt >= 0 && !cubes && dumps == 1 && t > cityAt + 30f && Environment.GetEnvironmentVariable("CS2_DRIVER_CUBES") == "1") { cubes = true; try { TestCubes(); } catch (Exception e) { Log("cubes ERR " + e); } }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_BUFFERS") == "1" && dumps < 2 && t > cityAt + (dumps == 0 ? 20f : 45f)) { try { DumpBuffers(dir, dumps); } catch (Exception e) { Log("buffers ERR " + e); } dumps++; }
            if (cityAt >= 0 && !unpaused && t > cityAt + 20f && Environment.GetEnvironmentVariable("CS2_DRIVER_UNPAUSE") == "1")
            {
                unpaused = true;
                try { var sim = Unity.Entities.World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<Game.Simulation.SimulationSystem>(); sim.selectedSpeed = 1f; Log("unpaused: selectedSpeed=1 (SimulationSystem)"); } catch (Exception e) { Log("unpause ERR " + e.Message); }
            }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_DOM") == "1" && domDone < 4 && t > cityAt + 6f + domDone * 15f)
            {
                domDone++;
                try
                {
                    var js = "(function(){try{var r=document.getElementById('root')||document.body;var q=function(s){return document.querySelectorAll(s).length};window.webkit.messageHandlers.cs2.postMessage({type:'dom-probe',n:document.querySelectorAll('*').length,rootChildren:r.children.length,bodyClass:document.body.className,text:(document.body.innerText||'').slice(0,600),toolbar:q('[class*=toolbar]'),topbar:q('[class*=top-left],[class*=topLeft],[class*=top-bar]'),canvases:q('canvas'),bg:getComputedStyle(document.body).backgroundColor,htmlbg:getComputedStyle(document.documentElement).backgroundColor,rootbg:getComputedStyle(r).backgroundColor,opacity:getComputedStyle(r).opacity,vis:getComputedStyle(r).visibility,disp:getComputedStyle(r).display})}catch(e){window.webkit.messageHandlers.cs2.postMessage({type:'dom-probe-err',m:String(e)})}})();";
                    var ok = cs2_webkit_host_eval(js);
                    Log($"DOM probe {domDone} sent ok={ok}");
                }
                catch (Exception e) { Log("DOM probe ERR " + e.Message); }
            }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_KBD") == "1" && kbdDone < 3 && t > cityAt + 8f + kbdDone * 20f)
            {
                kbdDone++;
                try
                {
                    var cur = UnityEngine.InputSystem.Keyboard.current;
                    var devs = UnityEngine.InputSystem.InputSystem.devices;
                    var sb = new System.Text.StringBuilder();
                    foreach (var dv in devs) sb.Append(dv.GetType().Name).Append('(').Append(dv.layout).Append(dv.enabled ? "" : ",disabled").Append(") ");
                    Log($"KBD probe {kbdDone}: Keyboard.current={(cur == null ? "NULL" : cur.name)} devices={devs.Count} [{sb}]");
                    if (cur == null && Environment.GetEnvironmentVariable("CS2_DRIVER_KBDFIX") == "1")
                    {
                        foreach (var dv in devs) if (dv is UnityEngine.InputSystem.Keyboard kb) { kb.MakeCurrent(); Log("KBD MakeCurrent on " + kb.name); break; }
                        Log($"KBD after fix: Keyboard.current={(UnityEngine.InputSystem.Keyboard.current == null ? "NULL" : "set")}");
                    }
                }
                catch (Exception e) { Log("KBD probe ERR " + e.Message); }
            }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_KEYS") == "1" && keysDone < 3 && t > cityAt + 12f + keysDone * 6f)
            {
                keysDone++;
                try
                {
                    var kb = UnityEngine.InputSystem.Keyboard.current;
                    if (kb == null) Log("KEYS no keyboard");
                    else
                    {
                        var key = keysDone == 1 ? UnityEngine.InputSystem.Key.Tab : keysDone == 2 ? UnityEngine.InputSystem.Key.Enter : UnityEngine.InputSystem.Key.Space;
                        UnityEngine.InputSystem.InputSystem.QueueStateEvent(kb, new UnityEngine.InputSystem.LowLevel.KeyboardState(key));
                        UnityEngine.InputSystem.InputSystem.QueueStateEvent(kb, new UnityEngine.InputSystem.LowLevel.KeyboardState());
                        Log($"KEYS injected {key} enabled={kb.enabled} (in-process Input System events, not OS input)");
                    }
                }
                catch (Exception e) { Log("KEYS ERR " + e.Message); }
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_ALLOCDUMP") == "1" && t > allocNext)
            {
                allocNext = t + 10f;
                try
                {
                    var tt = Type.GetType("Unity.Collections.AllocatorManager+SharedStatics+TableEntry, Unity.Collections");
                    var rf = tt.GetField("Ref", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
                    var ptrObj = rf.GetType().GetProperty("UnsafeDataPointer").GetValue(rf);
                    IntPtr bp = Cs2Unb.Unb(ptrObj);
                    var sb = new System.Text.StringBuilder();
                    int nonnull = 0, firstNull = -1; int maxIdx = -1;
                    for (int i = 0; i < 32768; i++)
                    {
                        var fp = System.Runtime.InteropServices.Marshal.ReadIntPtr(bp, i * 16);
                        if (fp != IntPtr.Zero) { nonnull++; maxIdx = i; if (i >= 0x40 && sb.Length < 300) sb.Append($" [{i}]={fp.ToInt64():X}/{System.Runtime.InteropServices.Marshal.ReadIntPtr(bp, i * 16 + 8).ToInt64():X}"); }
                    }
                    Log($"ALLOC table@{bp.ToInt64():X} nonnull={nonnull} maxIdx={maxIdx} custom:{sb}");
                }
                catch (Exception e) { Log("ALLOC ERR " + e.Message); }
            }
            if (cityAt >= 0 && !saveFixDone && t > cityAt + 10f && Environment.GetEnvironmentVariable("CS2_DRIVER_SAVEFIX") == "1")
            {
                saveFixDone = true;
                try
                {
                    var ui = Type.GetType("Colossal.UI.UIManager, Colossal.UI");
                    var sys = ui?.GetProperty("defaultUISystem")?.GetValue(null) ?? ui?.GetField("defaultUISystem")?.GetValue(null);
                    var uim = sys?.GetType().GetProperty("userImagesManager")?.GetValue(sys);
                    object d = uim?.GetType().GetMethod("GetCustomUserImageData")?.Invoke(uim, new object[] { "SaveGamePanel", 680, 383 });
                    if (d == null && uim != null)
                    {
                        // nobody allocated the target (the real UI's userimage request never happens here): register our own render target under that name
                        var rt = new RenderTexture(680, 383, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, 0) { name = "SaveGamePanel", hideFlags = HideFlags.HideAndDontSave };
                        rt.Create();
                        var rtEnum = uim.GetType().GetNestedType("ResourceType");
                        foreach (var m in uim.GetType().GetMethods().Where(m => m.Name == "GetUserImageData" && m.GetParameters()[0].ParameterType == typeof(Texture)))
                        {
                            var ps = m.GetParameters(); var args = new object[ps.Length];
                            for (int i = 0; i < ps.Length; i++) args[i] = i == 0 ? rt : i == 1 ? Enum.ToObject(rtEnum, 0) : i == 2 ? (object)true : ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
                            d = m.Invoke(uim, args); break;
                        }
                    }
                    var tex = uim?.GetType().GetMethod("GetUserImageTarget")?.Invoke(uim, new object[] { "SaveGamePanel", 680, 383, default(Rect) });
                    Log($"SAVEFIX imageData={(d != null)} target={(tex != null ? tex.ToString() : "null")}");
                }
                catch (Exception e) { Log("SAVEFIX ERR " + e); }
            }
            if (cityAt >= 0 && !terrainDump2Done && Environment.GetEnvironmentVariable("CS2_DRIVER_TERRAINDUMP2") is string td2 && t > cityAt + float.Parse(td2)) { terrainDump2Done = true; try { Log("TDUMP2 start"); TerrainDump("t2-", false); } catch (Exception e2) { Log("TDUMP2 ERR " + e2); } }
            if (cityAt >= 0 && !terrainDumpDone && t > cityAt + 20f && Environment.GetEnvironmentVariable("CS2_DRIVER_TERRAINDUMP") == "1")
            {
                // diagnostic: dump CPU heights + GPU heightmap/cascade to raw files and log stats (arm64 vs x86 terrain difference)
                terrainDumpDone = true;
                try { TerrainDump(); } catch (Exception e) { Log("TDUMP ERR " + e); }
            }
            if (cityAt >= 0 && !expDone && t > cityAt + 40f && Environment.GetEnvironmentVariable("CS2_DRIVER_EXP") is string exp && exp.Length > 0)
            {
                // R7 bottleneck experiments (scaffolding): switch one cost off 40 s after the city appears
                expDone = true;
                if (exp.Contains("nocam")) { foreach (var c in Camera.allCameras) c.enabled = false; }
                if (exp.Contains("noui")) { Log($"EXP noui eval ok={cs2_webkit_host_eval("document.documentElement.style.display='none';")}"); }
                if (exp.Contains("lowq")) { QualitySettings.SetQualityLevel(0, true); }
                Log("EXP applied " + exp + " at t=" + t);
            }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_PERF") == "1")
            {
                // frame-time meter: one line per 5 s window (fps, avg/p95/max ms), tagged with whether the city is loaded
                perfDt.Add(Time.unscaledDeltaTime * 1000f);
                if (t > perfNext)
                {
                    if (perfNext > 0f && perfDt.Count > 2)
                    {
                        var s = new System.Collections.Generic.List<float>(perfDt); s.Sort();
                        float sum = 0f; foreach (var x in s) sum += x;
                        Log($"PERF city={(cityAt >= 0)} frames={s.Count} fps={(1000f * s.Count / sum):F1} avg_ms={(sum / s.Count):F1} p95_ms={s[(int)(s.Count * 0.95f)]:F1} max_ms={s[s.Count - 1]:F1} res={Screen.width}x{Screen.height} target={Application.targetFrameRate}");
                    }
                    perfDt.Clear(); perfNext = t + 5f;
                }
            }
            if (dir != null && t > symNext) { symNext = t + 1f; try { ResolveSyms(dir); } catch (Exception e) { Log("SYMS ERR " + e.Message); } }
            if (cityAt >= 0 && !fscanStarted && t > cityAt + 40f && Environment.GetEnvironmentVariable("CS2_DRIVER_FSCAN") == "1") { fscanStarted = true; StartCoroutine(FeatureScan()); }
            if (cityAt >= 0 && !qseqStarted && t > cityAt + 20f && Environment.GetEnvironmentVariable("CS2_DRIVER_QSEQ") is string qs && qs.Length > 0) { qseqStarted = true; StartCoroutine(QualitySeq(qs)); }
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_INPUTBRIDGE") == "1") InputBridgeTick(t);
            if (Environment.GetEnvironmentVariable("CS2_DRIVER_INPUTLOG") == "1")
            {
                try
                {
                    var ms = UnityEngine.InputSystem.Mouse.current; var kbd = UnityEngine.InputSystem.Keyboard.current;
                    if (ms != null)
                    {
                        var p = ms.position.ReadValue(); var dl = ms.delta.ReadValue(); var sc = ms.scroll.ReadValue();
                        if (dl.sqrMagnitude > 0f) { ilMoves++; }
                        if (sc.sqrMagnitude > 0f) { ilScrolls++; }
                        bool l = ms.leftButton.isPressed, r = ms.rightButton.isPressed, m = ms.middleButton.isPressed;
                        if (l && !ilLeft) { ilLeftDown++; Log($"INPUT mouse LEFT down at ({p.x:F0},{p.y:F0}) of {Screen.width}x{Screen.height}"); }
                        if (r && !ilRight) { ilRightDown++; Log($"INPUT mouse RIGHT down at ({p.x:F0},{p.y:F0})"); }
                        if (m && !ilMid) { Log("INPUT mouse MIDDLE down"); }
                        ilLeft = l; ilRight = r; ilMid = m;
                        lastMouse = p;
                    }
                    if (kbd != null)
                    {
                        string[] names = { "w", "a", "s", "d", "space", "escape", "tab", "enter" };
                        var keys = new UnityEngine.InputSystem.Controls.KeyControl[] { kbd.wKey, kbd.aKey, kbd.sKey, kbd.dKey, kbd.spaceKey, kbd.escapeKey, kbd.tabKey, kbd.enterKey };
                        for (int i = 0; i < keys.Length; i++) { bool down = keys[i].isPressed; if (down && !ilKeys[i]) Log("INPUT key down: " + names[i]); ilKeys[i] = down; }
                    }
                    if (t > ilNext) { ilNext = t + 3f; Log($"INPUT summary: mouseMoveFrames={ilMoves} scrollFrames={ilScrolls} leftDowns={ilLeftDown} rightDowns={ilRightDown} pos=({lastMouse.x:F0},{lastMouse.y:F0}) focused={Application.isFocused} devEnabled={(ms != null && ms.enabled)}"); }
                }
                catch (Exception e) { if (ilErr++ < 3) Log("INPUT ERR " + e.Message); }
            }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_UICLICK") == "1" && uiStep < 4 && t > cityAt + 10f + uiStep * 12f)
            {
                var step = uiStep++;
                try
                {
                    string[] steps = {
                        // 0: click the tutorial dialog's Continue button via elementFromPoint, pointer events and click()
                        "(function(){var b=[].slice.call(document.querySelectorAll('button,[role=button],div')).filter(function(e){return /^(Continue)$/i.test((e.innerText||'').trim())&&e.children.length<3});var t=b.length?b[0]:null;var tgt=null,info=null;if(t){var r=t.getBoundingClientRect();var x=r.x+r.width/2,y=r.y+r.height/2;tgt=document.elementFromPoint(x,y)||t;info=[Math.round(x),Math.round(y),String(tgt.className).slice(0,50),tgt.tagName];var o={bubbles:true,cancelable:true,clientX:x,clientY:y,view:window,pointerId:1,pointerType:'mouse',isPrimary:true,button:0,buttons:1};['pointerover','pointerenter','mouseover','mouseenter','pointerdown','mousedown'].forEach(function(n){tgt.dispatchEvent((n.indexOf('pointer')==0?new PointerEvent(n,o):new MouseEvent(n,o)))});o.buttons=0;['pointerup','mouseup'].forEach(function(n){tgt.dispatchEvent((n.indexOf('pointer')==0?new PointerEvent(n,o):new MouseEvent(n,o)))});tgt.click()}window.webkit.messageHandlers.cs2.postMessage({type:'ui-click-0',found:b.length,info:info})})();",
                        // 1: describe toolbar buttons that are visible now
                        "(function(){var els=[].slice.call(document.querySelectorAll('[class*=toolbar] button,[class*=toolbar] [role=button],[class*=toolbar] img')).slice(0,40);var cs=getComputedStyle(document.documentElement);window.webkit.messageHandlers.cs2.postMessage({type:'ui-click-1',fs:cs.fontSize,ts:cs.getPropertyValue('--toolbarScale'),fsc:cs.getPropertyValue('--fontScaleChange'),dpr:window.devicePixelRatio,iw:innerWidth,ih:innerHeight,tbs:cs.getPropertyValue('--toolbarButtonSize'),n:els.length,items:els.map(function(e){var r=e.getBoundingClientRect();return [e.tagName,String(e.className).slice(0,40),(e.getAttribute('src')||'').slice(0,60),Math.round(r.x),Math.round(r.y),Math.round(r.width),Math.round(r.height)]}),w:innerWidth,h:innerHeight})})();",
                        // 2: click the top-bar speed/pause controls (these send commands to the game), elementFromPoint + pointer events
                        "(function(){var cand=[].slice.call(document.querySelectorAll('button,[role=button]')).filter(function(e){var r=e.getBoundingClientRect();return r.width>8&&r.height>8&&r.y<120});var info=[];cand.slice(0,12).forEach(function(t){var r=t.getBoundingClientRect();info.push([String(t.className).slice(0,40),Math.round(r.x),Math.round(r.y),Math.round(r.width),Math.round(r.height),(t.innerText||'').trim().slice(0,12)])});var sel=cand.filter(function(e){return /speed|play|pause/i.test(String(e.className))});var t=sel.length?sel[0]:(cand.length?cand[0]:null);if(t){var r=t.getBoundingClientRect();var x=r.x+r.width/2,y=r.y+r.height/2;var tgt=document.elementFromPoint(x,y)||t;var o={bubbles:true,cancelable:true,clientX:x,clientY:y,view:window,pointerId:1,pointerType:'mouse',isPrimary:true,button:0,buttons:1};['pointerover','mouseover','pointerdown','mousedown'].forEach(function(n){tgt.dispatchEvent((n.indexOf('pointer')==0?new PointerEvent(n,o):new MouseEvent(n,o)))});o.buttons=0;['pointerup','mouseup'].forEach(function(n){tgt.dispatchEvent((n.indexOf('pointer')==0?new PointerEvent(n,o):new MouseEvent(n,o)))});tgt.click()}window.webkit.messageHandlers.cs2.postMessage({type:'ui-click-2',candidates:cand.length,info:info,clicked:t?String(t.className).slice(0,60):null})})();",
                        // 3: dump text after the clicks (tool/asset panels)
                        "(function(){window.webkit.messageHandlers.cs2.postMessage({type:'ui-click-3',n:document.querySelectorAll('*').length,text:(document.body.innerText||'').slice(0,500)})})();"
                    };
                    Log($"UICLICK step {step} sent ok={cs2_webkit_host_eval(steps[step])}");
                }
                catch (Exception e) { Log("UICLICK ERR " + e.Message); }
            }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_VIEWS") == "1" && (viewsDone == 0 && t > cityAt + 8f || viewsDone == 1 && t > cityAt + 30f)) { viewsDone++; try { DumpViews(); } catch (Exception e) { Log("VIEWS ERR " + e.Message); } }
            if (cityAt >= 0 && Environment.GetEnvironmentVariable("CS2_DRIVER_TOUR") == "1" && t > cityAt + 25f + tourIdx * 14f && tourIdx < 8)
            {
                try
                {
                    if (waterSpots == null)
                    {
                        waterSpots = new System.Collections.Generic.List<(float x, float z, float zoom)>();
                        var w0 = Unity.Entities.World.DefaultGameObjectInjectionWorld;
                        var ter = w0.GetExistingSystemManaged<Game.Simulation.TerrainSystem>();
                        var wat = w0.GetExistingSystemManaged<Game.Simulation.WaterSystem>();
                        var hd0 = ter.GetHeightData(true);
                        float sea = wat.SeaLevel; int below = 0, tot = 0; float minH = 1e9f, maxH = -1e9f;
                        for (float gx = -6500; gx <= 6500; gx += 650) for (float gz = -6500; gz <= 6500; gz += 650)
                        {
                            float h = Game.Simulation.TerrainUtils.SampleHeight(ref hd0, new Unity.Mathematics.float3(gx, 0, gz));
                            tot++; minH = Mathf.Min(minH, h); maxH = Mathf.Max(maxH, h);
                            if (h < sea - 40f) { below++; if (waterSpots.Count < 8 && (below % 25) == 1) { waterSpots.Add((gx, gz, 1200f)); } }
                        }
                        Log($"water scan: seaLevel={sea} samples={tot} belowSea={below} height range {minH}..{maxH} spots={waterSpots.Count}");
                    }
                    if (Environment.GetEnvironmentVariable("CS2_DRIVER_BLDG") == "1" && bldgSpots == null)
                    {
                        bldgSpots = new System.Collections.Generic.List<(float x, float y, float z)>();
                        var w1 = Unity.Entities.World.DefaultGameObjectInjectionWorld;
                        var q = w1.EntityManager.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Buildings.Building>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Transform>());
                        var tr = q.ToComponentDataArray<Game.Objects.Transform>(Unity.Collections.Allocator.Temp);
                        for (int bi = 0; bi < tr.Length && bldgSpots.Count < 8; bi += System.Math.Max(1, tr.Length / 8)) bldgSpots.Add((tr[bi].m_Position.x, tr[bi].m_Position.y, tr[bi].m_Position.z));
                        Log($"bldg scan: {tr.Length} buildings, spots={bldgSpots.Count} first={(bldgSpots.Count > 0 ? bldgSpots[0].ToString() : "-")}");
                        tr.Dispose();
                    }
                    if (bldgSpots != null && bldgSpots.Count > 0)
                    {
                        var bsp = bldgSpots[tourIdx % bldgSpots.Count];
                        var bcs = Unity.Entities.World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>().gamePlayController;
                        bcs.pivot = new Vector3(bsp.x, bsp.y, bsp.z); bcs.zoom = 120f;
                        Log($"tour {tourIdx}: BUILDING pivot=({bsp.x},{bsp.y},{bsp.z}) zoom=120");
                        tourIdx++; continue;
                    }
                    var spots = new (float x, float z, float zoom)[] { (0, 0, 400), (-5500, -5500, 600), (5500, -5500, 600), (5500, 5500, 600), (-5500, 5500, 600), (-6800, 0, 600), (6800, 0, 600), (0, 6800, 600) };
                    var cs = Unity.Entities.World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<Game.Rendering.CameraUpdateSystem>();
                    var sp = waterSpots.Count > 0 ? waterSpots[tourIdx % waterSpots.Count] : spots[tourIdx];
                    var c = cs.gamePlayController;
                    c.pivot = new Vector3(sp.x, waterSpots.Count > 0 ? 880f : 30f, sp.z); c.zoom = sp.zoom;
                    Log($"tour {tourIdx}: pivot=({sp.x},{sp.z}) zoom={sp.zoom}");
                }
                catch (Exception e) { Log("tour ERR " + e.Message); }
                tourIdx++;
            }
            if (cityAt >= 0 && t > report) { report = t + 10f; Counts(); }
            if (cityAt >= 0 && t > cityAt + float.Parse(Environment.GetEnvironmentVariable("CS2_DRIVER_STAY") ?? "30")) { Log("stop"); yield break; }
            if (!sent && Environment.GetEnvironmentVariable("CS2_DRIVER_LOADSAVE") is string saveName && menuAt >= 0 && t > menuAt + 8f)
            {
                sent = true;
                try { LoadSave(saveName); } catch (Exception e) { Log("LOADSAVE ERR " + e); }
            }
            if (!sent && direct && map != null && menuAt >= 0 && t > menuAt + 5f)
            {
                sent = true;
                var guid = new Colossal.Hash128(map.Substring(map.LastIndexOf('/') + 1));
                Log($"direct load {guid} t={t:F0}");
                Game.SceneFlow.GameManager.instance.Load(Game.GameMode.Game, Colossal.Serialization.Entities.Purpose.NewGame, guid);
            }
            if (!sent && map == null && Environment.GetEnvironmentVariable("CS2_DRIVER_CONTINUE") == "1" && menuAt >= 0 && t > menuAt + 10f)
            {
                sent = true;
                Log($"sent menu.continueGame ok={cs2_webkit_host_eval("window.engine.TriggerEvent('menu.continueGame');")} t={t:F0}");
            }
            if (cityAt >= 0 && !saveAsDone && Environment.GetEnvironmentVariable("CS2_DRIVER_SAVEAS") is string sva && t > cityAt + float.Parse(sva.Substring(sva.IndexOf('@') + 1)))
            {
                saveAsDone = true;
                var sn = sva.Substring(0, sva.IndexOf('@'));
                Log($"sent menu.saveGame '{sn}' ok={cs2_webkit_host_eval("window.engine.TriggerEvent('menu.saveGame','" + sn + "');")} t={t:F0}");
            }
            if (!sent && map != null && menuAt >= 0 && t > menuAt + 10f)
            {
                sent = true;
                // as the New Game screen does: subscribe to the map list first (GameManager looks the map up there)
                var ok = cs2_webkit_host_eval("window.engine.TriggerEvent('menu.maps.subscribe');window.engine.TriggerEvent('menu.newGame',{mapId:'" + map +
                    "',cityName:'PortTest',theme:'',options:{},gameMode:'Default'},false);");
                Log($"sent menu.newGame ok={ok} t={t:F0}");
                if (Environment.GetEnvironmentVariable("CS2_DRIVER_NOMOCK") == "1")
                {
                    var nm = "(function(){var e=window.engine;if(!e||e.__nm)return;e.__nm=1;var o=e._nativeTrigger;e._nativeTrigger=function(n,a){try{var st=String(new Error().stack||'');if(st.indexOf('TriggerEvent')>=0&&/\\.update(MapEntry)?$/.test(String(n))){window.__dropped=(window.__dropped||0)+1;return;}}catch(x){}return o.call(this,n,a);};window.webkit.messageHandlers.cs2.postMessage({type:'nomock2-installed'});})();";
                    Log($"NOMOCK eval ok={cs2_webkit_host_eval(nm)}");
                }
            }
            if (noGraphics || t < next || shot >= 60 || Environment.GetEnvironmentVariable("CS2_DRIVER_NOSHOT") == "1") continue;
            next = t + (cityAt >= 0 ? 8f : 20f);
            Progress();
            try
            {
                var tex = ScreenCapture.CaptureScreenshotAsTexture();
                var px = tex.GetPixels32();
                var colours = new System.Collections.Generic.HashSet<int>();
                long lum = 0; int n = 0, magenta = 0;
                for (int i = 0; i < px.Length; i += 101)
                {
                    var p = px[i]; n++;
                    colours.Add(p.r << 16 | p.g << 8 | p.b);
                    lum += (p.r + p.g + p.b) / 3;
                    if (p.r > 240 && p.b > 240 && p.g < 20) magenta++;
                }
                var cam = Camera.main;
                Log($"shot {shot} t={t:F0} mode={Game.SceneFlow.GameManager.instance.gameMode} city={(cityAt >= 0)} size={tex.width}x{tex.height} " +
                    $"meanLum={lum / n} colours={colours.Count} magenta={100 * magenta / n}% camera={(cam != null ? cam.transform.position.ToString("F0") : "none")} " +
                    $"pipeline={(UnityEngine.Rendering.RenderPipelineManager.currentPipeline?.GetType().Name ?? "NULL")}");
                File.WriteAllBytes(Path.Combine(dir, $"frame-{shot:D2}.png"), tex.EncodeToPNG());
                UnityEngine.Object.Destroy(tex);
            }
            catch (Exception e) { Log("shot ERR " + e.Message); }
            shot++;
        }
    }
}
