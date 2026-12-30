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
            public double Expected, AfterSharedLimit;

            public void Add(int rated, float first, float second, float third, float efficiency, float sharedLimit = 1f)
            {
                double weather = Weather.Add(rated, Known(first) ?? 1f, Known(second) ?? 1f, Known(third) ?? 1f);
                double building = weather * (Known(efficiency) ?? 1f);
                Expected += building;
                AfterSharedLimit += building * (Known(sharedLimit) ?? 1f);
            }
        }

        private LiveOutput m_LiveWind, m_LiveSolar;
        private int m_LiveTurbines, m_LiveStopped;
        private double m_TradeScale = 10;
        private const double CityPowerTolerance = 0.05 * UnitsPerMegawatt;

        private void ReadLiveOutput(Entity entity, WindPoweredData windData, int ratedWind, int ratedSolar,
            TurbineWind wind, TurbineSystem.StormState storm, float efficiency, int tracked, float snowCover,
            float transmission)
        {
            // Read the same wind and solar inputs used for the mixed producer split when they are available.
            bool mixed = m_TurbineSystem.TryReadMixedWeather(entity, ratedSolar, ref wind,
                out var solar);
            if (ratedWind > 0)
            {
                float unshaded = wind.UnshadedFraction(windData.m_MaximumWind);
                float shaded = wind.Fraction(windData.m_MaximumWind);
                m_LiveWind.Add(ratedWind, unshaded, RelativeFactor(shaded, unshaded), storm.Factor, efficiency);
            }
            if (ratedSolar <= 0)
                return;

            bool turbine = ratedWind > 0;
            float sun = turbine ? m_CurrentSun : m_CurrentSolarLight.Combined(TurbineSystem.TrackingShare(tracked, ratedSolar), turbine: false);
            float snow = turbine ? 1f : SolarSnow.Factor(snowCover);
            float sharedLimit = turbine && !mixed ? storm.Factor : 1f;
            if (mixed)
                (sun, transmission, snow) = solar;
            m_LiveSolar.Add(ratedSolar, sun, transmission, snow, efficiency, sharedLimit);
        }

        private static float RelativeFactor(float remaining, float input) => input > 0f ? remaining / input : 1f;

        private void WriteOutputReasons(JsonTextWriter json, bool wind)
        {
            long active = wind ? m_RatedWind : m_RatedSolar;
            double installed = active + (wind ? m_OffWind : m_OffSolar);
            if (installed == 0 || (wind ? m_UnknownNowWind : m_UnknownNowSolar))
                return;

            var live = wind ? m_LiveWind : m_LiveSolar;
            var weather = live.Weather;
            double measured = wind ? m_NowWind : m_NowSolar;
            json.WritePropertyName(wind ? "windReasons" : "solarReasons");
            json.WriteStartArray();
            double previous = installed;
            WriteOutputStage(json, "Switched off", active, installed, ref previous);
            WriteOutputStage(json, "Disconnected", weather.Input, installed, ref previous);
            // A live reading can still be positive just after the model reaches zero, for example at dusk.
            if (live.AfterSharedLimit > 0 || measured == 0)
            {
                WriteOutputStage(json, wind ? "Wind speed" : m_CurrentSolarLight.Sine <= 0f ? "Night" : "Sun angle",
                    weather.First, installed, ref previous, always: true);
                WriteOutputStage(json, wind ? "Wind shadow" : "Clouds", weather.Second, installed, ref previous, always: true);
                WriteOutputStage(json, wind ? "Storm" : "Snow on panels", weather.Third, installed, ref previous, always: true);
                WriteOutputStage(json, "Building efficiency", live.Expected, installed, ref previous);
                WriteOutputStage(json, "Shared storm limit", live.AfterSharedLimit, installed, ref previous);
            }
            WriteOutputStage(json, "Live reading adjustment", measured, installed, ref previous);
            json.WriteEndArray();
        }

        private static void WriteOutputStage(JsonTextWriter json, string name, double remaining, double installed,
            ref double previous, bool always = false)
        {
            // Summing MW at each step weights each plant by its rating. Adjacent ratios telescope to measured / installed.
            double change = remaining - previous;
            if (always || math.abs(change) > 1e-8)
            {
                json.WriteStartObject();
                json.WritePropertyName("name");
                json.WriteValue(name);
                json.WritePropertyName("percent");
                json.WriteValue(previous > 0 ? 100 * change / previous : 0);
                json.WritePropertyName("share");
                json.WriteValue(-change / installed);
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

        private void WriteCityPower(JsonTextWriter json)
        {
            if (!m_PowerFlow.ready)
                return;

            double imported = math.max(0, m_PowerTrade.import);
            double exported = math.max(0, m_PowerTrade.export);
            double consumption = math.max(0, m_PowerStatistics.consumption);
            double production = math.max(0, m_PowerStatistics.production);
            bool connected = imported > 0 || exported > 0;
            if (!connected)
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

            json.WritePropertyName("city");
            json.WriteStartObject();
            WriteMegawatts(json, "consumption", consumption);
            WriteMegawatts(json, "production", production);
            // Fulfilled consumption includes power that reached consumers from batteries and imports.
            if (m_PowerReady)
                WriteMegawatts(json, "missing", math.max(0, consumption - m_PowerStatistics.fulfilledConsumption));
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
