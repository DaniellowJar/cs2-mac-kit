using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cs2Mac
{
    // Per-pass GPU time (diagnostic). The patcher makes Core RP's ProfilingScope (ctor/Dispose: every RenderGraph pass)
    // and ProfilingSampler.Begin/End (HDRP's grouped regions) call in here. With CS2_GPU_PASSES=1 each begin/end becomes a
    // plugin event that timestamps the GPU (gputime.mm); every 2 s a "[cs2-gpu]" line lists ms per frame per scope.
    // Marks are only placed where no encoder can be open: the RenderGraph "ExecuteRenderGraph" scope, each RenderGraph pass
    // scope directly inside it, and sampler regions (RenderGraph runs those as their own empty BeginProfile/EndProfile passes).
    // A mark inside a pass's render function could fall inside a (parallel) render encoder and trip Metal's validation.
    // Off: one static bool test per scope.
    public static class GpuTimer
    {
        static readonly bool s_On = Environment.GetEnvironmentVariable("CS2_GPU_PASSES") == "1";
        static IntPtr s_Cb;
        static bool s_Started;
        static readonly Dictionary<string, int> s_Ids = new Dictionary<string, int>();
        static readonly Stack<(CommandBuffer, int)> s_Scopes = new Stack<(CommandBuffer, int)>();
        static bool s_InGraph, s_InProfilePass; static int s_GraphDepth;
        static readonly Dictionary<int, int> s_SamplerDepth = new Dictionary<int, int>();
        static int s_Depth;
        static float s_Last;
        static readonly int s_Main = System.Threading.Thread.CurrentThread.ManagedThreadId;
        static bool OnMain => System.Threading.Thread.CurrentThread.ManagedThreadId == s_Main;

        [DllImport("NVUnityPlugin")] static extern IntPtr CS2GT_GetCallback();
        [DllImport("NVUnityPlugin")] static extern void CS2GT_SetName(int id, string name);
        [DllImport("NVUnityPlugin")] static extern int CS2GT_Report(StringBuilder buf, int len);

        static bool Start()
        {
            if (s_Started) return s_Cb != IntPtr.Zero;
            s_Started = true;
            try
            {
                s_Cb = CS2GT_GetCallback();
                RenderPipelineManager.beginContextRendering += OnFrame;
                Debug.Log("[cs2-gpu] GPU pass timer on");
            }
            catch (Exception e) { Debug.LogWarning("[cs2-gpu] " + e.Message); s_Cb = IntPtr.Zero; }
            return s_Cb != IntPtr.Zero;
        }

        static int Id(string name)
        {
            if (string.IsNullOrEmpty(name)) name = "?";
            if (!s_Ids.TryGetValue(name, out var id)) { id = s_Ids.Count + 1; s_Ids[name] = id; CS2GT_SetName(id, name); }
            return id;
        }

        static readonly CommandBuffer s_FrameCmd = new CommandBuffer { name = "cs2-gpu frame" };
        static void OnFrame(ScriptableRenderContext ctx, List<Camera> cams)
        {
            s_FrameCmd.Clear(); s_FrameCmd.IssuePluginEventAndData(s_Cb, 0, IntPtr.Zero); Graphics.ExecuteCommandBuffer(s_FrameCmd);
            if (Time.realtimeSinceStartup - s_Last < 2f) return;
            s_Last = Time.realtimeSinceStartup;
            var sb = new StringBuilder(16384);
            if (CS2GT_Report(sb, sb.Capacity) > 0) Debug.Log("[cs2-gpu] " + sb);
        }

        static void Mark(CommandBuffer cmd, int id, bool end) => cmd.IssuePluginEventAndData(s_Cb, 0, (IntPtr)((id << 1) | (end ? 1 : 0)));

        // ProfilingScope(cmd, sampler) / Dispose()
        public static void ScopeBegin(CommandBuffer cmd, ProfilingSampler sampler)
        {
            if (!s_On || !OnMain) return;
            bool graph = !s_InGraph && sampler != null && sampler.name == "ExecuteRenderGraph";
            bool pass = s_InGraph && s_Depth == s_GraphDepth + 1;
            if (pass) s_InProfilePass = sampler == null;
            if (cmd == null || sampler == null || !(graph || pass) || !Start()) { s_Scopes.Push((null, 0)); s_Depth++; return; }
            if (graph) { s_InGraph = true; s_GraphDepth = s_Depth; }
            int id = Id(sampler.name); Mark(cmd, id, false); s_Scopes.Push((cmd, id)); s_Depth++;
        }

        public static void ScopeEnd()
        {
            if (!s_On || s_Scopes.Count == 0 || !OnMain) return;
            var (cmd, id) = s_Scopes.Pop(); s_Depth--;
            if (s_InGraph && s_Depth == s_GraphDepth) s_InGraph = false;
            if (s_InGraph && s_Depth == s_GraphDepth + 1) s_InProfilePass = false;
            if (cmd != null) Mark(cmd, id, true);
        }

        // ProfilingSampler.Begin(cmd) / End(cmd)
        public static void SamplerBegin(ProfilingSampler sampler, CommandBuffer cmd)
        {
            if (!s_On || cmd == null || sampler == null || !OnMain || !Start()) return;
            if (!(s_InProfilePass && s_Depth == s_GraphDepth + 2)) return;
            int id = Id("[" + sampler.name + "]");
            s_SamplerDepth[id] = s_SamplerDepth.TryGetValue(id, out var n) ? n + 1 : 1;
            Mark(cmd, id, false);
        }

        public static void SamplerEnd(ProfilingSampler sampler, CommandBuffer cmd)
        {
            if (!s_On || cmd == null || sampler == null || s_Cb == IntPtr.Zero || !OnMain) return;
            if (!(s_InProfilePass && s_Depth == s_GraphDepth + 2)) return;
            int id = Id("[" + sampler.name + "]");
            if (!s_SamplerDepth.TryGetValue(id, out var n) || n == 0) return;
            s_SamplerDepth[id] = n - 1;
            Mark(cmd, id, true);
        }
    }
}
