using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Colossal.IO.AssetDatabase;
using UnityEngine;

namespace Cs2Mac
{
    // The Mac UI host (WebKit) serves the UI's own files from disk; game assets (map previews, asset thumbnails:
    // assetdb://game/...) live in the game's AssetDatabase. The host queues those requests; here they are answered each
    // frame the way the game's DefaultResourceHandler resolves them (AssetDatabase.global.GetAsset(uri)), as PNG bytes.
    public static class UIAssets
    {
        [DllImport("cohtml_Unity3DPlugin")] static extern int cs2ui_next_request(byte[] buf, int cap);
        [DllImport("cohtml_Unity3DPlugin")] static extern void cs2ui_respond(int id, byte[] data, int len, string mime);
        static readonly byte[] s_Buf = new byte[4096];
        static bool s_Broken; static int s_Served, s_Failed, s_DumpN;
        static readonly bool s_FlipRegion = Environment.GetEnvironmentVariable("CS2_MAC_THUMB_FLIP") == "1";
        static readonly string s_Dump = Environment.GetEnvironmentVariable("CS2_MAC_UIASSET_DUMP");  // diagnostics: write served PNGs here

        public static void Poll()
        {
            if (s_Broken) return;
            try
            {
                for (int i = 0; i < 16; i++)
                {
                    int id = cs2ui_next_request(s_Buf, s_Buf.Length);
                    if (id == 0) break;
                    int n = Array.IndexOf(s_Buf, (byte)0); string url = Encoding.UTF8.GetString(s_Buf, 0, n < 0 ? s_Buf.Length : n);
                    byte[] data = null; string mime = "image/png";
                    try { data = Resolve(url, ref mime); }
                    catch (Exception e) { Debug.LogWarning($"[cs2-mac] UI asset {url}: {e.Message}"); }
                    cs2ui_respond(id, data, data?.Length ?? 0, mime);
                    if (data != null) s_Served++; else s_Failed++;
                    if (s_Served + s_Failed <= 20 || (s_Served + s_Failed) % 100 == 0)
                        Debug.Log($"[cs2-mac] UI asset {(data != null ? $"{data.Length} bytes" : "not found")}: {url}");
                }
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] UI assets: " + e.Message); }
        }

        static byte[] Resolve(string url, ref string mime)
        {
            if (url.StartsWith("thumbnail://", StringComparison.OrdinalIgnoreCase))
            {
                var t = Thumbnail(url);
                if (t != null && s_Dump != null) try { File.WriteAllBytes(Path.Combine(s_Dump, (s_DumpN++) + "_" + Path.GetFileName(url.Split('?')[0]) + ".png"), t); } catch (Exception) { }
                return t;
            }
            var asset = AssetDatabase.global.GetAsset(new Uri(url));
            if (asset is TextureAsset ta)
            {
                var tex = ta.Load(0);
                var png = tex != null ? EncodePng(tex) : null;
                if (png != null && s_Dump != null)
                {
                    try { File.WriteAllBytes(Path.Combine(s_Dump, (s_DumpN++) + "_" + Path.GetFileName(url.Split('?')[0]) + ".png"), png);
                          Debug.Log($"[cs2-mac] UI asset dump {s_DumpN - 1}: {tex.width}x{tex.height} {tex.graphicsFormat} {url}"); } catch (Exception) { }
                }
                return png;
            }
            if (asset is FileAsset fa)
            {
                using var st = fa.GetReadStream(); using var ms = new MemoryStream(); st.CopyTo(ms);
                var ext = Path.GetExtension(url.Split('?')[0]).ToLowerInvariant();
                mime = ext == ".svg" ? "image/svg+xml" : ext == ".png" ? "image/png" : ext == ".jpg" || ext == ".jpeg" ? "image/jpeg" : "application/octet-stream";
                return ms.ToArray();
            }
            return null;
        }

        // thumbnail://ThumbnailCamera/<PrefabType>/<name>[/<hash>]?width=W&height=H (building/asset menu icons): the game's
        // GameUIResourceHandler.TryThumbnailRequestAsync answers these from ThumbnailCache (prebaked atlas regions). The Mac
        // host had no handler for the scheme, so every asset-menu icon was empty and locked ones showed as black boxes.
        static readonly Type s_HashType = typeof(Colossal.Hash128);
        static byte[] Thumbnail(string url)
        {
            var cache = Game.SceneFlow.GameManager.instance?.thumbnailCache;
            if (cache == null) return null;
            var u = new Uri(url);
            int w = 0, h = 0;
            foreach (var kv in u.Query.TrimStart('?').Split('&'))
            {
                var p = kv.Split('='); if (p.Length != 2) continue;
                if (p[0] == "width") int.TryParse(p[1], out w); else if (p[0] == "height") int.TryParse(p[1], out h);
            }
            var parts = u.AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 2 || parts.Length > 3) return null;
            Colossal.Hash128 hash = default;
            if (parts.Length > 2 && !Colossal.Hash128.TryParse(Uri.UnescapeDataString(parts[2]), out hash)) return null;
            var ps = Unity.Entities.World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>();
            if (ps == null || !ps.TryGetPrefab(new Game.Prefabs.PrefabID(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]), hash), out var prefab)) return null;
            var info = cache.GetThumbnail(prefab, w, h);
            if (info == null || info.status != Game.UI.Thumbnails.ThumbnailCache.Status.Ready) return null;
            var tex = info.atlasFrame?.texture;
            return tex != null ? EncodePng(tex, info.region) : null;
        }

        static byte[] EncodePng(Texture tex) => EncodePng(tex, new Rect(0, 0, tex.width, tex.height));

        // region: pixels of tex, origin at its bottom-left (Unity texture space)
        static byte[] EncodePng(Texture tex, Rect region)
        {
            int w = Mathf.Max(1, (int)region.width), h = Mathf.Max(1, (int)region.height);
            bool whole = region.x == 0 && region.y == 0 && w == tex.width && h == tex.height;
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            try
            {
                if (whole) Graphics.Blit(tex, rt);
                else Graphics.Blit(tex, rt, new Vector2(region.width / tex.width, region.height / tex.height), new Vector2(region.x / tex.width, (s_FlipRegion ? tex.height - region.y - region.height : region.y) / tex.height));
                RenderTexture.active = rt;
                var t2 = new Texture2D(w, h, TextureFormat.RGBA32, false);
                t2.ReadPixels(new Rect(0, 0, w, h), 0, 0); t2.Apply(false);
                var png = t2.EncodeToPNG();
                UnityEngine.Object.Destroy(t2);
                return png;
            }
            finally { RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt); }
        }
    }
}
