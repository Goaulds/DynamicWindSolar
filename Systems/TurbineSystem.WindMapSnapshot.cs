using System;
using Game.Buildings;
using Game.Objects;
using Game.Prefabs;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private EntityQuery m_NowSiteDependencies;

        // Burst rejects tuples in job containers because their layout is automatic.
        internal struct RotorUpgrade
        {
            internal Entity Prefab;
            internal float Offset;
        }

        internal struct WindMapSite : IComparable<WindMapSite>
        {
            internal WindSite Site;
            internal int2 Upgrades, Factors;

            public int CompareTo(WindMapSite other) => Site.Entity.Index.CompareTo(other.Site.Entity.Index);
        }

        internal JobHandle CaptureNowSites(Entity prefab, Entity original, bool shadow, NativeList<WindMapSite> sites,
            NativeList<RotorUpgrade> upgrades, NativeList<Efficiency> factors)
        {
            var entities = CaptureWindMapSites(out var query);
            var handle = JobHandle.CombineDependencies(query, m_NowSiteDependencies.GetDependency());
            try
            {
                handle = new CaptureNowSitesJob
                {
                    Entities = entities, Sites = sites, RotorUpgrades = upgrades, Factors = factors,
                    TargetPrefab = prefab, Original = original, Shadow = shadow,
                    Prefabs = GetComponentLookup<PrefabRef>(true), Transforms = GetComponentLookup<Transform>(true),
                    Power = GetComponentLookup<WindPoweredData>(true), Buildings = GetComponentLookup<Building>(true),
                    Construction = GetComponentLookup<UnderConstruction>(true),
                    Installed = GetBufferLookup<InstalledUpgrade>(true), Efficiency = GetBufferLookup<Efficiency>(true)
                }.Schedule(handle);
                m_NowSiteDependencies.AddDependency(handle);
                return entities.Dispose(handle);
            }
            catch
            {
                handle.Complete();
                entities.Dispose();
                throw;
            }
        }

        internal (float Height, float Diameter) WakeDimensions(Entity prefab, NativeArray<RotorUpgrade> upgrades)
        {
            foreach (var upgrade in upgrades)
            {
                var rotor = GetRotorGeometry(upgrade.Prefab);
                if (rotor.FromBone)
                    return (rotor.Hub + upgrade.Offset, rotor.Diameter);
            }
            return WakeDimensions(Entity.Null, prefab);
        }

        [BurstCompile]
        private struct CaptureNowSitesJob : IJob
        {
            [ReadOnly] public NativeList<Entity> Entities;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<Transform> Transforms;
            [ReadOnly] public ComponentLookup<WindPoweredData> Power;
            [ReadOnly] public ComponentLookup<Building> Buildings;
            [ReadOnly] public ComponentLookup<UnderConstruction> Construction;
            [ReadOnly] public BufferLookup<InstalledUpgrade> Installed;
            [ReadOnly] public BufferLookup<Efficiency> Efficiency;
            public NativeList<WindMapSite> Sites;
            public NativeList<RotorUpgrade> RotorUpgrades;
            public NativeList<Efficiency> Factors;
            public Entity TargetPrefab, Original;
            public bool Shadow;

            public void Execute()
            {
                Sites.Clear();
                RotorUpgrades.Clear();
                Factors.Clear();
                if (TargetPrefab != Entity.Null)
                {
                    var target = ReadSite(Original, TargetPrefab, combined: true);
                    target.Upgrades = ReadUpgrades(Original);
                    Sites.Add(target);
                }

                int firstSite = Sites.Length;
                foreach (var entity in Entities)
                {
                    var prefab = Prefabs[entity].m_Prefab;
                    if (entity == Original || Construction.HasComponent(entity) || !Power.HasComponent(prefab))
                        continue;
                    var data = ReadSite(entity, prefab, Shadow);
                    if (data.Site.Production <= 0 || !math.all(math.isfinite(data.Site.Position)))
                        continue;

                    data.Site.Active = !BuildingUtils.CheckOption(Buildings[entity], BuildingOption.Inactive);
                    if (Shadow && data.Site.Active && data.Site.Rated > 0f)
                    {
                        data.Upgrades = ReadUpgrades(entity);
                        int start = Factors.Length;
                        Factors.AddRange(Efficiency[entity].AsNativeArray());
                        data.Factors = new int2(start, Factors.Length - start);
                    }
                    Sites.Add(data);
                }
                // Highlighting may move an entity to another chunk. Keep shadow sampling order stable.
                Sites.AsArray().GetSubArray(firstSite, Sites.Length - firstSite).Sort();
            }

            private WindMapSite ReadSite(Entity entity, Entity prefab, bool combined)
            {
                var power = Power[prefab];
                var rating = power;
                if (combined && Installed.HasBuffer(entity) &&
                    UpgradeUtils.TryGetCombinedComponent(entity, out WindPoweredData upgraded, ref Prefabs, ref Power, ref Installed))
                    rating = upgraded;
                return new WindMapSite
                {
                    Site = new WindSite
                    {
                        Entity = entity, Prefab = prefab, Rated = rating.m_MaximumWind, BaseRated = power.m_MaximumWind,
                        Production = rating.m_Production,
                        Position = Transforms.HasComponent(entity) ? Transforms[entity].m_Position : default
                    }
                };
            }

            private int2 ReadUpgrades(Entity entity)
            {
                int start = RotorUpgrades.Length;
                if (Installed.HasBuffer(entity))
                {
                    foreach (var installed in Installed[entity])
                    {
                        Entity upgrade = installed.m_Upgrade;
                        if (!Prefabs.HasComponent(upgrade))
                            continue;
                        float offset = Transforms.HasComponent(upgrade) && Transforms.HasComponent(entity)
                            ? Transforms[upgrade].m_Position.y - Transforms[entity].m_Position.y : 0f;
                        RotorUpgrades.Add(new RotorUpgrade { Prefab = Prefabs[upgrade].m_Prefab, Offset = math.isfinite(offset) ? offset : 0f });
                    }
                }
                return new int2(start, RotorUpgrades.Length - start);
            }
        }
    }
}
