using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Cs2Mac
{
    // Cheap tree shadows. Drawing every leaf into the sun's shadow map was most of the cost of a forest (note 214). Trees
    // stop casting (Mode, called from the patched ManagedBatchSystem.CreateBatch), and per 128 m of ground one combined
    // mesh of crowns with gaps (cones for conifers) casts instead. It is only ever drawn into the shadow map, so the sun
    // direction, terrain and fading come from the normal shadows.
    public static class TreeShadows
    {
        public static bool Enabled;  // set from the Mac settings before any batch is built; changing it needs a restart
        static readonly bool s_EnvOff = Environment.GetEnvironmentVariable("CS2_MAC_TREESHADOWS") == "game";

        // ---- the game's trees stop casting ----
        static HashSet<Entity> s_TreeMeshes = new HashSet<Entity>();
        static EntityQuery s_Prefabs; static World s_PrefabWorld; static int s_PrefabCount = -1;
        static int s_Muted; static bool s_Broken;

        public static ShadowCastingMode Mode(ShadowCastingMode mode, Entity mesh)
        {
            try
            {
                if (s_Broken || mode == ShadowCastingMode.Off || s_EnvOff || !MacGraphicsSettings.Instance.SimpleTreeShadows) return mode;
                var world = World.DefaultGameObjectInjectionWorld;
                if (world == null) return mode;
                var em = world.EntityManager;
                if (s_PrefabWorld != world)
                {
                    s_Prefabs = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.TreeData>(), ComponentType.ReadOnly<Game.Prefabs.SubMesh>());
                    s_PrefabWorld = world; s_PrefabCount = -1;
                }
                int n = s_Prefabs.CalculateEntityCount();
                if (n != s_PrefabCount)
                {
                    s_PrefabCount = n; s_TreeMeshes.Clear();
                    using var arr = s_Prefabs.ToEntityArray(Allocator.Temp);
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var subs = em.GetBuffer<Game.Prefabs.SubMesh>(arr[i], true);
                        for (int k = 0; k < subs.Length; k++) s_TreeMeshes.Add(subs[k].m_SubMesh);
                    }
                    Debug.Log($"[cs2-mac] tree shadows: {n} tree prefabs, {s_TreeMeshes.Count} meshes");
                }
                if (!s_TreeMeshes.Contains(mesh)) return mode;
                Enabled = true;
                if (++s_Muted == 1) Debug.Log("[cs2-mac] tree shadows: leaf meshes no longer cast, simple crowns do");
                return ShadowCastingMode.Off;
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] tree shadows: " + e); return mode; }
        }

        // ---- the stand-in crowns ----
        const float kCell = 128f, kNear = 350f, kMaxRadius = 1200f;
        struct Rec { public float3 pos; public float yaw, height, radius; public bool conifer, crown; public int variant; }
        static readonly Dictionary<long, List<Rec>> s_Index = new Dictionary<long, List<Rec>>();
        static readonly Dictionary<long, uint> s_CellHash = new Dictionary<long, uint>();
        class Chunk { public GameObject go; public Mesh mesh; public uint hash; public bool near; }
        static readonly Dictionary<long, Chunk> s_Chunks = new Dictionary<long, Chunk>();
        static EntityQuery s_Trees; static World s_TreeWorld; static int s_TreeCount = -1; static uint s_TreeVersion;
        static float s_IndexT = -100f, s_FullT;
        static Material s_Material; static bool s_NoMaterial;

        static long Key(int x, int z) => ((long)x << 32) | (uint)z;

        public static void Tick()
        {
            if (s_Broken || !Enabled) return;
            try
            {
                var gm = Game.SceneFlow.GameManager.instance;
                var world = World.DefaultGameObjectInjectionWorld;
                if (world == null || gm == null || (gm.gameMode & Game.GameMode.GameOrEditor) == 0 || gm.isGameLoading) { Clear(); return; }
                var cam = Camera.main;
                if (cam == null || !Material()) return;
                Index(world);
                Stream(cam.transform.position, cam.transform.forward);
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] tree shadows: " + e); }
        }

        static bool Material()
        {
            if (s_Material != null) return true;
            if (s_NoMaterial) return false;
            Shader sh = Shader.Find("HDRP/Lit");
            if (sh == null)
                foreach (var s in Resources.FindObjectsOfTypeAll<Shader>())
                    if (s.name == "HDRP/Lit") { sh = s; break; }
            if (sh != null) s_Material = new Material(sh) { name = "cs2-mac tree shadow" };
            else if (GraphicsSettings.currentRenderPipeline?.defaultMaterial is Material d) s_Material = new Material(d) { name = "cs2-mac tree shadow" };
            if (s_Material == null || s_Material.FindPass("ShadowCaster") < 0)
            {
                s_NoMaterial = true; Debug.LogWarning("[cs2-mac] tree shadows: no shader with a shadow pass; trees have no shadows. CS2_MAC_TREESHADOWS=game restores them.");
                return false;
            }
            Debug.Log($"[cs2-mac] tree shadows: crowns drawn with {s_Material.shader.name}");
            return true;
        }

        static void Index(World world)
        {
            if (Time.realtimeSinceStartup - s_IndexT < 2f) return;
            s_IndexT = Time.realtimeSinceStartup;
            var em = world.EntityManager;
            if (s_TreeWorld != world)
            {
                s_Trees = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<Game.Prefabs.PrefabRef>() },
                    None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Tools.Hidden>() },
                });
                s_TreeWorld = world; s_TreeCount = -1;
            }
            int n = s_Trees.CalculateEntityCount();
            uint ver = (uint)em.GetComponentOrderVersion<Game.Objects.Tree>();
            // trees grow without any structural change: read them again once a minute
            if (n == s_TreeCount && ver == s_TreeVersion && Time.realtimeSinceStartup - s_FullT < 60f) return;
            s_TreeCount = n; s_TreeVersion = ver; s_FullT = Time.realtimeSinceStartup;
            s_Index.Clear(); s_CellHash.Clear();
            using var trees = s_Trees.ToComponentDataArray<Game.Objects.Tree>(Allocator.TempJob);
            using var transforms = s_Trees.ToComponentDataArray<Game.Objects.Transform>(Allocator.TempJob);
            using var prefabs = s_Trees.ToComponentDataArray<Game.Prefabs.PrefabRef>(Allocator.TempJob);
            var sizes = new Dictionary<Entity, float3>();
            for (int i = 0; i < trees.Length; i++)
            {
                var st = trees[i].m_State;
                if ((st & Game.Objects.TreeState.Stump) != 0) continue;
                var prefab = prefabs[i].m_Prefab;
                if (!sizes.TryGetValue(prefab, out var size))
                    sizes[prefab] = size = em.HasComponent<Game.Prefabs.ObjectGeometryData>(prefab) ? em.GetComponentData<Game.Prefabs.ObjectGeometryData>(prefab).m_Size : new float3(6f, 10f, 6f);
                bool dead = (st & Game.Objects.TreeState.Dead) != 0;
                float grow = dead ? 1f : (st & Game.Objects.TreeState.Elderly) != 0 ? 1.1f : (st & Game.Objects.TreeState.Adult) != 0 ? 1f
                           : (st & Game.Objects.TreeState.Teen) != 0 ? 0.65f : 0.35f;
                var p = transforms[i].m_Position; var q = transforms[i].m_Rotation;
                float radius = math.max(size.x, size.z) * 0.5f * grow, height = size.y * grow;
                var r = new Rec
                {
                    pos = p, yaw = math.atan2(2f * (q.value.w * q.value.y + q.value.x * q.value.z), 1f - 2f * (q.value.y * q.value.y + q.value.z * q.value.z)),
                    height = height, radius = radius, crown = !dead, conifer = height > 3.6f * radius, variant = i & 3,
                };
                long k = Key((int)math.floor(p.x / kCell), (int)math.floor(p.z / kCell));
                if (!s_Index.TryGetValue(k, out var list)) s_Index[k] = list = new List<Rec>();
                list.Add(r);
                s_CellHash.TryGetValue(k, out var h);
                s_CellHash[k] = h * 31u + math.hash(new float4(p, height));
            }
        }

        static readonly List<long> s_Drop = new List<long>();
        static readonly List<(float d, long k, bool near)> s_Want = new List<(float, long, bool)>();
        static void Stream(Vector3 eye, Vector3 forward)
        {
            // centre on the ground the camera looks at, so the radius is spent on what is visible
            float look = forward.y < -0.05f ? math.min(eye.y / -forward.y, 1500f) : 300f;
            var c = new float2(eye.x + forward.x * look * 0.6f, eye.z + forward.z * look * 0.6f);
            float radius = math.clamp(look * 1.6f, 500f, kMaxRadius);
            s_Want.Clear();
            int x0 = (int)math.floor((c.x - radius) / kCell), x1 = (int)math.floor((c.x + radius) / kCell);
            int z0 = (int)math.floor((c.y - radius) / kCell), z1 = (int)math.floor((c.y + radius) / kCell);
            for (int x = x0; x <= x1; x++)
                for (int z = z0; z <= z1; z++)
                {
                    long k = Key(x, z);
                    if (!s_Index.ContainsKey(k)) continue;
                    var mid = new float2((x + 0.5f) * kCell, (z + 0.5f) * kCell);
                    float d = math.distance(mid, c);
                    if (d > radius) continue;
                    float eyeDist = math.distance(new float3(mid.x, eye.y - look * math.max(0f, -forward.y), mid.y), (float3)eye);
                    s_Want.Add((d, k, eyeDist < kNear));
                }
            s_Want.Sort((a, b) => a.d.CompareTo(b.d));
            var keep = new HashSet<long>();
            int built = 0;
            foreach (var (_, k, near) in s_Want)
            {
                keep.Add(k);
                s_Chunks.TryGetValue(k, out var ch);
                if (ch != null && ch.hash == s_CellHash[k] && ch.near == near) continue;
                if (built >= 3) continue;  // a few per frame, no hitch
                built++;
                if (ch == null) s_Chunks[k] = ch = NewChunk();
                Build(ch.mesh, s_Index[k], near);
                ch.hash = s_CellHash[k]; ch.near = near;
            }
            s_Drop.Clear();
            foreach (var kv in s_Chunks) if (!keep.Contains(kv.Key)) s_Drop.Add(kv.Key);
            foreach (var k in s_Drop) { Destroy(s_Chunks[k]); s_Chunks.Remove(k); }
        }

        static Chunk NewChunk()
        {
            var go = new GameObject("cs2-mac tree shadows");
            var mesh = new Mesh { name = "cs2-mac tree shadows", indexFormat = IndexFormat.UInt32 };
            mesh.MarkDynamic();
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = s_Material; r.shadowCastingMode = ShadowCastingMode.ShadowsOnly; r.receiveShadows = false;
            r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            r.lightProbeUsage = LightProbeUsage.Off; r.reflectionProbeUsage = ReflectionProbeUsage.Off;
            UnityEngine.Object.DontDestroyOnLoad(go);
            return new Chunk { go = go, mesh = mesh };
        }

        static void Destroy(Chunk ch) { UnityEngine.Object.Destroy(ch.go); UnityEngine.Object.Destroy(ch.mesh); }

        static void Clear()
        {
            if (s_Chunks.Count == 0) return;
            foreach (var ch in s_Chunks.Values) Destroy(ch);
            s_Chunks.Clear(); s_TreeCount = -1; s_IndexT = -100f;
        }

        // ---- geometry ----
        static readonly List<Vector3> s_V = new List<Vector3>(), s_N = new List<Vector3>();
        static readonly List<int> s_I = new List<int>();
        static readonly float3[] kDir = { new float3(1, 0, 0), new float3(-1, 0, 0), new float3(0, 1, 0), new float3(0, -1, 0), new float3(0, 0, 1), new float3(0, 0, -1) };
        static readonly int[] kOct = { 2, 4, 0, 2, 0, 5, 2, 5, 1, 2, 1, 4, 3, 0, 4, 3, 5, 0, 3, 1, 5, 3, 4, 1 };
        // broadleaf clumps: offsets inside the unit crown ellipsoid; the gaps between them are the see-through spots
        static readonly float3[] kClumps =
        {
            new float3(0, 0, 0), new float3(0.62f, -0.1f, 0.1f), new float3(-0.55f, 0.05f, 0.35f), new float3(0.05f, 0.1f, -0.65f), new float3(-0.2f, -0.2f, 0.62f),
            new float3(0.35f, 0.55f, -0.15f), new float3(-0.35f, 0.5f, -0.25f), new float3(0.15f, -0.55f, -0.2f), new float3(-0.5f, -0.3f, -0.45f),
        };

        static void Octa(float3 at, float3 half, float yaw)
        {
            int b = s_V.Count;
            var rot = quaternion.RotateY(yaw);
            for (int i = 0; i < 6; i++) { s_V.Add(at + math.mul(rot, kDir[i] * half)); s_N.Add(math.mul(rot, kDir[i])); }
            for (int i = 0; i < kOct.Length; i++) s_I.Add(b + kOct[i]);
        }

        static void Build(Mesh mesh, List<Rec> trees, bool near)
        {
            s_V.Clear(); s_N.Clear(); s_I.Clear();
            foreach (var t in trees)
            {
                if (!t.crown) { Octa(t.pos + new float3(0, t.height * 0.4f, 0), new float3(t.radius * 0.1f, t.height * 0.4f, t.radius * 0.1f), t.yaw); continue; }
                if (!near)
                {
                    float half = t.height * (t.conifer ? 0.42f : 0.32f);
                    Octa(t.pos + new float3(0, t.height - half, 0), new float3(t.radius * 0.95f, half, t.radius * 0.95f), t.yaw);
                    continue;
                }
                Octa(t.pos + new float3(0, t.height * 0.25f, 0), new float3(t.radius * 0.09f, t.height * 0.25f, t.radius * 0.09f), t.yaw);  // trunk
                float yaw = t.yaw + t.variant * 1.7f;
                var rot = quaternion.RotateY(yaw);
                if (t.conifer)
                {
                    for (int i = 0; i < 7; i++)
                    {
                        float f = i / 6f;  // bottom to top
                        float rr = t.radius * math.lerp(0.95f, 0.18f, f);
                        var side = math.mul(rot, new float3(math.cos(i * 2.4f), 0, math.sin(i * 2.4f))) * rr * 0.22f;
                        Octa(t.pos + side + new float3(0, t.height * math.lerp(0.22f, 0.93f, f), 0), new float3(rr, t.height * 0.075f, rr), yaw + i);
                    }
                }
                else
                {
                    var centre = t.pos + new float3(0, t.height * 0.66f, 0);
                    var ext = new float3(t.radius * 0.82f, t.height * 0.3f, t.radius * 0.82f);
                    float clump = t.radius * 0.46f;
                    for (int i = 0; i < kClumps.Length; i++)
                        Octa(centre + math.mul(rot, kClumps[(i + t.variant) % kClumps.Length]) * ext, new float3(clump, clump * 0.85f, clump), yaw + i * 0.8f);
                }
            }
            mesh.Clear();
            mesh.SetVertices(s_V); mesh.SetNormals(s_N); mesh.SetTriangles(s_I, 0);
        }
    }
}
