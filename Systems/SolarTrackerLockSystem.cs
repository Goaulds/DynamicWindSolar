using System;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.UI.InGame;
using Unity.Entities;

namespace DynamicWindSolar.Systems
{
    /// <summary>Shows the Solar Tracker as locked while the selected turbine has no Solar Assist, with the game's own lock.</summary>
    public partial class SolarTrackerLockSystem : GameSystemBase
    {
        private PrefabSystem m_Prefabs;
        private TurbineSystem m_Turbines;
        private SelectedInfoUISystem m_Selection;
        private UniqueAssetTrackingSystem m_MenuRefresh;
        private Entity m_LockedTracker;
        private bool m_Failed;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_Selection = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            m_MenuRefresh = World.GetOrCreateSystemManaged<UniqueAssetTrackingSystem>();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            Release();
            m_Failed = false;
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnDestroy()
        {
            Release();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            // The lock must never reach a save.
            if (Mod.Options == null || m_Failed || m_Turbines.SaveInProgress)
                return;
            try
            {
                bool needsAssist = NeedsAssist(m_Selection.selectedEntity);
                if (needsAssist == (m_LockedTracker != Entity.Null))
                    return;
                if (needsAssist)
                    Lock();
                else
                    Release();
            }
            catch (Exception e)
            {
                m_Failed = true;
                Mod.Log.Error($"Solar Tracker lock failed. {e.GetType().FullName}: {e.Message}");
                Release();
            }
        }

        private bool NeedsAssist(Entity building)
        {
            if (EntityManager.HasComponent<Attached>(building))
                building = EntityManager.GetComponentData<Attached>(building).m_Parent;
            return EntityManager.HasComponent<Building>(building) && EntityManager.HasComponent<PrefabRef>(building) &&
                m_Prefabs.TryGetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(building).m_Prefab, out var prefab) &&
                prefab.name == SolarTrackerPrefabSystem.Turbine && m_Turbines.CanAddOnlyAssist(building);
        }

        private void Lock()
        {
            if (!m_Prefabs.TryGetPrefab(new PrefabID(nameof(BuildingExtensionPrefab), SolarTrackerPrefabSystem.Tracker), out var prefab) ||
                !m_Prefabs.TryGetEntity(prefab, out var tracker))
                return;
            if (EntityManager.HasComponent<Locked>(tracker) && EntityManager.IsComponentEnabled<Locked>(tracker))
                return; // Still locked by city progress.

            if (!EntityManager.HasComponent<Locked>(tracker))
                EntityManager.AddComponent<Locked>(tracker);
            if (!EntityManager.HasBuffer<UnlockRequirement>(tracker))
                EntityManager.AddBuffer<UnlockRequirement>(tracker);
            m_LockedTracker = tracker;
            // A requirement on itself keeps the game from unlocking it, the game's own way for a manual unlock.
            EntityManager.GetBuffer<UnlockRequirement>(tracker).Add(new UnlockRequirement(tracker, UnlockFlags.RequireAll));
            EntityManager.SetComponentEnabled<Locked>(tracker, true);
            RefreshMenu(tracker);
        }

        internal void Release()
        {
            var tracker = m_LockedTracker;
            m_LockedTracker = Entity.Null;
            if (tracker == Entity.Null || !EntityManager.Exists(tracker))
                return;

            if (EntityManager.HasBuffer<UnlockRequirement>(tracker))
            {
                var requirements = EntityManager.GetBuffer<UnlockRequirement>(tracker);
                for (int i = requirements.Length - 1; i >= 0; i--)
                    if (requirements[i].m_Prefab == tracker)
                        requirements.RemoveAt(i);
            }
            if (EntityManager.HasComponent<Locked>(tracker))
                EntityManager.SetComponentEnabled<Locked>(tracker, false);
            RefreshMenu(tracker);
        }

        // The upgrade menu redraws after this event. Nothing else in the menu changes.
        private void RefreshMenu(Entity tracker) => m_MenuRefresh.EventUniqueAssetStatusChanged?.Invoke(tracker, false);
    }
}
