using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using Battery = Game.Buildings.Battery;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        private float ResolveOutputFactor(Entity entity, DynamicBuffer<Efficiency> buffer, float original, float factor,
            bool protectBattery, out bool batteryFloor, bool fullStaff = false)
        {
            float target = original * factor;
            float floor = protectBattery && factor < 1f ? BatteryEfficiencyFloor(buffer, original, target, fullStaff) : 0f;
            batteryFloor = floor > 0f && HasBattery(entity);
            return batteryFloor ? floor : target;
        }

        private bool HasBattery(Entity entity)
        {
            if (!EntityManager.HasComponent<PrefabRef>(entity))
                return false;
            EntityManager.CompleteDependencyBeforeRO<BatteryData>();
            EntityManager.CompleteDependencyBeforeRO<InstalledUpgrade>();
            var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
            return UpgradeUtils.TryGetCombinedComponent(EntityManager, entity, prefab, out BatteryData battery) &&
                battery.m_Capacity > 0;
        }

        private static float BatteryEfficiencyFloor(DynamicBuffer<Efficiency> buffer, float original, float target, bool fullStaff)
        {
            // The first nonzero rounded percent starts just above 0.5%.
            // Leave enough room for float arithmetic in the game's product of factors.
            const float roundingThreshold = 0.005000005f;
            if (!math.isfinite(original) || original <= 0f)
                return 0f;
            float other = OtherEfficiency(buffer, fullStaff);
            return other > 0f && RoundedEfficiency(original, other) > 0f &&
                RoundedEfficiency(target, other) == 0f ? math.min(original, roundingThreshold / other) : 0f;
        }

        internal bool WeatherBlocksBattery(Entity entity, DynamicBuffer<Efficiency> buffer, bool wind)
        {
            float current = 1f, withoutWeather = 1f;
            foreach (var factor in buffer)
            {
                float value = factor.m_Efficiency;
                if (!math.isfinite(value) || value < 0f)
                    return false;

                current *= value;
                if (factor.m_Factor == EfficiencyFactor.SunIntensity ||
                    (wind && factor.m_Factor == EfficiencyFactor.WindSpeed))
                    continue;

                // Remove only the mod's weather multiplier from Disabled. Keep the underlying building factor.
                withoutWeather *= factor.m_Factor == EfficiencyFactor.Disabled
                    ? OriginalOutputFactor(entity, value) : value;
            }
            return math.isfinite(withoutWeather) && RoundedEfficiency(withoutWeather, 1f) > 0f &&
                RoundedEfficiency(current, 1f) == 0f;
        }

        internal bool HasStormBatteryFloor(Entity entity) =>
            m_OutputFactors.TryGetValue(entity, out var output) && output.BatteryFloor &&
            EntityManager.HasBuffer<Efficiency>(entity) &&
            ReadDisabledFactor(EntityManager.GetBuffer<Efficiency>(entity, true), out _) == output.Written;

#if TESTCONTROL
        private readonly HashSet<Entity> m_LoggedStormBatteries = new HashSet<Entity>();
        private readonly Dictionary<Entity, double?> m_StormBatteryLog = new Dictionary<Entity, double?>();
        private readonly List<Entity> m_CompletedBatteryLog = new List<Entity>();

        private void TrackStormBattery(Entity entity)
        {
            if (!m_LoggedStormBatteries.Contains(entity) && HasBattery(entity))
            {
                m_LoggedStormBatteries.Add(entity);
                m_StormBatteryLog.Add(entity, null);
            }
        }

        internal void PollStormBatteryLog()
        {
            if (m_StormBatteryLog.Count == 0)
                return;
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            try
            {
                EntityManager.CompleteDependencyBeforeRO<Battery>();
                EntityManager.CompleteDependencyBeforeRO<Efficiency>();
                var efficiencies = GetBufferLookup<Efficiency>(true);
                foreach (var entry in m_StormBatteryLog)
                {
                    Entity entity = entry.Key;
                    double? due = entry.Value;
                    if (due.HasValue && now < due.Value)
                        continue;
                    if (EntityManager.HasComponent<Battery>(entity) && EntityManager.HasBuffer<Efficiency>(entity))
                    {
                        var battery = EntityManager.GetComponentData<Battery>(entity);
                        float efficiency = BuildingUtils.GetEfficiency(entity, ref efficiencies);
                        string sample = due.HasValue ? "after 30 s" : "storm stop";
                        Mod.Log.Info(FormattableString.Invariant(
                            $"Wind battery | {entity.Index}:{entity.Version}, {sample}, combined efficiency={efficiency:P1}, stored energy={battery.m_StoredEnergy}, last flow={battery.m_LastFlow}."));
                    }
                    m_CompletedBatteryLog.Add(entity);
                }
                foreach (Entity entity in m_CompletedBatteryLog)
                {
                    if (m_StormBatteryLog[entity].HasValue)
                        m_StormBatteryLog.Remove(entity);
                    else
                        m_StormBatteryLog[entity] = now + 30;
                }
            }
            catch (Exception e)
            {
                m_StormBatteryLog.Clear();
                Mod.Log.Error($"Storm battery check failed. {e}");
            }
            finally
            {
                m_CompletedBatteryLog.Clear();
            }
        }
#endif
    }
}
