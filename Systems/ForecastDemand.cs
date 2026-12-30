using Game.Prefabs;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private ElectricityParameterData? m_DemandParameters;
        private float m_DemandClimateDate;
        private bool m_DemandFixedDate;
        private double m_CurrentDemandFactor;

        private void ReadDemandTemperature()
        {
            m_DemandClimateDate = m_Climate.currentDate;
            m_DemandFixedDate = m_Climate.currentDate.overrideState;
            m_ElectricityParameters.CompleteDependency();
            m_DemandParameters = m_ElectricityParameters.TryGetSingleton<ElectricityParameterData>(out var electricity)
                ? electricity : null;
            // A temperature override applies to the whole forecast.
            m_CurrentDemandFactor = m_Climate.temperature.overrideState ? 0 : DemandTemperatureFactor(m_Climate.temperature);
        }

        private double DemandTemperatureFactor(float temperature)
        {
            if (!math.isfinite(temperature) || !m_DemandParameters.HasValue)
                return 0;
            float factor = m_DemandParameters.Value.m_TemperatureConsumptionMultiplier.Evaluate(temperature);
            return factor > 0 && math.isfinite(factor) ? factor : 0;
        }

        private double DemandAt(double day) => PredictedDemandAt(day) ?? m_Demand;

        private double? PredictedDemandAt(double day)
        {
            if (day <= m_PowerDay || m_CurrentDemandFactor <= 0 || m_DaysPerYear <= 0 || !math.isfinite(m_DemandClimateDate))
                return null;
            double offset = m_DemandFixedDate ? 0 : (day - m_PowerDay) / m_DaysPerYear;
            float temperature = m_Climate.SampleClimate((float)math.frac(m_DemandClimateDate + offset)).temperature;
            double factor = DemandTemperatureFactor(temperature);
            return factor > 0 ? m_Demand * factor / m_CurrentDemandFactor : (double?)null;
        }
    }
}
