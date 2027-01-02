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

#if TESTCONTROL
        private void ReadDemandTemperatureForScreen(ScreenHour hour)
        {
            hour.DemandDate = m_Climate.currentDate;
            hour.FixedDemandDate = m_Climate.currentDate.overrideState;
            hour.DemandParameters = m_ElectricityParameters.TryGetSingleton<ElectricityParameterData>(out var electricity)
                ? electricity : null;
            hour.DemandFactor = m_Climate.temperature.overrideState ? 0 :
                DemandTemperatureFactor(m_Climate.temperature, hour.DemandParameters);
        }
#endif

        private void ReadDemandTemperature()
        {
#if TESTCONTROL
            if (m_ProbeHour is { } hour)
            {
                (m_DemandClimateDate, m_DemandFixedDate, m_DemandParameters, m_CurrentDemandFactor) =
                    (hour.DemandDate, hour.FixedDemandDate, hour.DemandParameters, hour.DemandFactor);
                return;
            }
#endif
            m_DemandClimateDate = m_Climate.currentDate;
            m_DemandFixedDate = m_Climate.currentDate.overrideState;
            m_ElectricityParameters.CompleteDependency();
            m_DemandParameters = m_ElectricityParameters.TryGetSingleton<ElectricityParameterData>(out var electricity)
                ? electricity : null;
            // A temperature override applies to the whole forecast.
            m_CurrentDemandFactor = m_Climate.temperature.overrideState ? 0 : DemandTemperatureFactor(m_Climate.temperature);
        }

        private double DemandTemperatureFactor(float temperature) => DemandTemperatureFactor(temperature, m_DemandParameters);

        private static double DemandTemperatureFactor(float temperature, ElectricityParameterData? parameters)
        {
            if (!math.isfinite(temperature) || !parameters.HasValue)
                return 0;
            float factor = parameters.Value.m_TemperatureConsumptionMultiplier.Evaluate(temperature);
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
