using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Serialization;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class SolarTrackerPrefabSystem : GameSystemBase, IPreSerialize
    {
        internal const string Tracker = "DynamicWindSolar Solar Tracker";
        internal const string SolarAssist = "WindTurbine01 Solar Assisted";
        internal const string PlantTracker = "SolarPowerStation01 Advanced Tracking System";
        internal const string Turbine = "WindTurbine01";
        private const int MaxRegistrationAttempts = 4;
        private const float SaveBoundsHalfExtent = 0.0001f;

        private PrefabSystem m_Prefabs;
        private EntityQuery m_Upgrades;
        private Entity m_RegisteredEntity;
        private Entity m_SaveBoundsEntity;
        private Bounds3 m_OriginalBounds;
        private int m_RegistrationAttempts;
        private double m_NextRegistrationAttempt;
        private readonly HashSet<string> m_RegistrationFailures = new HashSet<string>();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Upgrades = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<ServiceUpgradeData>());
        }

        internal void TryRegister(bool cityPreload = false)
        {
            if (Mod.Options == null)
                return;
            if (!cityPreload)
            {
                double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
                if (m_RegistrationAttempts >= MaxRegistrationAttempts || now < m_NextRegistrationAttempt ||
                    IsLivePrefab(m_RegisteredEntity))
                    return;
                m_NextRegistrationAttempt = now + Math.Pow(4, m_RegistrationAttempts);
                m_RegistrationAttempts++;
            }

            BuildingExtensionPrefab tracker = null;
            bool adding = false;
            try
            {
                if (TryFind(Tracker, out BuildingExtensionPrefab existing) &&
                    m_Prefabs.TryGetEntity(existing, out var entity) && IsLivePrefab(entity))
                {
                    m_RegisteredEntity = entity;
                    return;
                }
                // Vanilla prefabs may still be arriving while OnLoad is running.
                if (!TryFind(SolarAssist, out BuildingExtensionPrefab source))
                {
                    if (cityPreload || m_RegistrationAttempts == MaxRegistrationAttempts)
                        ReportRegistrationFailure("Solar Assist prefab is unavailable.");
                    return;
                }
                if (!TryFind(PlantTracker, out BuildingExtensionPrefab plantTracker) && !cityPreload &&
                    m_RegistrationAttempts < MaxRegistrationAttempts)
                    return;
                var sourceUpgrade = source.GetComponent<ServiceUpgrade>();
                var turbine = sourceUpgrade.m_Buildings == null ? null :
                    Array.Find(sourceUpgrade.m_Buildings, building => building != null && building.name == Turbine);
                if (turbine == null)
                    throw new InvalidOperationException("Solar Assist has no WindTurbine01 target.");

                if (existing != null)
                {
                    m_Prefabs.RemovePrefab(existing);
                    if (TryFind(Tracker, out existing))
                        throw new InvalidOperationException("The stale Solar Tracker registration could not be removed.");
                }

                var clone = (BuildingExtensionPrefab)source.Clone(Tracker);
                if (clone == null || ReferenceEquals(clone, source))
                    throw new InvalidOperationException("Solar Assist could not be cloned.");
                var clonedComponents = clone.components;
                clone.components = new List<ComponentBase>();
                tracker = clone;
                foreach (var component in clonedComponents)
                    if (component != null && !source.components.Contains(component))
                        UnityEngine.Object.Destroy(component);

                // Meshes are a field of the prefab itself. The panels are already drawn by Solar Assist.
                tracker.m_Meshes = Array.Empty<ObjectMeshInfo>();
                var upgrade = tracker.AddComponent<ServiceUpgrade>();
                upgrade.active = sourceUpgrade.active;
                upgrade.m_Buildings = new[] { turbine };
                upgrade.m_UpgradeCost = 5000;
                upgrade.m_XPReward = sourceUpgrade.m_XPReward;
                upgrade.m_MaxPlacementOffset = sourceUpgrade.m_MaxPlacementOffset;
                upgrade.m_MaxPlacementDistance = sourceUpgrade.m_MaxPlacementDistance;
                upgrade.m_ForbidMultiple = true;

                if (source.TryGet<Unlockable>(out var sourceUnlock))
                {
                    var unlock = tracker.AddComponent<Unlockable>();
                    unlock.active = sourceUnlock.active;
                    unlock.m_RequireAll = (PrefabBase[])sourceUnlock.m_RequireAll?.Clone();
                    unlock.m_RequireAny = (PrefabBase[])sourceUnlock.m_RequireAny?.Clone();
                    unlock.m_IgnoreDependencies = sourceUnlock.m_IgnoreDependencies;
                }
                if (source.TryGet<ContentPrerequisite>(out var sourceContent))
                    tracker.AddComponent<ContentPrerequisite>().m_ContentPrerequisite = sourceContent.m_ContentPrerequisite;

                var sourceUi = source.GetComponent<UIObject>();
                var ui = tracker.AddComponent<UIObject>();
                ui.active = sourceUi.active;
                ui.m_Group = sourceUi.m_Group;
                ui.m_Priority = PriorityAfter(turbine, sourceUi.m_Priority);
                ui.m_Icon = plantTracker != null &&
                    plantTracker.TryGet<UIObject>(out var plantUi) && !string.IsNullOrWhiteSpace(plantUi.m_Icon)
                    ? plantUi.m_Icon : sourceUi.m_Icon;

                adding = true;
                bool accepted = m_Prefabs.AddPrefab(tracker);
                adding = false;
                if (!accepted)
                    throw new InvalidOperationException("PrefabSystem rejected the extension.");
                tracker = null;
                m_Prefabs.TryGetEntity(clone, out m_RegisteredEntity);
                Mod.Log.Info($"Registered {Tracker} | cost={upgrade.m_UpgradeCost}, icon={ui.m_Icon}, priority={ui.m_Priority}.");
            }
            catch (Exception e)
            {
                ReportRegistrationFailure($"{e.GetType().Name}: {e.Message}");
            }
            finally
            {
                if (tracker != null && (!adding || !TryFind(Tracker, out BuildingExtensionPrefab existing) ||
                    !ReferenceEquals(tracker, existing)))
                {
                    foreach (var component in tracker.components)
                        UnityEngine.Object.Destroy(component);
                    UnityEngine.Object.Destroy(tracker);
                }
            }
        }

        private bool IsLivePrefab(Entity entity) =>
            entity != Entity.Null && EntityManager.HasComponent<PrefabData>(entity) && !EntityManager.HasComponent<Deleted>(entity);

        private void ReportRegistrationFailure(string failure)
        {
            failure = failure.Replace('\r', ' ').Replace('\n', ' ');
            if (m_RegistrationFailures.Add(failure))
                Mod.Log.Error($"Solar Tracker registration failed. {failure}");
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.TrackerPrefab);
#endif
            TryRegister();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            RestoreBounds();
            base.OnGamePreload(purpose, mode);
            // Prefab resolution remaps saved references to the registered entity and discards the saved geometry.
            if (mode.IsGame())
                TryRegister(cityPreload: true);
        }

        protected override void OnDestroy()
        {
            RestoreBounds();
            base.OnDestroy();
        }

        public void PreSerialize(Context context)
        {
            World.GetExistingSystemManaged<SolarTrackerLockSystem>()?.Release();
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.TrackerPrefab);
#endif
            if (Mod.Options == null || m_SaveBoundsEntity != Entity.Null ||
                !TryFind(Tracker, out BuildingExtensionPrefab tracker) || !m_Prefabs.TryGetEntity(tracker, out var entity) ||
                !IsLivePrefab(entity) || !EntityManager.HasComponent<ObjectGeometryData>(entity))
                return;

            EntityManager.CompleteDependencyBeforeRW<ObjectGeometryData>();
            var geometry = EntityManager.GetComponentData<ObjectGeometryData>(entity);
            m_OriginalBounds = geometry.m_Bounds;
            m_SaveBoundsEntity = entity;
            // The missing mesh uses the saved extents as scale. Its render batch also uploads an inverse transform.
            geometry.m_Bounds = new Bounds3(new float3(-SaveBoundsHalfExtent), new float3(SaveBoundsHalfExtent));
            EntityManager.SetComponentData(entity, geometry);
#if TESTCONTROL
            Mod.Log.Info("Test control | Solar Tracker bounds minimized for serialization.");
#endif
        }

        internal void RestoreBounds()
        {
            var entity = m_SaveBoundsEntity;
            if (entity == Entity.Null)
                return;

            if (!EntityManager.Exists(entity))
            {
                m_SaveBoundsEntity = Entity.Null;
                return;
            }
            if (!EntityManager.HasComponent<ObjectGeometryData>(entity))
                return;

            EntityManager.CompleteDependencyBeforeRW<ObjectGeometryData>();
            var geometry = EntityManager.GetComponentData<ObjectGeometryData>(entity);
            geometry.m_Bounds = m_OriginalBounds;
            EntityManager.SetComponentData(entity, geometry);
            m_SaveBoundsEntity = Entity.Null;
#if TESTCONTROL
            Mod.Log.Info("Test control | Solar Tracker bounds restored after serialization.");
#endif
        }

        private bool TryFind<T>(string name, out T prefab) where T : PrefabBase
        {
            if (m_Prefabs.TryGetPrefab(new PrefabID(typeof(T).Name, name), out var asset) && asset is T typed)
            {
                prefab = typed;
                return true;
            }
            prefab = null;
            return false;
        }

        private int PriorityAfter(BuildingPrefab turbine, int sourcePriority)
        {
            var occupied = new HashSet<int>();
            m_Upgrades.CompleteDependency();
            using var upgrades = m_Upgrades.ToEntityArray(Allocator.Temp);
            foreach (var entity in upgrades)
            {
                if (m_Prefabs.TryGetPrefab<PrefabBase>(entity, out var prefab) &&
                    prefab.TryGet<ServiceUpgrade>(out var upgrade) && upgrade.m_Buildings != null &&
                    Array.IndexOf(upgrade.m_Buildings, turbine) >= 0 &&
                    prefab.TryGet<UIObject>(out var ui))
                    occupied.Add(ui.m_Priority);
            }
            int priority = checked(sourcePriority + 1);
            while (occupied.Contains(priority))
                priority = checked(priority + 1);
            return priority;
        }

#if TESTCONTROL
        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            if (!mode.IsGame() || Mod.Options == null)
                return;
            try
            {
                LogUpgrades(Turbine);
                LogUpgrades("SolarPowerStation01");
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Test control | could not list solar and wind upgrades: {e.Message}");
            }
        }

        private void LogUpgrades(string name)
        {
            if (!TryFind(name, out BuildingPrefab building) || !m_Prefabs.TryGetEntity(building, out var entity) ||
                !EntityManager.HasBuffer<BuildingUpgradeElement>(entity))
            {
                Mod.Log.Warn($"Test control | {name} has no readable prefab upgrade list.");
                return;
            }
            EntityManager.CompleteDependencyBeforeRO<BuildingUpgradeElement>();
            foreach (var entry in EntityManager.GetBuffer<BuildingUpgradeElement>(entity, true))
            {
                if (!m_Prefabs.TryGetPrefab<PrefabBase>(entry.m_Upgrade, out var prefab) ||
                    !prefab.TryGet<ServiceUpgrade>(out var upgrade))
                    continue;
                prefab.TryGet<UIObject>(out var ui);
                Mod.Log.Info($"Test control | {name} upgrade={prefab.name}, cost={upgrade.m_UpgradeCost}, " +
                    $"icon={ui?.m_Icon ?? "(none)"}, priority={ui?.m_Priority.ToString() ?? "(none)"}.");
            }
        }
#endif
    }

    public partial class SolarTrackerBoundsRestoreSystem : GameSystemBase
    {
        private SolarTrackerPrefabSystem m_Tracker;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Tracker = World.GetOrCreateSystemManaged<SolarTrackerPrefabSystem>();
        }

        // SerializerSystem completes ECS reads before returning. The MainLoop hook also handles a failed Serialize phase.
        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.TrackerRestore);
#endif
            m_Tracker.RestoreBounds();
        }
    }
}
