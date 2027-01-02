using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private readonly struct RotorGeometry
        {
            internal readonly float Top;
            internal readonly float Hub;
            internal readonly float Diameter;
            internal readonly bool FromBone;

            internal RotorGeometry(float top, float hub, float diameter, bool fromBone)
            {
                Top = top;
                Hub = hub;
                Diameter = diameter;
                FromBone = fromBone;
            }
        }

        private readonly Dictionary<Entity, RotorGeometry> m_RotorGeometry = new Dictionary<Entity, RotorGeometry>();
        private readonly HashSet<Entity> m_RotorFallbackLogged = new HashSet<Entity>();

        internal static float EstimateRotorDiameter(float height) => math.clamp(0.65f * height, 5f, 250f);

        internal TerrainHeightData ReadWakeTerrain() => m_Terrain.GetHeightData();

        internal static float3 AtTerrain(float3 position, ref TerrainHeightData terrain)
        {
            if (!math.all(math.isfinite(position)))
                return position;
            float elevation = TerrainUtils.SampleHeight(ref terrain, position);
            if (math.isfinite(elevation))
                position.y = elevation;
            return position;
        }

        internal (float Height, float Diameter) WakeDimensions(Entity entity, Entity prefab)
        {
            if (TryReadReplacementRotor(entity, out var replacement, out float offset))
                return (replacement.Hub + offset, replacement.Diameter);

            var geometry = GetRotorGeometry(prefab);
            if (!geometry.FromBone && m_RotorFallbackLogged.Add(prefab))
                Mod.Log.Info($"Wind rotor geometry uses model bounds | {RotorPrefabName(prefab)}.");
            return (geometry.Hub, geometry.Diameter);
        }

        private float ReadSiteHeight(Entity entity, Entity prefab) =>
            TryReadReplacementRotor(entity, out var rotor, out float offset) ? rotor.Top + offset : ReadHubHeight(EntityManager, prefab);

        private bool TryReadReplacementRotor(Entity entity, out RotorGeometry replacement, out float offset)
        {
            if (entity != Entity.Null && EntityManager.HasBuffer<InstalledUpgrade>(entity))
            {
                foreach (var installed in EntityManager.GetBuffer<InstalledUpgrade>(entity, true))
                {
                    if (!EntityManager.HasComponent<PrefabRef>(installed.m_Upgrade))
                        continue;
                    var upgrade = EntityManager.GetComponentData<PrefabRef>(installed.m_Upgrade).m_Prefab;
                    replacement = GetRotorGeometry(upgrade);
                    if (!replacement.FromBone)
                        continue;

                    // Replacement meshes are relative to the installed upgrade, not the placement cursor.
                    offset = EntityManager.HasComponent<Transform>(installed.m_Upgrade) &&
                        EntityManager.HasComponent<Transform>(entity)
                        ? EntityManager.GetComponentData<Transform>(installed.m_Upgrade).m_Position.y -
                            EntityManager.GetComponentData<Transform>(entity).m_Position.y : 0f;
                    if (!math.isfinite(offset))
                        offset = 0f;
                    return true;
                }
            }
            replacement = default;
            offset = 0f;
            return false;
        }

        private string RotorPrefabName(Entity prefab) =>
            m_Prefabs.TryGetPrefab<PrefabBase>(prefab, out var asset) ? asset.name : prefab.ToString();

        private RotorGeometry GetRotorGeometry(Entity prefab)
        {
            if (m_RotorGeometry.TryGetValue(prefab, out var geometry))
                return geometry;

            EntityManager.CompleteDependencyBeforeRO<ObjectGeometryData>();
            EntityManager.CompleteDependencyBeforeRO<SubMesh>();
            EntityManager.CompleteDependencyBeforeRO<ProceduralBone>();
            EntityManager.CompleteDependencyBeforeRO<MeshData>();
            bool hasBounds = EntityManager.HasComponent<ObjectGeometryData>(prefab);
            var bounds = hasBounds ? EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Bounds : default;
            float top = hasBounds && math.isfinite(bounds.max.y) && bounds.max.y > 0f ? bounds.max.y : 80f;
            float width = hasBounds ? math.cmax(bounds.max.xz - bounds.min.xz) : 0f;
            float diameter = math.isfinite(width) && width > 0f ? math.clamp(width, top * 0.3f, top * 1.5f) : EstimateRotorDiameter(top);
            geometry = new RotorGeometry(top, top, math.clamp(diameter, 5f, 250f), false);
            if (EntityManager.HasBuffer<SubMesh>(prefab))
            {
                foreach (var subMesh in EntityManager.GetBuffer<SubMesh>(prefab, true))
                {
                    var mesh = subMesh.m_SubMesh;
                    if (!EntityManager.HasBuffer<ProceduralBone>(mesh))
                        continue;
                    var bones = EntityManager.GetBuffer<ProceduralBone>(mesh, true);
                    for (int i = 0; i < bones.Length; i++)
                    {
                        var bone = bones[i];
                        if (bone.m_Type != BoneType.WindTurbineRotation && !IsSwitchedRotorBone(mesh, i, bone.m_Type))
                            continue;
                        float hub = (subMesh.m_Position + math.rotate(subMesh.m_Rotation, bone.m_ObjectPosition)).y;
                        if (!math.isfinite(hub))
                            continue;

                        float meshTop = float.NaN, meshWidth = 0f;
                        if (EntityManager.HasComponent<MeshData>(mesh))
                        {
                            var meshBounds = EntityManager.GetComponentData<MeshData>(mesh).m_Bounds;
                            float3 center = subMesh.m_Position + math.rotate(subMesh.m_Rotation, (meshBounds.min + meshBounds.max) * 0.5f);
                            float3 half = (meshBounds.max - meshBounds.min) * 0.5f;
                            float3 extent = math.abs(math.rotate(subMesh.m_Rotation, new float3(half.x, 0f, 0f))) +
                                math.abs(math.rotate(subMesh.m_Rotation, new float3(0f, half.y, 0f))) +
                                math.abs(math.rotate(subMesh.m_Rotation, new float3(0f, 0f, half.z)));
                            meshTop = center.y + extent.y;
                            meshWidth = 2f * math.cmax(extent.xz);
                        }

                        // A vertical blade tip should agree with the horizontal rotor span.
                        float span = math.isfinite(meshWidth) && meshWidth >= 5f ? meshWidth : width;
                        bool knownSpan = math.isfinite(span) && span >= 5f;
                        float modelTop = hasBounds && math.isfinite(bounds.max.y) ? bounds.max.y : meshTop;
                        float radius = modelTop - hub;
                        if (!PlausibleRadius(radius, span, knownSpan))
                            radius = meshTop - hub;
                        float rotor = PlausibleRadius(radius, span, knownSpan) ? 2f * radius :
                            knownSpan ? span : geometry.Diameter;
                        rotor = math.clamp(rotor, 5f, 250f);
                        if (!geometry.FromBone || rotor > geometry.Diameter)
                            geometry = new RotorGeometry(math.isfinite(modelTop) ? modelTop : top, hub, rotor, true);
                    }
                }
            }
            m_RotorGeometry.Add(prefab, geometry);
            return geometry;
        }

        private static bool PlausibleRadius(float radius, float span, bool knownSpan) =>
            math.isfinite(radius) && radius >= 2.5f && (!knownSpan || (radius >= 0.3f * span && radius <= 0.8f * span));

#if TESTCONTROL
        internal void LogRotorGeometry(Settings settings)
        {
            WindFarm.CheckRotorOverlap();
            using var prefabs = ReadTurbinePrefabs();
            var models = new List<(Entity Prefab, RotorGeometry Geometry)>();
            foreach (var prefab in prefabs)
            {
                if (EntityManager.GetComponentData<WindPoweredData>(prefab).m_Production <= 0)
                    continue;
                var geometry = GetRotorGeometry(prefab);
                if (!geometry.FromBone)
                    m_RotorFallbackLogged.Add(prefab);
                Mod.Log.Info(FormattableString.Invariant(
                    $"Wind rotor | {RotorPrefabName(prefab)}, model top={geometry.Top:F1} m, hub={geometry.Hub:F1} m, rotor diameter={geometry.Diameter:F1} m, source={(geometry.FromBone ? "bone" : "fallback")}."));
                models.Add((prefab, geometry));
            }
            var sizes = new (Entity Prefab, RotorGeometry Geometry)[3];
            float[] tops = { 32f, 75f, 145f };
            for (int i = 0; i < sizes.Length; i++)
            {
                if (models.Count == 0)
                    return;
                int best = 0;
                for (int j = 1; j < models.Count; j++)
                    if (math.abs(models[j].Geometry.Top - tops[i]) < math.abs(models[best].Geometry.Top - tops[i]))
                        best = j;
                sizes[i] = models[best];
                models.RemoveAt(best);
            }

            Mod.Log.Info($"Wind wake output loss (%) | 5 source diameters, flat ground, 60% of receiver rated wind, " +
                $"strength={settings.WindShadowStrength}% | receivers: {string.Join(", ", Array.ConvertAll(sizes, x => RotorPrefabName(x.Prefab)))}.");
            var direction = new float2(0f, 1f);
            bool boost = PowerBoostEnabled(settings);
            var farm = new WindFarm();
            farm.Begin(WindFarm.UsesG45(settings));
            float baseline = TurbineWind.FractionAt(0.6f, 1f, 0f, 1f, boost);
            foreach (var (prefab, geometry) in sizes)
            {
                var source = new WindFarm.Site(prefab, default, (geometry.Hub, geometry.Diameter), direction, 0f);
                var losses = new string[sizes.Length];
                for (int i = 0; i < sizes.Length; i++)
                {
                    var target = sizes[i].Geometry;
                    var receiver = new WindFarm.Site(sizes[i].Prefab, new float3(0f, 0f, 5f * geometry.Diameter),
                        (target.Hub, target.Diameter), direction, 0f);
                    float wake = farm.PairDeficit(source, receiver, 0f);
                    float deficit = WindFarm.CombineDeficits(wake * wake, WindFarm.Strength(settings));
                    float loss = 100f * (1f - new TurbineWind(0.6f, deficit, 0f, 1f, boost, farm.G45).Fraction(1f) / baseline);
                    losses[i] = FormattableString.Invariant($"{loss:F1}");
                }
                Mod.Log.Info($"Wind wake | {RotorPrefabName(prefab)}: {string.Join(" | ", losses)}");
            }
        }
#endif
    }
}
