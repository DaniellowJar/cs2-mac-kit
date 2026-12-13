using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cs2Mac
{
    // Called from UnityEngine.NVIDIAModule GraphicsDevice.SetTexture (patched): hands the upscaler the Metal texture
    // behind each Unity texture, in command-buffer order. The pointer is looked up on every call: render-graph
    // textures are recycled, and a cached pointer can outlive its texture (crash in run mfx-arm2).
    public static class MetalFXBridge
    {
        [DllImport("NVUnityPlugin")] private static extern IntPtr NVUP_GetSetTextureEventCallback();
        private static IntPtr s_Callback;

        public static void SetTexture(CommandBuffer cmd, uint featureSlot, int textureSlot, Texture texture, bool clearTable)
        {
            if (texture == null) return;
            if (s_Callback == IntPtr.Zero) s_Callback = NVUP_GetSetTextureEventCallback();
            IntPtr ptr = texture.GetNativeTexturePtr();
            int packed = (int)((featureSlot & 0xFFFF) << 16) | ((textureSlot & 0x7FFF) << 1) | (clearTable ? 1 : 0);
            cmd.IssuePluginEventAndData(s_Callback, packed, ptr);
        }
    }
}
