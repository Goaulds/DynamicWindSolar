using System;
using System.Collections.Generic;
using System.Diagnostics;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class TurbineSystem
    {
        internal sealed partial class PlacementWind
        {
            private readonly Dictionary<(Entity Prefab, float Rated, float CutOut, bool Differences), CurveWork> m_MapCurves = new();
            private AnnualWind m_MapWeather;
            private AnnualWindClasses m_MapClasses;
            private IEnumerator<int> m_MapClassesBuild;

            private sealed class CurveWork
            {
                internal AnnualWindCurve Curve;
                internal IEnumerator<int> Coarse, Fine;
            }

            internal sealed class MapEstimate
            {
                private readonly AnnualWindMapEstimator m_Map = new();
                private readonly List<AnnualWindClasses.SourceActivity> m_CoarseActivity = new();
                private readonly List<AnnualWindClasses.SourceActivity> m_RefinedActivity = new();
                private IEnumerator<int> m_ActivityBuild;
                private CurveWork m_Curve;
                private ClimateActivity m_StormActivity;
                private uint m_ActivityClimate;
                private Entity m_ActivityOriginal;
                private (float Height, float Diameter) m_Dimensions;
                internal bool Refined { get; private set; }

                internal void Clear()
                {
                    m_ActivityBuild?.Dispose();
                    m_ActivityBuild = null;
                    m_CoarseActivity.Clear();
                    m_RefinedActivity.Clear();
                    m_StormActivity = null;
                    m_Curve = null;
                    Refined = false;
                }

                internal void SelectInputs(uint climate, Entity original, bool exclusionsChanged)
                {
                    if (m_ActivityClimate != climate || m_ActivityOriginal != original || exclusionsChanged)
                    {
                        Clear();
                        m_ActivityClimate = climate;
                        m_ActivityOriginal = original;
                    }
                    m_Curve = null;
                    Refined = false;
                }

                internal bool Prepare(PlacementWind sites, TurbineSystem turbines, Entity prefab, Entity original,
                    WindPoweredData rated, (float Site, float Prefab) heights, HashSet<Entity> deleting, long deadline)
                {
                    sites.SelectClimateExclusions(original, deleting);
                    if (m_Curve != null)
                        return true;
                    var version = sites.m_ClimateVersion.Value;
                    float heightRatio = heights.Prefab / heights.Site;
                    float windRating = rated.m_MaximumWind * heightRatio;
                    if (!(windRating > 0f) || !math.isfinite(windRating))
                        return false;
                    float cutOut = sites.SiteCutOut(turbines, prefab, heightRatio);
                    m_Dimensions = version.Shadow > 0f ? turbines.WakeDimensions(original, prefab) : default;
                    m_Curve = sites.ReadMapCurve(prefab, windRating, cutOut, version.Differences, deadline);
                    Refined = m_Curve != null && m_Curve.Fine == null;
                    return m_Curve != null;
                }

                internal bool Refine(long deadline) => AdvanceBatches(ref m_Curve.Fine, deadline);

                internal void UseRefinedCurve() => Refined = true;

                internal bool TryOutput(PlacementWind sites, TurbineSystem turbines, Settings settings,
                    Entity original, float3 position, HashSet<Entity> deleting, long deadline, out float percent)
                {
                    percent = float.NaN;
                    var version = sites.m_ClimateVersion.Value;
                    float2 wind = turbines.m_Weather.ReadSiteWind(position, settings.DynamicWind).Wind;
                    float baseWind = math.length(wind);
                    if (!math.isfinite(baseWind))
                        return true;
                    float difference = version.Differences ? TurbineWind.SmallDifference(position) : 1f;
                    var target = new WindFarm.Site(original, position, m_Dimensions, wind, 0f);
                    var farm = sites.m_ClimateFarm;
                    var activity = Refined ? m_RefinedActivity : m_CoarseActivity;
                    m_Map.FindNeighbours(farm, target, original, deleting);
                    if (m_Map.Nearby.Count > 0)
                    {
                        if (Refined && m_StormActivity == null)
                        {
                            m_StormActivity = sites.ReadClimateActivity(m_Map.Nearby, version.Shadow, original, deleting, true,
                                deadline, out bool pending);
                            if (pending)
                                return false;
                        }
                        if (!PrepareActivity(sites, activity, deadline))
                            return false;
                    }
                    percent = 100f * m_Map.Output(farm, target, sites.m_MapClasses, m_Curve.Curve, activity,
                        baseWind, difference, version.Shadow, coarse: !Refined);
                    return true;
                }

                private bool PrepareActivity(PlacementWind sites, List<AnnualWindClasses.SourceActivity> activity, long deadline)
                {
                    if (!AdvanceBatches(ref m_ActivityBuild, deadline))
                        return false;
                    foreach (int i in m_Map.Nearby)
                    {
                        while (activity.Count <= i)
                            activity.Add(null);
                        if (activity[i] != null)
                            continue;
                        var source = sites.m_ClimateSources[i];
                        int index = i;
                        Func<int, float> history = Refined && m_StormActivity?.TracksStorm(index) == true
                            ? sample => m_StormActivity.At(index, sample) : null;
                        if (Refined && history == null && i < m_CoarseActivity.Count && m_CoarseActivity[i] != null)
                        {
                            activity[i] = m_CoarseActivity[i];
                            continue;
                        }
                        activity[i] = new AnnualWindClasses.SourceActivity();
                        m_ActivityBuild = sites.m_MapClasses.BuildActivity(source.Wind, source.Rated, history, activity[i]);
                        if (!AdvanceBatches(ref m_ActivityBuild, deadline))
                            return false;
                    }
                    return true;
                }
            }

            private CurveWork ReadMapCurve(Entity prefab, float rated, float cutOut, bool differences, long deadline)
            {
                if (m_MapWeather != m_AnnualWind)
                {
                    ClearMapCurves();
                    m_MapWeather = m_AnnualWind;
                    m_MapClasses = new AnnualWindClasses(m_AnnualWind);
                    m_MapClassesBuild = m_MapClasses.Build();
                }
                if (!AdvanceBatches(ref m_MapClassesBuild, deadline))
                    return null;
                var key = (prefab, rated, cutOut, differences);
                if (!m_MapCurves.TryGetValue(key, out var work))
                {
                    var curve = new AnnualWindCurve(m_AnnualWind, m_MapClasses, rated, cutOut, differences);
                    work = new CurveWork
                    {
                        Curve = curve,
                        Coarse = curve.BuildCoarse(m_MapClasses),
                        Fine = curve.HasStormTable ? curve.Refine(m_MapClasses) : null
                    };
                    m_MapCurves.Add(key, work);
                }
                return AdvanceBatches(ref work.Coarse, deadline) ? work : null;
            }

            private static bool AdvanceBatches(ref IEnumerator<int> build, long deadline)
            {
                while (build != null && Stopwatch.GetTimestamp() < deadline)
                {
                    if (build.MoveNext())
                        continue;
                    build.Dispose();
                    build = null;
                }
                return build == null;
            }

            internal void ClearMapCurves()
            {
                m_MapWeather = null;
                m_MapClasses = null;
                m_MapClassesBuild?.Dispose();
                m_MapClassesBuild = null;
                foreach (var work in m_MapCurves.Values)
                {
                    work.Coarse?.Dispose();
                    work.Fine?.Dispose();
                }
                m_MapCurves.Clear();
            }
        }
    }
}
