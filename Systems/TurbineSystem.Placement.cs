using System.Collections.Generic;
using System.Diagnostics;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        internal sealed partial class PlacementWind
        {
            private readonly List<(ArchetypeChunk Chunk, uint Order, uint Position, uint Prefab, uint Building, uint Upgrades)>
                m_FarmChunks = new();
            private readonly WindFarmSnapshot<Entity, (Entity Entity, Entity Prefab, float3 Position, int Production,
                bool Active, float Rated, float BaseRated, float HeightScale, (float Height, float Diameter) Dimensions)> m_FarmInputs = new();
            internal uint FarmRevision => m_FarmInputs.Revision;
            private bool? m_FarmG45;
            private bool m_FarmRatingsChanged;
            private IEnumerator<int> m_FarmRead;

            internal void InvalidateFarmRatings()
            {
                m_FarmRatingsChanged = true;
                m_ClimatePreparedFrame = -1;
            }

            internal void Clear()
            {
                m_FarmChunks.Clear();
                m_FarmRead?.Dispose();
                m_FarmRead = null;
                m_FarmG45 = null;
                m_FarmRatingsChanged = false;
                m_FarmInputs.Clear();
            }

            private void CheckFarmRevision(TurbineSystem turbines, bool g45, long deadline)
            {
                bool force = m_FarmRatingsChanged || m_FarmG45 != g45;
                if (force)
                {
                    m_FarmRead?.Dispose();
                    m_FarmRead = null;
                    m_FarmG45 = g45;
                    m_FarmRatingsChanged = false;
                }
                if (m_FarmRead == null && (CheckFarmChunks(turbines) || force))
                    m_FarmRead = ReadFarmInputs(turbines, g45);
                if (m_FarmRead != null && Stopwatch.GetTimestamp() < deadline)
                    turbines.EntityManager.CompleteDependencyBeforeRO<Building>();
                while (m_FarmRead != null && Stopwatch.GetTimestamp() < deadline)
                {
                    if (m_FarmRead.MoveNext())
                        continue;
                    m_FarmRead.Dispose();
                    m_FarmRead = null;
                }
            }

            private bool CheckFarmChunks(TurbineSystem turbines)
            {
                // Inspect placements and upgrades, plus on/off changes for the active farm.
                var entities = turbines.EntityManager;
                turbines.m_Turbines.CompleteDependency();
                entities.CompleteDependencyBeforeRO<InstalledUpgrade>();
                var transforms = turbines.GetComponentTypeHandle<Transform>(true);
                var prefabs = turbines.GetComponentTypeHandle<PrefabRef>(true);
                var buildings = turbines.GetComponentTypeHandle<Building>(true);
                var upgrades = turbines.GetBufferTypeHandle<InstalledUpgrade>(true);
                using var chunks = turbines.m_Turbines.ToArchetypeChunkArray(Allocator.Temp);
                bool changed = chunks.Length != m_FarmChunks.Count;
                for (int i = 0; i < chunks.Length; i++)
                {
                    var chunk = chunks[i];
                    var versions = (chunk, chunk.GetOrderVersion(), chunk.GetChangeVersion(ref transforms),
                        chunk.GetChangeVersion(ref prefabs), m_UseInstalledFarm ? 0u : chunk.GetChangeVersion(ref buildings),
                        chunk.Has(ref upgrades) ? chunk.GetChangeVersion(ref upgrades) : 0);
                    if (i == m_FarmChunks.Count)
                        m_FarmChunks.Add(versions);
                    else if (!m_FarmChunks[i].Equals(versions))
                    {
                        changed = true;
                        m_FarmChunks[i] = versions;
                    }
                }
                m_FarmChunks.RemoveRange(chunks.Length, m_FarmChunks.Count - chunks.Length);
                return changed;
            }

            private IEnumerator<int> ReadFarmInputs(TurbineSystem turbines, bool g45)
            {
                // A writer can touch a chunk without changing its wake inputs.
                var entities = turbines.EntityManager;
                m_FarmInputs.Begin();
                using var real = turbines.m_Turbines.ToEntityArray(Allocator.Persistent);
                foreach (var entity in real)
                {
                    yield return 0;
                    if (!entities.Exists(entity) || !turbines.m_Turbines.MatchesIgnoreFilter(entity) ||
                        ((g45 || m_UseInstalledFarm) && entities.HasComponent<Game.Objects.UnderConstruction>(entity)) ||
                        (m_UseInstalledFarm && entities.HasComponent<Destroyed>(entity)))
                        continue;
                    if (turbines.TryReadWindSite(entity, default, local: true, out var site) && site.Rated > 0f &&
                        math.all(math.isfinite(site.Position)))
                    {
                        var dimensions = turbines.WakeDimensions(entity, site.Prefab);
                        float scale = turbines.AnnualSourceHeightScale(entity, site.Prefab, heightEnabled: true, g45: g45);
                        m_FarmInputs.Read(entity, (entity, site.Prefab, site.Position, site.Production, m_UseInstalledFarm || site.Active,
                            site.Rated, site.BaseRated, scale, dimensions));
                    }
                }
                m_FarmInputs.Publish();
            }
        }
    }
}
