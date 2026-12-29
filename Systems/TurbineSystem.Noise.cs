using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private const float NoiseSteps = 50f;

        private sealed class NoiseModifier
        {
            public float Original;
            public float Written;
            public bool Foreign;
        }

        private readonly Dictionary<Entity, NoiseModifier> m_NoiseModifiers = new Dictionary<Entity, NoiseModifier>();
        private readonly List<Entity> m_ReleasedNoiseModifiers = new List<Entity>();
        private readonly HashSet<Entity> m_MissingNoiseModels = new HashSet<Entity>();

        private bool m_NoiseFailed;

        internal bool NoiseEnabled(Settings settings) => settings?.WindDependentNoise == true && !m_NoiseFailed;

        internal float ReadNoiseFactor(Entity entity) =>
            math.max(0f, 1f + EntityManager.GetComponentData<PollutionEmitModifier>(entity).m_NoisePollutionModifier);

        private void UpdateTurbineNoise(WindSite site, float wind, StormState storm)
        {
            var entity = site.Entity;
            try
            {
                m_NoiseModifiers.TryGetValue(entity, out var owned);
                if (site.Production <= 0 || EntityManager.HasComponent<Destroyed>(entity) ||
                    EntityManager.HasComponent<Game.Objects.UnderConstruction>(entity))
                {
                    if (owned != null)
                    {
                        RestoreNoiseModifier(entity, owned);
                        m_NoiseModifiers.Remove(entity);
                    }
                    return;
                }
                if (!EntityManager.HasComponent<PollutionEmitModifier>(entity))
                {
                    m_NoiseModifiers.Remove(entity);
                    if (m_MissingNoiseModels.Add(site.Prefab))
                        Mod.Log.Info($"Wind-dependent noise unavailable | {RotorPrefabName(site.Prefab)} has no pollution modifier.");
                    return;
                }

                var modifier = EntityManager.GetComponentData<PollutionEmitModifier>(entity);
                float current = modifier.m_NoisePollutionModifier;
                if (owned != null && (owned.Foreign || current != owned.Written))
                {
                    owned.Foreign = true;
                    return;
                }
                if (!math.isfinite(current))
                    return;

                float original = owned?.Original ?? current;
                if (original <= -1f)
                    return;

                float factor = 1f;
                if (!site.Active || storm.Stopped || storm.Factor <= 0f || wind == 0f ||
                    ForecastSystem.ReadEfficiency(EntityManager, entity, inactive: false, this) == 0f)
                    factor = 0f;
                else if (math.isfinite(wind) && math.isfinite(site.Rated) && site.Rated > 0f)
                    // Nearly still rotors are silent. A quarter of the rated wind is about cut-in speed.
                    factor = math.saturate(4f * wind / site.Rated) * math.lerp(0.30f, 1f, math.smoothstep(0f, site.Rated, wind)) * storm.Factor;

                factor = math.round(factor * NoiseSteps) / NoiseSteps;
                // Keep any pre-existing reduction, and cap the noise at the base building's full noise.
                float baseline = math.min(0f, original);
                float target = math.lerp(-1f, baseline, factor);
                if (target == current)
                    return;

                if (owned == null)
                    m_NoiseModifiers.Add(entity, owned = new NoiseModifier { Original = original, Written = current });
                modifier.m_NoisePollutionModifier = target;
                EntityManager.SetComponentData(entity, modifier);
                owned.Written = target;
            }
            catch (Exception e)
            {
                DisableNoise(e);
            }
        }

        private void RestoreNoiseModifier(Entity entity, NoiseModifier owned)
        {
            if (!EntityManager.HasComponent<PollutionEmitModifier>(entity))
                return;

            var modifier = EntityManager.GetComponentData<PollutionEmitModifier>(entity);
            if (modifier.m_NoisePollutionModifier != owned.Written)
            {
                owned.Foreign = true;
                return;
            }
            if (owned.Written == owned.Original)
                return;

            modifier.m_NoisePollutionModifier = owned.Original;
            EntityManager.SetComponentData(entity, modifier);
            // After saving, the normal wind pass can reapply only while the original is still present.
            owned.Written = owned.Original;
        }

        private void RestoreNoiseModifiers(bool forSave = false, bool missingOnly = false, Cleanup cleanup = null,
            List<Entity> retry = null)
        {
            Exception failure = null;
            foreach (var entry in m_NoiseModifiers)
            {
                if (missingOnly && m_SeenSites.Contains(entry.Key))
                    continue;

                try
                {
                    RestoreNoiseModifier(entry.Key, entry.Value);
                    if (!forSave || !EntityManager.HasComponent<PollutionEmitModifier>(entry.Key))
                        m_ReleasedNoiseModifiers.Add(entry.Key);
                }
                catch (Exception e)
                {
                    retry?.Add(entry.Key);
                    failure ??= e;
                }
            }

            foreach (var entity in m_ReleasedNoiseModifiers)
                m_NoiseModifiers.Remove(entity);
            m_ReleasedNoiseModifiers.Clear();

            if (failure == null || retry != null)
                return;

            if (cleanup != null)
            {
                cleanup.Record("turbine noise restoration", failure);
                cleanup.Record("turbine noise", failure, DisableNoise);
            }
            else
                DisableNoise(failure);
        }

        private void DisableNoise(Exception error)
        {
            if (m_NoiseFailed)
                return;
            m_NoiseFailed = true;
            Mod.Log.Error($"Wind-dependent noise failed. {error}");
            Mod.Notify(NoticeKind.Failure, "Wind-dependent noise was turned off after an error. " +
                "Create a bug report in Options > Dynamic Wind & Solar.");
        }
    }
}
