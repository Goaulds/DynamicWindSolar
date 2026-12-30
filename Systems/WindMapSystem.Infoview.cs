using System;
using Game.Prefabs;

namespace DynamicWindSolar.Systems
{
    // The base mode has no building, terrain, or wind overlay data.
    // The game reads every info mode as InfomodeBasePrefab; any other base type breaks its setup.
    internal sealed class WindMapInfomode : InfomodeBasePrefab { }

    internal partial class WindMapSystem
    {
        internal const string InfoviewId = "DynamicWindSolarWindMap";
        private InfoviewPrefab m_Infoview;
        private WindMapInfomode m_Infomode;
        private bool m_RegistrationFailed;

        private void RegisterInfoview()
        {
            if (m_Infoview != null || m_RegistrationFailed)
                return;

            try
            {
                int lastGroup = -1;
                foreach (var view in World.GetOrCreateSystemManaged<InfoviewInitializeSystem>().infoviews)
                    lastGroup = Math.Max(lastGroup, view.m_Group);

                m_Infomode = PrefabBase.Create<WindMapInfomode>(InfoviewId);
                m_Infoview = PrefabBase.Create<InfoviewPrefab>(InfoviewId);
                m_Infoview.m_Group = checked(lastGroup + 1);
                m_Infoview.m_Priority = 0;
                m_Infoview.m_Editor = false;
                m_Infoview.m_IconPath = "coui://ui-mods/images/DynamicWindSolar-WindMap.svg";
                // Supplemental modes are inactive when the player opens a view from the menu.
                m_Infoview.m_Infomodes = new[] { new InfomodeInfo { m_Mode = m_Infomode, m_Supplemental = true } };

                // Both prefabs are referenced only by runtime view data. City saves keep referenced prefab IDs and persistent prefab state.
                if (!m_Prefabs.AddPrefab(m_Infomode) || !m_Prefabs.AddPrefab(m_Infoview))
                    throw new InvalidOperationException("PrefabSystem rejected the wind map.");
#if TESTCONTROL
                Mod.Log.Info($"Test control | Registered {InfoviewId} | group={m_Infoview.m_Group}, priority={m_Infoview.m_Priority}.");
#endif
            }
            catch (Exception error)
            {
                m_RegistrationFailed = true;
                try
                {
                    RemoveInfoview();
                }
                catch (Exception cleanupError)
                {
                    error = new AggregateException(error, cleanupError);
                }
                Mod.Log.Error($"Wind map registration failed. {error}");
            }
        }

        private void CloseInfoview()
        {
            if (m_Infoview != null && m_Tools.infoview == m_Infoview)
                m_Tools.infoview = null;
        }

        private void RemoveInfoview()
        {
            RemovePrefab(ref m_Infoview);
            RemovePrefab(ref m_Infomode);
        }

        private void RemovePrefab<T>(ref T prefab) where T : PrefabBase
        {
            if (prefab == null)
                return;
            if (m_Prefabs.TryGetEntity(prefab, out _) && !m_Prefabs.RemovePrefab(prefab))
                throw new InvalidOperationException($"Could not remove {prefab.name} ({typeof(T).Name}).");
            UnityEngine.Object.Destroy(prefab);
            prefab = null;
        }
    }
}
