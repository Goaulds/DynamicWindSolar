using System;
using System.Globalization;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private ValueBinding<string> m_WindShadowNotice;
        private ValueBinding<bool> m_WindBalanceNotice;
        private Purpose? m_WindBalanceNoticePurpose;
        private double? m_WindBalanceNoticeEnd;
        private bool m_WindShadowNoticePending;
        private bool m_WindShadowNoticeFailed;
#if TESTCONTROL
        private bool m_RepeatWindShadowNotice;
#endif

        private void BindWindShadowNotice()
        {
            AddBinding(m_WindShadowNotice = new ValueBinding<string>(Group, "windShadowNotice", string.Empty));
            AddBinding(new TriggerBinding(Group, "keepWindShadow", () => AnswerWindShadowNotice(turnOff: false)));
            AddBinding(new TriggerBinding(Group, "turnWindShadowOff", () => AnswerWindShadowNotice(turnOff: true)));
            AddBinding(m_WindBalanceNotice = new ValueBinding<bool>(Group, "windBalanceNotice", false));
            AddBinding(new TriggerBinding(Group, "showWindBalanceNotice", ShowWindBalanceNotice));
            AddBinding(new TriggerBinding(Group, "closeWindBalanceNotice", CloseWindBalanceNotice));
        }

        private void QueueWindBalanceNotice(Purpose purpose)
        {
            if (Mod.Options?.WindBalanceNoticeEligibility == WindBalanceNoticeStatus.Unknown)
                m_WindBalanceNoticePurpose = purpose is Purpose.LoadGame or Purpose.NewGame ? purpose : null;
            else
                m_WindBalanceNoticePurpose = purpose == Purpose.LoadGame &&
                    Mod.Options is { WindBalanceNoticeEligibility: WindBalanceNoticeStatus.Eligible, WindBalanceNoticeShown: false }
                    ? purpose : null;
        }

        private void UpdateWindBalanceNotice(Settings settings)
        {
            if (m_WindBalanceNoticeEnd is double end && UnityEngine.Time.realtimeSinceStartupAsDouble >= end)
                CloseWindBalanceNotice();
            if (m_WindBalanceNoticePurpose is not Purpose purpose)
                return;

            try
            {
                bool classify = settings.WindBalanceNoticeEligibility == WindBalanceNoticeStatus.Unknown;
                bool needsNotice = settings.WindBalance != WindBalanceMode.Classic && !settings.WindBalanceNoticeShown;
                bool loadedSave = purpose == Purpose.LoadGame;
                bool hasTurbines = loadedSave && (classify || needsNotice) && m_TurbineSystem.HasBuiltTurbines(1);
                if (classify)
                    (settings.WindBalanceNoticeEligibility, settings.LastSeenNewsVersion, settings.FirstVersion) =
                        Mod.News.ClassifyFirstCity(loadedSave, hasTurbines, settings.LastSeenNewsVersion, settings.FirstVersion);

                if (needsNotice && hasTurbines)
                    m_WindBalanceNotice.Update(true);
                if (classify)
                    settings.ApplyAndSave();
            }
            catch (Exception error)
            {
                Mod.Log.Error($"Could not update the wind balance notice. {error}");
            }
            finally
            {
                // Applying settings can refresh the news card before the notice check finishes.
                m_WindBalanceNoticePurpose = null;
                RefreshWhatsNew();
            }
        }

        private void ShowWindBalanceNotice()
        {
            if (!m_WindBalanceNotice.value || m_WindBalanceNoticeEnd.HasValue || Mod.Options is not Settings settings)
                return;
            m_WindBalanceNoticeEnd = UnityEngine.Time.realtimeSinceStartupAsDouble + 15;
            try
            {
                settings.WindBalanceNoticeShown = true;
                settings.ApplyAndSave();
            }
            catch (Exception error)
            {
                Mod.Log.Error($"Could not save the wind balance notice. {error}");
            }
        }

        internal void CloseWindBalanceNotice()
        {
            m_WindBalanceNoticeEnd = null;
            m_WindBalanceNotice?.Update(false);
            RefreshWhatsNew();
        }

#if TESTCONTROL
        internal void RequestWindShadowNotice()
        {
            if (m_Loaded && !m_WindShadowNoticeFailed && m_WindShadowNotice.value.Length == 0)
            {
                try
                {
                    m_RepeatWindShadowNotice = m_WindShadowNoticePending = m_TurbineSystem.HasBuiltTurbines(2);
                }
                catch (Exception e)
                {
                    DisableWindShadowNotice(e);
                }
            }
        }
#endif

        private void UpdateWindShadowNotice(Settings settings)
        {
            if (!m_WindShadowNoticePending || m_WindShadowNoticeFailed)
                return;
            bool repeat = false;
#if TESTCONTROL
            repeat = m_RepeatWindShadowNotice;
#endif
            if (!repeat && (settings.WindShadowNoticeAnswered || !settings.WindShadow || !m_TurbineSystem.LocalWindEnabled(settings)))
            {
                m_WindShadowNoticePending = false;
                return;
            }
            try
            {
                double loss = 0, unshaded = 0;
                if (settings.WindShadow && m_TurbineSystem.LocalWindEnabled(settings) &&
                    !m_TurbineSystem.TryReadWindShadowLoss(out loss, out unshaded))
                    return;

                m_WindShadowNoticePending = false;
                string impact = "calm";
                if (unshaded > 0)
                    impact = string.Format(CultureInfo.InvariantCulture, "{0:+0;-0;0} MW ({1:+0;-0;0}%)",
                        -loss / UnitsPerMegawatt, -100 * TurbineWind.ShadowImpact(unshaded, unshaded - loss));
                else if (loss < 0)
                    impact = (-loss / UnitsPerMegawatt).ToString("+0.0", CultureInfo.InvariantCulture) + " MW";
                m_WindShadowNotice.Update(impact);
            }
            catch (Exception e)
            {
                DisableWindShadowNotice(e);
            }
        }

        // Leaving the city or the game is not an answer: the warning returns on the next load.
        internal void CloseWindShadowNotice() => m_WindShadowNotice?.Update(string.Empty);

        private void AnswerWindShadowNotice(bool turnOff)
        {
            if (m_WindShadowNotice == null || m_WindShadowNotice.value.Length == 0)
                return;
            try
            {
                var settings = Mod.Options;
                if (settings != null)
                {
                    settings.WindShadowNoticeAnswered = true;
                    if (turnOff)
                        settings.WindShadow = false;
                    settings.ApplyAndSave();
                }
            }
            catch (Exception e)
            {
                Mod.Log.Error($"Could not save the wind shadow warning choice. {e}");
                Mod.Notify(NoticeKind.Failure, "The wind shadow warning choice could not be saved.");
            }
            finally
            {
                m_WindShadowNotice.Update(string.Empty);
            }
        }

        private void DisableWindShadowNotice(Exception error)
        {
            m_WindShadowNoticePending = false;
            m_WindShadowNoticeFailed = true;
            Mod.Log.Error($"Wind shadow update warning failed. {error}");
        }
    }
}
