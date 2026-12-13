using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace Cs2Mac
{
    // Trees have one full leaf mesh (4k-21k triangles) and then a 6-triangle impostor card, nothing in between (note 214).
    // Every tree up to the impostor distance draws all its leaves in the depth prepass, the G-buffer and each shadow cascade,
    // which made a close forest cost ~50 ms. This raises the tree meshes' own LOD bias, so the impostor takes over closer
    // (bias 0.5 ~ 0.71x the distance, the game's "level of detail" 0.7 -> 0.5 for trees only). Buildings and props keep the
    // game's distances. The batch system reads MeshData when a mesh's batch group is first built, so this runs once per mesh,
    // in the main menu, long before a city creates tree batches (prefabs are created at boot).
    public static class TreeLod
    {
        static readonly HashSet<Entity> s_Done = new HashSet<Entity>();
        static World s_World; static EntityQuery s_Query; static int s_Count = -1; static float s_T = -100f; static bool s_Broken;
        static float s_Applied;

        public static void Tick()
        {
            if (s_Broken) return;
            try
            {
                float bias = MacGraphicsSettings.Instance.TreeLodBias;
                if (bias <= 0f || Time.realtimeSinceStartup - s_T < 1f) return;
                s_T = Time.realtimeSinceStartup;
                var world = World.DefaultGameObjectInjectionWorld;
                if (world == null) return;
                var em = world.EntityManager;
                if (s_World != world)
                {
                    s_Query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.TreeData>(), ComponentType.ReadOnly<Game.Prefabs.SubMesh>());
                    s_World = world; s_Count = -1; s_Done.Clear();
                }
                int n = s_Query.CalculateEntityCount();
                if (n == s_Count) return;
                int changed = 0, late = 0, waiting = 0;
                using (var prefabs = s_Query.ToEntityArray(Allocator.Temp))
                    foreach (var p in prefabs)
                    {
                        var subs = em.GetBuffer<Game.Prefabs.SubMesh>(p, true);
                        for (int k = 0; k < subs.Length; k++)
                        {
                            var m = subs[k].m_SubMesh;
                            if (m == Entity.Null || s_Done.Contains(m) || !em.HasComponent<Game.Prefabs.MeshData>(m)) continue;
                            if (!em.HasBuffer<Game.Prefabs.LodMesh>(m) || em.GetBuffer<Game.Prefabs.LodMesh>(m, true).Length == 0) { s_Done.Add(m); continue; }
                            var md = em.GetComponentData<Game.Prefabs.MeshData>(m);
                            // MeshSystem fills MeshData (and overwrites m_LodBias) when the prefab is created: wait for that
                            if (md.m_IndexCount == 0 || em.HasComponent<Game.Common.Created>(m)) { waiting++; continue; }
                            if (em.HasBuffer<Game.Prefabs.BatchGroup>(m) && em.GetBuffer<Game.Prefabs.BatchGroup>(m, true).Length > 0) late++;
                            md.m_LodBias += bias;
                            em.SetComponentData(m, md);
                            s_Done.Add(m); changed++;
                        }
                    }
                if (waiting == 0) s_Count = n;
                s_Applied = bias;
                if (changed > 0)
                    Debug.Log($"[cs2-mac] tree detail: impostor distance bias +{bias:F2} on {changed} tree meshes ({n} tree prefabs, {late} already drawn, {waiting} not ready)");
            }
            catch (Exception e) { s_Broken = true; Debug.LogWarning("[cs2-mac] tree detail: " + e); }
        }
    }
}
