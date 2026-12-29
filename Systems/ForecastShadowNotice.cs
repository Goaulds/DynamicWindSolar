using System;
using System.Globalization;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private ValueBinding<string> m_WindShadowNotice;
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
        }

        private void QueueWindShadowNotice(Purpose purpose)
        {
#if TESTCONTROL
            m_RepeatWindShadowNotice = false;
#endif
            var settings = Mod.Options;
            if (purpose != Purpose.LoadGame || settings?.WindShadow != true || settings.WindShadowNoticeAnswered)
                return;
            try
            {
                m_WindShadowNoticePending = m_TurbineSystem.HasTwoBuiltTurbines();
            }
            catch (Exception e)
            {
                DisableWindShadowNotice(e);
            }
        }

#if TESTCONTROL
        internal void RequestWindShadowNotice()
        {
            if (m_Loaded && !m_WindShadowNoticeFailed && m_WindShadowNotice.value.Length == 0)
            {
                try
                {
                    m_RepeatWindShadowNotice = m_WindShadowNoticePending = m_TurbineSystem.HasTwoBuiltTurbines();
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
