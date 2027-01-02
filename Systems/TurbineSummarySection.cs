using System;
using System.Collections.Generic;
using System.Reflection;
using Colossal.UI.Binding;
using Game.UI;
using Game.UI.InGame;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSummarySection : TurbinePanelSection
    {
        private TurbineInfoSection m_Readings;

        protected override string group => nameof(TurbineSummarySection);
        protected override TurbineInfoSection Readings => m_Readings;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Readings = World.GetOrCreateSystemManaged<TurbineInfoSection>();
            var selected = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            selected.AddMiddleSection(this);
            try
            {
                var field = typeof(SelectedInfoUISystem).GetField("m_MiddleSections", BindingFlags.Instance | BindingFlags.NonPublic);
                var sections = field?.GetValue(selected) as List<ISectionSource>;
                if (TurbinePanelOrder.MoveAppendedBefore(sections, this,
                    section => section?.GetType().FullName == "Game.UI.InGame.EfficiencySection"))
                    return;
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Turbine summary kept at the end of the middle sections. {e.GetType().Name}");
                return;
            }
            Mod.Log.Warn("Turbine summary kept at the end of the middle sections. The section list or Efficiency was unavailable.");
        }

        public override void OnWriteProperties(IJsonWriter writer) => m_Readings.WriteSummary(writer);
    }
}
