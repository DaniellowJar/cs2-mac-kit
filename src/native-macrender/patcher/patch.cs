using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// MetalFX port of HDRP's temporal-upscaler (DLSS) path.
// usage: patch <origManagedDir> <Cs2Mac.dll> <outDir>
//  UnityEngine.NVIDIAModule.dll: NVUnityPlugin.Load/IsLoaded become managed (the native backend ships with the app);
//    GraphicsDevice.SetTexture passes native Metal textures through Cs2MetalFX.MetalFXBridge.
//  Unity.RenderPipelines.HighDefinition.Runtime.dll: DLSSPass.SetupFeature no longer requires an NVIDIA GPU vendor string.
var src = Path.GetFullPath(args[0]); var bridgePath = Path.GetFullPath(args[1]); var outDir = Path.GetFullPath(args[2]);
Directory.CreateDirectory(outDir);
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(src); resolver.AddSearchDirectory(Path.GetDirectoryName(bridgePath));
var rp = new ReaderParameters { InMemory = true, AssemblyResolver = resolver };

var nv = AssemblyDefinition.ReadAssembly(Path.Combine(src, "UnityEngine.NVIDIAModule.dll"), rp);
var mod = nv.MainModule;
var plugin = mod.Types.First(t => t.FullName == "UnityEngine.NVIDIA.NVUnityPlugin");
foreach (var m in plugin.Methods.Where(m => m.Name == "Load" || m.Name == "IsLoaded"))
{
    m.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
    var b = new MethodBody(m); var il = b.GetILProcessor();
    il.Append(Instruction.Create(OpCodes.Ldc_I4_1)); il.Append(Instruction.Create(OpCodes.Ret));
    m.Body = b; Console.WriteLine("managed: " + m.FullName);
}
var dev = mod.Types.First(t => t.FullName == "UnityEngine.NVIDIA.GraphicsDevice");
var setTex = dev.Methods.First(m => m.Name == "SetTexture");
var ctxType = mod.Types.First(t => t.FullName == "UnityEngine.NVIDIA.DLSSContext");
var slotGetter = ctxType.Methods.First(m => m.Name == "get_featureSlot");
var bridgeAsm = AssemblyDefinition.ReadAssembly(bridgePath, rp);
var bridgeSet = bridgeAsm.MainModule.Types.First(t => t.Name == "MetalFXBridge").Methods.First(m => m.Name == "SetTexture");
{
    var b = new MethodBody(setTex); var il = b.GetILProcessor();
    il.Append(Instruction.Create(OpCodes.Ldarg_1));
    il.Append(Instruction.Create(OpCodes.Ldarg_2));
    il.Append(Instruction.Create(OpCodes.Callvirt, slotGetter));
    il.Append(Instruction.Create(OpCodes.Ldarg_3));
    il.Append(Instruction.Create(OpCodes.Ldarg_S, setTex.Parameters[3]));
    il.Append(Instruction.Create(OpCodes.Ldarg_S, setTex.Parameters[4]));
    il.Append(Instruction.Create(OpCodes.Call, mod.ImportReference(bridgeSet)));
    il.Append(Instruction.Create(OpCodes.Ret));
    setTex.Body = b; Console.WriteLine("rewired: " + setTex.FullName);
}
nv.Write(Path.Combine(outDir, "UnityEngine.NVIDIAModule.dll"));

var hd = AssemblyDefinition.ReadAssembly(Path.Combine(src, "Unity.RenderPipelines.HighDefinition.Runtime.dll"), rp);
var dlss = hd.MainModule.Types.First(t => t.FullName == "UnityEngine.Rendering.HighDefinition.DLSSPass");
var setup = dlss.Methods.First(m => m.Name == "SetupFeature");
// Mac HDRP build compiles SetupFeature to "return false". New body:
//   if (!NVUnityPlugin.IsLoaded() || GraphicsDevice.version != 4) return false;
//   var d = GraphicsDevice.CreateGraphicsDevice(); return d != null && d.IsFeatureAvailable(GraphicsDeviceFeature.DLSS);
{
    var hm = hd.MainModule;
    var isLoaded = hm.ImportReference(plugin.Methods.First(m => m.Name == "IsLoaded"));
    var version = hm.ImportReference(dev.Methods.First(m => m.Name == "get_version"));
    var create = hm.ImportReference(dev.Methods.First(m => m.Name == "CreateGraphicsDevice" && m.Parameters.Count == 0));
    var avail = hm.ImportReference(dev.Methods.First(m => m.Name == "IsFeatureAvailable"));
    var b = new MethodBody(setup); var il = b.GetILProcessor();
    var fail = Instruction.Create(OpCodes.Ldc_I4_0); var failPop = Instruction.Create(OpCodes.Pop);
    il.Append(Instruction.Create(OpCodes.Call, isLoaded)); il.Append(Instruction.Create(OpCodes.Brfalse, fail));
    il.Append(Instruction.Create(OpCodes.Call, version)); il.Append(Instruction.Create(OpCodes.Ldc_I4_4)); il.Append(Instruction.Create(OpCodes.Bne_Un, fail));
    il.Append(Instruction.Create(OpCodes.Call, create)); il.Append(Instruction.Create(OpCodes.Dup)); il.Append(Instruction.Create(OpCodes.Brfalse, failPop));
    // available -> also relabel the option (Cs2MetalFX.MacUpscalerLabels.Start), then return true
    var labels = hm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "MacUpscalerLabels").Methods.First(m => m.Name == "Start"));
    il.Append(Instruction.Create(OpCodes.Ldc_I4_0)); il.Append(Instruction.Create(OpCodes.Callvirt, avail));
    il.Append(Instruction.Create(OpCodes.Dup)); var ret = Instruction.Create(OpCodes.Ret); il.Append(Instruction.Create(OpCodes.Brfalse, ret));
    il.Append(Instruction.Create(OpCodes.Call, labels)); il.Append(ret);
    il.Append(failPop); il.Append(fail); il.Append(Instruction.Create(OpCodes.Ret));
    setup.Body = b;
}
Console.WriteLine("SetupFeature implemented: " + setup.FullName);
hd.Write(Path.Combine(outDir, "Unity.RenderPipelines.HighDefinition.Runtime.dll"));

// Game.dll: every Options page build (Setting.GetPageData and overrides) ends with
//   Cs2Mac.SettingsHooks.OnPageData(result, this)   -> Mac options and future settings edits live in C#.
{
    var game = AssemblyDefinition.ReadAssembly(Path.Combine(src, "Game.dll"), rp);
    var gm = game.MainModule;
    var hook = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "SettingsHooks").Methods.First(m => m.Name == "OnPageData"));
    int n = 0;
    foreach (var t in gm.GetTypes())
        foreach (var m in t.Methods.Where(m => m.Name == "GetPageData" && m.HasBody && !m.IsStatic))
        {
            var il = m.Body.GetILProcessor();
            foreach (var ret in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                // turn "ret" into "dup" in place (branch targets stay valid), then ldarg.0; call hook; ret
                ret.OpCode = OpCodes.Dup; ret.Operand = null;
                var a = Instruction.Create(OpCodes.Ldarg_0); var c = Instruction.Create(OpCodes.Call, hook); var r = Instruction.Create(OpCodes.Ret);
                il.InsertAfter(ret, a); il.InsertAfter(a, c); il.InsertAfter(c, r);
            }
            n++; Console.WriteLine("settings hook: " + m.FullName);
        }
    if (n == 0) throw new Exception("no GetPageData found");
    // ScreenHelper.RebuildResolutions ends with Cs2Mac.SettingsHooks.OnResolutionsRebuilt()
    var rebuilt = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "SettingsHooks").Methods.First(m => m.Name == "OnResolutionsRebuilt"));
    var rr = gm.Types.First(t => t.FullName == "Game.Settings.ScreenHelper").Methods.First(m => m.Name == "RebuildResolutions");
    foreach (var ret in rr.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
    {
        ret.OpCode = OpCodes.Call; ret.Operand = rebuilt;
        rr.Body.GetILProcessor().InsertAfter(ret, Instruction.Create(OpCodes.Ret));
    }
    Console.WriteLine("resolutions hook: " + rr.FullName);
    // TerrainSystem.OnUpdate: "call DownSampleHeightMap()" -> "call Cs2Mac.PerfHooks.TerrainDownsample(this)" (same stack shape)
    var tds = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "PerfHooks").Methods.First(m => m.Name == "TerrainDownsample"));
    var tsys = gm.Types.First(t => t.FullName == "Game.Simulation.TerrainSystem");
    var tupd = tsys.Methods.First(m => m.Name == "OnUpdate");
    int nd = 0;
    foreach (var ins in tupd.Body.Instructions)
        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) && ins.Operand is MethodReference mr && mr.Name == "DownSampleHeightMap")
        { ins.OpCode = OpCodes.Call; ins.Operand = tds; nd++; }
    if (nd != 1) throw new Exception("TerrainSystem.OnUpdate: DownSampleHeightMap calls " + nd);
    Console.WriteLine("terrain downsample hook: " + tupd.FullName);
    // ManagedBatchSystem.CreateBatch: "if (shadowCastingMode != Off)" -> the mode first goes through
    // Cs2Mac.TreeShadows.Mode(mode, groupData.m_Mesh), which turns casting off for tree meshes
    var treeMode = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "TreeShadows").Methods.First(m => m.Name == "Mode"));
    var cb = gm.Types.First(t => t.FullName == "Game.Rendering.ManagedBatchSystem").Methods.First(m => m.Name == "CreateBatch");
    var code = cb.Body.Instructions;
    var store = code.First(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "m_ShadowCastingMode");
    var load = store.Previous.Previous;  // ldloc mode; conv.u1; stfld
    if (store.Previous.OpCode != OpCodes.Conv_U1) throw new Exception("CreateBatch: unexpected code before m_ShadowCastingMode");
    VariableDefinition Local(Instruction i) =>
        i.Operand as VariableDefinition ?? (i.OpCode == OpCodes.Ldloc_0 ? cb.Body.Variables[0] : i.OpCode == OpCodes.Ldloc_1 ? cb.Body.Variables[1]
        : i.OpCode == OpCodes.Ldloc_2 ? cb.Body.Variables[2] : i.OpCode == OpCodes.Ldloc_3 ? cb.Body.Variables[3] : null);
    var mode = Local(load) ?? throw new Exception("CreateBatch: shadow mode local not found: " + load);
    var test = code.Where(i => code.IndexOf(i) < code.IndexOf(store) && Local(i) == mode && i.Next != null && (i.Next.OpCode == OpCodes.Brfalse || i.Next.OpCode == OpCodes.Brfalse_S)).Last();
    var group = cb.Parameters.First(p => p.Name == "groupData");
    var meshF = gm.ImportReference(group.ParameterType.GetElementType().Resolve().Fields.First(f => f.Name == "m_Mesh"));
    {
        var il = cb.Body.GetILProcessor();
        // "test" stays in place (branch targets keep working): ldloc mode; ldarg group; ldfld m_Mesh; call; dup; stloc mode; brfalse
        var add = new[] { Instruction.Create(OpCodes.Ldarg, group), Instruction.Create(OpCodes.Ldfld, meshF), Instruction.Create(OpCodes.Call, treeMode),
                          Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Stloc, mode) };
        var at = test;
        foreach (var x in add) { il.InsertAfter(at, x); at = x; }
    }
    Console.WriteLine("tree shadow hook: " + cb.FullName);
    // ObjectMeshHelpers.CreateDefaultMesh/CreateDefaultBaseMesh: "ret" -> "call PerfHooks.DefaultMesh; ret" (Mesh in, Mesh out)
    var defHook = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "PerfHooks").Methods.First(m => m.Name == "DefaultMesh"));
    var omh = gm.GetTypes().First(t => t.FullName == "Game.Rendering.ObjectMeshHelpers");
    foreach (var dm in omh.Methods.Where(m => m.Name == "CreateDefaultMesh" || m.Name == "CreateDefaultBaseMesh"))
    {
        var il = dm.Body.GetILProcessor();
        foreach (var r in dm.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList()) il.InsertBefore(r, Instruction.Create(OpCodes.Call, defHook));
        Console.WriteLine("placeholder hook: " + dm.FullName);
    }
    // OutlinesWorldUIPass.DrawAfterDRSObjects: "callvirt DynamicResolutionHandler::GetCurrentScale" -> "call PerfHooks.DrsScale"
    var drsHook = gm.ImportReference(bridgeAsm.MainModule.Types.First(t => t.Name == "PerfHooks").Methods.First(m => m.Name == "DrsScale"));
    var owp = gm.GetTypes().First(t => t.Name == "OutlinesWorldUIPass").Methods.First(m => m.Name == "DrawAfterDRSObjects");
    var gcs = owp.Body.Instructions.First(i => (i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Call) && i.Operand is MethodReference mr && mr.Name == "GetCurrentScale");
    gcs.OpCode = OpCodes.Call; gcs.Operand = drsHook;
    Console.WriteLine("after-DRS scale hook: " + owp.FullName);
    game.Write(Path.Combine(outDir, "Game.dll"));
}

// Unity.RenderPipelines.Core.Runtime.dll: GPU pass timer hooks (Cs2Mac.GpuTimer; inert unless CS2_GPU_PASSES=1).
//   ProfilingScope(cmd, sampler) -> GpuTimer.ScopeBegin(cmd, sampler) first; ProfilingScope.Dispose -> GpuTimer.ScopeEnd() first
//   ProfilingSampler.Begin(cmd) / End(cmd) -> GpuTimer.SamplerBegin/End(this, cmd) first
{
    var core = AssemblyDefinition.ReadAssembly(Path.Combine(src, "Unity.RenderPipelines.Core.Runtime.dll"), rp);
    var cm = core.MainModule;
    var gt = bridgeAsm.MainModule.Types.First(t => t.Name == "GpuTimer");
    MethodReference G(string n) => cm.ImportReference(gt.Methods.First(m => m.Name == n));
    void Prepend(MethodDefinition m, params Instruction[] ins)
    {
        var il = m.Body.GetILProcessor(); var first = m.Body.Instructions[0];
        foreach (var i in ins) il.InsertBefore(first, i);
    }
    var scope = cm.Types.First(t => t.FullName == "UnityEngine.Rendering.ProfilingScope");
    foreach (var c in scope.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 2))
        Prepend(c, Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Ldarg_2), Instruction.Create(OpCodes.Call, G("ScopeBegin")));
    Prepend(scope.Methods.First(m => m.Name == "Dispose"), Instruction.Create(OpCodes.Call, G("ScopeEnd")));
    var smp = cm.Types.First(t => t.FullName == "UnityEngine.Rendering.ProfilingSampler");
    Prepend(smp.Methods.First(m => m.Name == "Begin" && m.Parameters.Count == 1), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Call, G("SamplerBegin")));
    Prepend(smp.Methods.First(m => m.Name == "End" && m.Parameters.Count == 1), Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_1), Instruction.Create(OpCodes.Call, G("SamplerEnd")));
    core.Write(Path.Combine(outDir, "Unity.RenderPipelines.Core.Runtime.dll"));
    Console.WriteLine("Core RP: GPU timer hooks");
}
