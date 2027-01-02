using System;
using Colossal.UI.Binding;
using Game.Input;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private const string ModPage = "https://mods.paradoxplaza.com/mods/175086/Windows";
        private ValueBinding<bool> m_WhatsNewPending;
        private InputBarrier m_WhatsNewZoomBarrier;

        private void BindWhatsNew()
        {
            AddBinding(m_WhatsNewPending = new ValueBinding<bool>(Group, "whatsNewPending", false));
            AddBinding(new TriggerBinding(Group, "dismissWhatsNew", DismissWhatsNew));
            AddBinding(new TriggerBinding(Group, "openWhatsNewModPage", () =>
            {
                if (m_WhatsNewPending.value)
                    Application.OpenURL(ModPage);
            }));
            AddBinding(new TriggerBinding<bool>(Group, "setWhatsNewHovered", SetWhatsNewHovered));
            AddBinding(new TriggerBinding(Group, "whatsNewShown", () =>
            {
                if (m_WhatsNewPending.value)
                    Mod.Log.Info($"Notice | What's new in {Settings.ReleaseVersion} shown.");
            }));
        }

        internal void RefreshWhatsNew()
        {
            if (m_WhatsNewPending == null)
                return;
            var settings = Mod.Options;
            bool balancePending = m_WindBalanceNoticePurpose.HasValue || m_WindBalanceNotice.value;
            if (settings != null && settings.WindBalanceNoticeEligibility != WindBalanceNoticeStatus.Unknown &&
                Mod.News?.CanShow(m_Loaded, balancePending,
                    settings.ShowNewsAfterUpdates, settings.LastSeenNewsVersion) == true)
                m_WhatsNewPending.Update(true);
            else
                CloseWhatsNew();
        }

        internal void CloseWhatsNew()
        {
            m_WhatsNewPending?.Update(false);
            SetWhatsNewHovered(false);
        }

        private void SetWhatsNewHovered(bool hovered)
        {
            bool blockZoom = hovered && m_WhatsNewPending?.value == true;
            if (blockZoom && m_WhatsNewZoomBarrier == null)
                m_WhatsNewZoomBarrier = InputManager.instance?.FindAction("Camera", "Zoom")
                    ?.CreateBarrier("Dynamic Wind & Solar news", InputManager.DeviceType.Mouse);
            if (m_WhatsNewZoomBarrier != null)
                m_WhatsNewZoomBarrier.blocked = blockZoom;
        }

        private void DismissWhatsNew()
        {
            if (!m_WhatsNewPending.value || Mod.Options is not Settings settings || Mod.News is not WhatsNew news)
                return;
            string previous = settings.LastSeenNewsVersion;
            string seen = news.AcknowledgedVersion(previous);
            if (previous != seen)
            {
                settings.LastSeenNewsVersion = seen;
                try
                {
                    settings.ApplyAndSave();
                }
                catch (Exception error)
                {
                    settings.LastSeenNewsVersion = previous;
                    RefreshWhatsNew();
                    Mod.Log.Error($"Could not save the news acknowledgement. {error}");
                    return;
                }
            }
            news.Dismiss();
            CloseWhatsNew();
        }
    }
}
