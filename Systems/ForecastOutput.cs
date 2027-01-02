using System;
using Game.Prefabs;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private struct OutputWeather
        {
            // MW left after wind speed, shadow and storm, or after sun angle, clouds and snow.
            public double Input, First, Second, Third;

            public double Add(double capacity, float first, float second, float third)
            {
                double afterFirst = capacity * first;
                double afterSecond = afterFirst * second;
                double afterThird = afterSecond * third;
                Input += capacity;
                First += afterFirst;
                Second += afterSecond;
                Third += afterThird;
                return afterThird;
            }

            public void FindMainCause(ref (string Name, double Loss) main, string first, string second, string third)
            {
                Consider(ref main, first, Input - First);
                Consider(ref main, second, First - Second);
                Consider(ref main, third, Second - Third);
            }

            private static void Consider(ref (string Name, double Loss) main, string name, double loss)
            {
                if (loss > main.Loss)
                    main = (name, loss);
            }
        }

        private struct LiveOutput
        {
            public OutputWeather Weather;
            public double AfterSharedLimit;

            public void Add(double capacity, float first, float second, float third, float sharedLimit = 1f)
            {
                double weather = Weather.Add(capacity, Known(first) ?? 1f,
                    Known(second) ?? 1f, Known(third) ?? 1f);
                AfterSharedLimit += weather * (Known(sharedLimit) ?? 1f);
            }
        }

        private LiveOutput m_LiveWind, m_LiveSolar;
        private int m_LiveTurbines, m_LiveStopped;
        private double m_TradeScale = 10;
        private const double CityPowerTolerance = 0.05 * UnitsPerMegawatt;

        private void ReadLiveOutput(Entity entity, Model model, WindPoweredData windData, int ratedWind, int ratedSolar,
            TurbineWind wind, TurbineSystem.StormState storm, double windCapacity, double solarCapacity, int tracked, float snowCover,
            float transmission)
        {
            // Read the same wind and solar inputs used for the mixed producer split when they are available.
            bool mixed = m_TurbineSystem.TryReadMixedWeather(entity, ratedSolar, ref wind,
                out var solar);
            if (ratedWind > 0)
            {
                model.MaxWind += windCapacity;
                float unshaded = wind.UnshadedFraction(windData.m_MaximumWind);
                float shaded = wind.Fraction(windData.m_MaximumWind);
                m_LiveWind.Add(windCapacity, unshaded, RelativeFactor(shaded, unshaded), storm.Factor);
            }
            if (ratedSolar <= 0)
                return;

            bool turbine = ratedWind > 0;
            float sun = turbine ? m_CurrentSun : m_CurrentSolarLight.Combined(TurbineSystem.TrackingShare(tracked, ratedSolar), turbine: false);
            float snow = turbine ? 1f : SolarSnow.Factor(snowCover);
            float sharedLimit = turbine && !mixed ? storm.Factor : 1f;
            if (mixed)
                (sun, transmission, snow) = solar;
            if (model != null)
                model.MaxSolar += solarCapacity;
            m_LiveSolar.Add(solarCapacity, sun, transmission, snow, sharedLimit);
        }

        private static float RelativeFactor(float remaining, float input) => input > 0f ? remaining / input : 1f;

        private void WriteOutputReasons(JsonTextWriter json, bool wind)
        {
            var live = wind ? m_LiveWind : m_LiveSolar;
            var weather = live.Weather;
            double maximum = weather.Input;
            int off = wind ? m_OffWindCount : m_OffSolarCount;
            bool allOff = wind ? m_RatedWind == 0 : m_RatedSolar == 0;
            bool disconnected = wind ? m_DisconnectedWind : m_DisconnectedSolar;
            bool hasLosses = maximum > 0 && math.isfinite(maximum) && !(wind ? m_UnknownNowWind : m_UnknownNowSolar);
            if (off == 0 && !disconnected && !hasLosses)
                return;

            double measured = wind ? m_NowWind : m_NowSolar;
            json.WritePropertyName(wind ? "windReasons" : "solarReasons");
            json.WriteStartArray();
            double previous = maximum;
            if (off > 0)
                WriteOutputStage(json, "Switched off", maximum, maximum, ref previous, always: true, count: allOff ? 0 : off);
            if (disconnected)
                WriteOutputStage(json, "Disconnected", maximum, maximum, ref previous, always: true);
            if (hasLosses)
            {
                // A live reading can still be positive just after the model reaches zero, for example at dusk.
                if (live.AfterSharedLimit > 0 || measured == 0)
                {
                    WriteOutputStage(json, wind ? "Wind speed" : m_CurrentSolarLight.Sine <= 0f ? "Night" : "Sun angle",
                        weather.First, maximum, ref previous, always: true);
                    WriteOutputStage(json, wind ? "Wind shadow" : "Clouds", weather.Second, maximum, ref previous, always: true);
                    WriteOutputStage(json, wind ? "Storm" : "Snow on panels", weather.Third, maximum, ref previous, always: true);
                    WriteOutputStage(json, "Shared storm limit", live.AfterSharedLimit, maximum, ref previous);
                }
                WriteOutputStage(json, "Live reading adjustment", measured, maximum, ref previous);
            }
            json.WriteEndArray();
        }

        private static void WriteOutputStage(JsonTextWriter json, string name, double remaining, double maximum,
            ref double previous, bool always = false, int count = 0)
        {
            double change = remaining - previous;
            if (always || math.abs(change) > 1e-8)
            {
                double share = maximum > 0 && math.isfinite(maximum) ? -change / maximum : 0;
                json.WriteStartObject();
                json.WritePropertyName("name");
                json.WriteValue(name);
                if (count > 0)
                {
                    json.WritePropertyName("count");
                    json.WriteValue(count);
                }
                json.WritePropertyName("percent");
                json.WriteValue(previous > 0 ? 100 * change / previous : 0);
                json.WritePropertyName("share");
                json.WriteValue(share);
                WriteMegawatts(json, "mw", remaining);
                json.WriteEndObject();
            }
            previous = remaining;
        }

        private static double GrowPowerScale(double scale, double megawatts)
        {
            if (megawatts <= scale)
                return scale;

            double decade = Math.Pow(10, Math.Floor(Math.Log10(megawatts)));
            return decade * (megawatts <= decade ? 1 : megawatts <= 2 * decade ? 2 : megawatts <= 5 * decade ? 5 : 10);
        }

        private double? EstimateCityProduction(PowerSample sample) =>
            m_PowerFlow.ready && !sample.UnknownGrid
                ? m_OtherPower + sample.GridWind + sample.GridSolar : null;

        private void WriteCityPower(JsonTextWriter json)
        {
            if (!m_PowerGridReadable)
                return;

#if TESTCONTROL
            double imported = m_ProbeHour?.Import ?? math.max(0, m_PowerTrade.import);
#else
            double imported = math.max(0, m_PowerTrade.import);
#endif
            double consumption = m_Demand;
            bool paused = m_PowerPaused;
            double? production = paused ? EstimateCityProduction(m_ChartStart) :
#if TESTCONTROL
                m_ProbeHour?.Production ??
#endif
                math.max(0, m_PowerStatistics.production);

            json.WritePropertyName("city");
            json.WriteStartObject();
            WriteMegawatts(json, "consumption", consumption);
            WriteMegawatts(json, "production", production);
            if (m_PowerReady)
            {
                // While paused, use the same generation estimate and account for available imports and storage.
                double? supplied = paused
                    ? production + math.max(m_ImportPower, imported) + m_AvailableDischargeNow
                    :
#if TESTCONTROL
                    m_ProbeHour?.Fulfilled ??
#endif
                    m_PowerStatistics.fulfilledConsumption;
                WriteMegawatts(json, "missing", supplied.HasValue ? math.max(0, consumption - supplied.Value) : null);
            }
            json.WriteEndObject();
        }

        private void WriteCityTrade(JsonTextWriter json)
        {
#if TESTCONTROL
            if (!(m_ProbeHour?.GridReadable ?? m_PowerFlow.ready))
                return;
            double imported = m_ProbeHour?.Import ?? math.max(0, m_PowerTrade.import);
            double exported = m_ProbeHour?.Export ?? math.max(0, m_PowerTrade.export);
            bool connected = imported > 0 || exported > 0 ||
                (m_ProbeHour is { } hour && hour.Grid.IsCreated && hour.Grid[0].Connected);
            if (!connected && m_ProbeHour == null)
#else
            if (!m_PowerFlow.ready)
                return;

            double imported = math.max(0, m_PowerTrade.import);
            double exported = math.max(0, m_PowerTrade.export);
            bool connected = imported > 0 || exported > 0;
            if (!connected)
#endif
            {
                m_TradeNodes.CompleteDependency();
                using var nodes = m_TradeNodes.ToEntityArray(Allocator.Temp);
                foreach (var node in nodes)
                {
                    if (!HasPowerLink(node))
                        continue;
                    connected = true;
                    break;
                }
            }
            m_TradeScale = GrowPowerScale(m_TradeScale, math.abs(exported - imported) / UnitsPerMegawatt);

            json.WritePropertyName("trade");
            json.WriteStartObject();
            WriteMegawatts(json, "import", imported);
            WriteMegawatts(json, "export", exported);
            json.WritePropertyName("connected");
            json.WriteValue(connected);
            json.WritePropertyName("tradeScale");
            json.WriteValue(m_TradeScale);
            json.WriteEndObject();
        }
    }
}
