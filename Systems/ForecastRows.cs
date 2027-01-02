using System.Collections.Generic;
using System.Diagnostics;
using Game.Prefabs;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private readonly Dictionary<(float Rated, float CutOut), long> m_WindScaleRatings = new();
        private readonly WindFarmSnapshot<Entity, (Entity Entity, Entity Prefab, float3? Position, int Production,
            float RatedWind, (float Site, float Prefab) Heights, bool Boost)> m_ForecastSites = new();
        private IEnumerator<(Entity Entity, Entity Prefab, float3? Position, int Production,
            float RatedWind, (float Site, float Prefab) Heights, bool Boost)> m_ForecastSiteRead;
        // The yearly reference uses the installed farm's wakes. A switch only changes the weights in the forecast.
        private readonly TurbineSystem.PlacementWind m_ForecastClimate = new(useInstalledFarm: true);
        private readonly Dictionary<Entity, WindSiteClimate?> m_ForecastSiteClimates = new();
        private ForecastWindUsual m_WindUsual;
        private uint? m_ForecastClimateRevision;
        private double m_NextForecastClimateCheck;
        private int m_ForecastSiteFrame = -1;
        private double m_CurrentWindSum;
        private long m_CurrentWindRating, m_InstalledSolar;
        private bool m_ConnectedWind;
        private double m_PossibleSolar;

        private void BeginForecastRows()
        {
            m_WindScaleRatings.Clear();
            m_WindUsual = default;
            m_CurrentWindSum = 0;
            m_CurrentWindRating = m_InstalledSolar = 0;
            m_ConnectedWind = false;
            m_PossibleSolar = 0;
        }

        private void ReadForecastWind(Entity entity, WindPoweredData windData, TurbineWind wind, float cutOut,
            (float Site, float Prefab) heights, bool connected, double capacity)
        {
            if (!connected)
                return;

            int rating = windData.m_Production;
            m_ConnectedWind = true;
#if TESTCONTROL
            var climates = m_ProbeHour?.SiteClimates ?? m_ForecastSiteClimates;
            climates.TryGetValue(entity, out var climate);
#else
            m_ForecastSiteClimates.TryGetValue(entity, out var climate);
#endif
            m_WindUsual.Add(capacity, climate);
            float ratedSpeed = WindSystemExtension.ToKilometresPerHour(windData.m_MaximumWind * heights.Prefab);
            float stopSpeed = Known(WindSystemExtension.ToKilometresPerHour(cutOut * heights.Prefab)) ?? 0f;
            if (ratedSpeed > 0f && math.isfinite(ratedSpeed))
            {
                var limits = (ratedSpeed, math.max(0, stopSpeed));
                m_WindScaleRatings.TryGetValue(limits, out long total);
                m_WindScaleRatings[limits] = total + rating;
            }
            float speed = TurbineInfoSection.DisplayedWindSpeed(wind, heights.Site);
            if (math.isfinite(speed))
            {
                m_CurrentWindSum += speed * (double)rating;
                m_CurrentWindRating += rating;
            }
        }

        // Keep site inputs for switched-off and disconnected turbines so their estimates survive a state change.
        private void RecordForecastSite(Entity entity, Entity prefab, float3 position, WindPoweredData windData,
            (float Site, float Prefab) heights, bool boost)
        {
            float3? sitePosition = math.all(math.isfinite(position)) ? position : (float3?)null;
            m_ForecastSites.Read(entity, (entity, prefab, sitePosition, windData.m_Production, windData.m_MaximumWind, heights, boost));
        }

        private void PublishForecastSites()
        {
            uint revision = m_ForecastSites.Revision;
            m_ForecastSites.Publish();
            if (revision != m_ForecastSites.Revision)
            {
                m_ForecastClimate.InvalidateFarmRatings();
                m_NextForecastClimateCheck = 0;
                RestartForecastSiteRead();
                m_WindUsual = default;
            }
        }

        private void RestartForecastSiteRead()
        {
            m_ForecastClimate.DropForecastWork();
            m_ForecastSiteClimates.Clear();
            m_ForecastSiteRead?.Dispose();
            m_ForecastSiteRead = m_ForecastSites.Inputs.GetEnumerator();
            MoveToNextForecastSite();
        }

        private void MoveToNextForecastSite()
        {
            if (m_ForecastSiteRead.MoveNext())
                return;
            m_ForecastSiteRead.Dispose();
            m_ForecastSiteRead = null;
        }

        private void ClearForecastSites()
        {
            m_ForecastSiteRead?.Dispose();
            m_ForecastSiteRead = null;
            m_ForecastSites.Clear();
            m_ForecastSiteClimates.Clear();
            m_ForecastClimate.Clear();
            m_ForecastClimate.ClearSiteClimate();
            m_WindUsual = default;
            m_ForecastClimateRevision = null;
            m_NextForecastClimateCheck = 0;
            m_ForecastSiteFrame = -1;
        }

        private void AdvanceForecastSites(Settings settings)
        {
            double now = UnityEngine.Time.realtimeSinceStartupAsDouble;
            var sites = m_ForecastClimate;
            bool checkInputs = now >= m_NextForecastClimateCheck || sites.ClimateFarmRefreshing;
            int frame = UnityEngine.Time.frameCount;
            if (m_ForecastSites.Count == 0 || m_ForecastSiteFrame == frame || (!checkInputs && m_ForecastSiteRead == null))
                return;
            m_ForecastSiteFrame = frame;
            long deadline = TurbineSystem.PlacementWind.ClimateDeadline(0.001);
            // Poll ECS inputs separately so most frames can spend the full slice on the yearly calculation.
            if (checkInputs)
            {
                m_NextForecastClimateCheck = now + (m_ForecastSiteRead != null ? 0.25 : OpenRefreshSeconds);
                sites.PrepareSiteClimate(m_TurbineSystem, settings, deadline);
            }
            else
                sites.AdvancePreparedSiteClimate(deadline);
            if (m_ForecastClimateRevision != sites.ClimateRevision)
            {
                m_ForecastClimateRevision = sites.ClimateRevision;
                RestartForecastSiteRead();
                m_NextOpenRefresh = 0;
            }
            if (!sites.YearReady)
                return;
            bool reading = m_ForecastSiteRead != null;
            while (m_ForecastSiteRead != null && Stopwatch.GetTimestamp() < deadline)
            {
                var site = m_ForecastSiteRead.Current;
                WindSiteClimate? estimate = null;
                if (site.Position is float3 position && EntityManager.Exists(site.Entity) &&
                    EntityManager.Exists(site.Prefab) && IsBuiltForecastSite(site.Entity))
                {
                    var rating = new WindPoweredData { m_Production = site.Production, m_MaximumWind = site.RatedWind };
                    estimate = sites.ReadBuiltSiteClimate(m_TurbineSystem, settings, site.Prefab, site.Entity,
                        position, rating, site.Heights, out bool pending, site.Boost, deadline);
                    if (pending)
                        break;
                }
                m_ForecastSiteClimates[site.Entity] = estimate;
                MoveToNextForecastSite();
            }
            if (reading && m_ForecastSiteRead == null)
                m_NextOpenRefresh = 0;
        }

        private void WriteForecastRows(JsonTextWriter json)
        {
            float current = m_CurrentWindRating > 0 ? (float)(m_CurrentWindSum / m_CurrentWindRating) : float.NaN;
            float usual = m_WindUsual.Speed;
            var scale = ForecastWindScale.Measure(m_WindScaleRatings, current, usual, m_BoostWind);
            json.WritePropertyName("windScale");
            json.WriteStartObject();
            json.WritePropertyName("current");
            json.WriteValue(Known(current));
            json.WritePropertyName("connected");
            json.WriteValue(m_ConnectedWind);
            json.WritePropertyName("usualSpeed");
            json.WriteValue(Known(usual));
            WriteMegawatts(json, "usualOutput", m_WindUsual.Output);
            json.WritePropertyName("pending");
#if TESTCONTROL
            json.WriteValue(m_ProbeHour?.SitesPending ?? (m_ForecastSiteRead != null));
#else
            json.WriteValue(m_ForecastSiteRead != null);
#endif
            json.WritePropertyName("weak");
            json.WriteValue(scale.Weak);
            json.WritePropertyName("good");
            json.WriteValue(scale.Good);
            json.WritePropertyName("slowing");
            json.WriteValue(Known(scale.Slowing > 0f ? scale.Slowing : float.NaN));
            json.WritePropertyName("stop");
            json.WriteValue(Known(scale.Stop > 0f ? scale.Stop : float.NaN));
            json.WritePropertyName("end");
            json.WriteValue(scale.End);
            json.WritePropertyName("reason");
            double maximum = m_LiveWind.Weather.Input;
            json.WriteValue(scale.Zone(current, maximum > 0 && m_NowWind >= 0.995 * maximum));
            json.WriteEndObject();

            WriteMegawatts(json, "possibleSolar", math.isfinite(m_PossibleSolar) ? m_PossibleSolar : null);
            json.WritePropertyName("night");
            json.WriteValue(m_CurrentSolarLight.Sine <= 0f);
        }

        private void WriteChartDemand(JsonTextWriter json, double day)
        {
            if (!m_PowerFlow.ready)
                return;
            double? predicted = m_PowerFrame.HasValue ? PredictedDemandAt(day) : null;
            WriteMegawatts(json, "demand", predicted ?? math.max(0, m_PowerStatistics.consumption));
            json.WritePropertyName("demandCurrent");
            json.WriteValue(!predicted.HasValue);
        }
    }
}
