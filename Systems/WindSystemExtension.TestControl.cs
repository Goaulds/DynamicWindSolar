#if TESTCONTROL
using System;
using System.IO;
using Game.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class WindSystemExtension
    {
        private struct FieldCounts
        {
            private int m_Total, m_Over30, m_Over60, m_Over90, m_Weak;
            private double m_Cubes;

            internal void Add(float2 wind, float2 direction, float weak)
            {
                float speed = math.length(wind);
                if (!math.isfinite(speed))
                    return;
                m_Total++;
                m_Cubes += Cube(speed);
                if (speed < weak)
                    m_Weak++;
                if (speed <= 0f)
                    return;
                float projection = math.dot(wind, direction);
                if (projection < 0.8660254f * speed)
                    m_Over30++;
                if (projection < 0.5f * speed)
                    m_Over60++;
                if (projection < 0f)
                    m_Over90++;
            }

            public override string ToString() => m_Total == 0 ? "n/a" : FormattableString.Invariant(
                $"{m_Over30 / (double)m_Total:P1}/{m_Over60 / (double)m_Total:P1}/{m_Over90 / (double)m_Total:P1}/{m_Weak / (double)m_Total:P1} (n={m_Total}, mean v^3={m_Cubes / m_Total:G6})");
        }

        private struct LandscapeCounts
        {
            private int m_Count;
            private double m_Relief, m_OldSpeed, m_NewSpeed;

            public void Add(float relief, float2 oldWind, float2 newWind)
            {
                float oldSpeed = math.length(oldWind), newSpeed = math.length(newWind);
                if (!math.isfinite(oldSpeed) || !math.isfinite(newSpeed))
                    return;
                m_Count++;
                m_Relief += relief;
                m_OldSpeed += oldSpeed;
                m_NewSpeed += newSpeed;
            }

            public override string ToString() => m_Count == 0 ? "n/a" : FormattableString.Invariant(
                $"{m_OldSpeed / m_Count:F4} -> {m_NewSpeed / m_Count:F4} (mean relief={m_Relief / m_Count:F3}, n={m_Count})");
        }

        private void DumpWindField(bool compress, float cosine, float sine)
        {
            try
            {
                m_WindMapJob.Complete();
                var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData();
                var water = World.GetExistingSystemManaged<WaterSystem>().GetSurfacesData(out var writer);
                writer.Complete();
                var field = m_WindField[0];
                float2 direction = RotateWind(field.Direction, cosine, sine);
                float weak = 0.3f * Strength * field.Median;
                using var oldMap = new NativeList<Wind>(m_WindMapCells.Length, Allocator.Temp);
                using var newMap = new NativeList<Wind>(m_WindMapCells.Length, Allocator.Temp);
                FieldCounts oldWater = default, newWater = default, oldLand = default, newLand = default;
                LandscapeCounts sea = default, flat = default, hills = default;
                using (var csv = new StreamWriter(TestControl.WindDumpPath))
                {
                    csv.WriteLine("cell,x,z,terrain_height,water_depth,original_x,original_z,old_x,old_z,new_x,new_z,relief,offshore,exposure");
                    for (int i = 0; i < m_WindMapCells.Length; i++)
                    {
                        float2 original = m_WindMapCells[i].Original.m_Wind;
                        float2 site = compress ? CompressSiteWind(original) : original;
                        float2 oldWind = Strength * RotateWind(site, cosine, sine);
                        float2 newWind = m_WindMapCells[i].Written.m_Wind;
                        oldMap.Add(new Wind { m_Wind = oldWind });
                        newMap.Add(new Wind { m_Wind = newWind });

                        float3 position = WindSystem.GetCellCenter(i);
                        float height = terrain.isCreated ? TerrainUtils.SampleHeight(ref terrain, position) : float.NaN;
                        float depth = water.depths.hasDepths ? WaterUtils.SampleDepth(ref water, position) : float.NaN;
                        var landscape = m_WindLandscape[i];
                        csv.WriteLine(FormattableString.Invariant(
                            $"{i},{position.x:R},{position.z:R},{height:R},{depth:R},{original.x:R},{original.y:R},{oldWind.x:R},{oldWind.y:R},{newWind.x:R},{newWind.y:R},{landscape.Relief:R},{landscape.Offshore:R},{landscape.Crest:R}"));
                        if (landscape.Offshore >= 0.95f)
                            sea.Add(landscape.Relief, oldWind, newWind);
                        else if (landscape.Flat >= 0.85f)
                            flat.Add(landscape.Relief, oldWind, newWind);
                        else if (landscape.Land == 1f && landscape.Relief >= 0.5f)
                            hills.Add(landscape.Relief, oldWind, newWind);
                        if (depth > 0.1f)
                        {
                            oldWater.Add(oldWind, direction, weak);
                            newWater.Add(newWind, direction, weak);
                        }
                        else if (math.isfinite(depth))
                        {
                            oldLand.Add(oldWind, direction, weak);
                            newLand.Add(newWind, direction, weak);
                        }
                    }
                }

                float meanSpeed = math.length(field.Mean);
                float ratio = field.Median > 0f || meanSpeed > 0f ? meanSpeed / field.Median : 0f;
                Mod.Log.Info(FormattableString.Invariant(
                    $"Test control | wind-field.csv | M=({field.Mean.x:R},{field.Mean.y:R}), Mhat=({field.Direction.x:R},{field.Direction.y:R}), |mean|/median={ratio:F3}, median={field.Median:R}, turn={DirectionChange:F1}° | >30/>60/>90/<30% median, old -> new | water {oldWater} -> {newWater} | land {oldLand} -> {newLand}"));
                Mod.Log.Info($"Test control | wind-field.csv | mean speed, old -> {m_WindFieldMode} | open sea {sea} | flat land {flat} | hills {hills}");
                World.GetExistingSystemManaged<TurbineSystem>()?.LogWindFieldTurbines(oldMap.AsArray(), newMap.AsArray(),
                    m_Simulation.frameIndex, DirectionChange);
            }
            catch (Exception e)
            {
                Mod.Log.Warn($"Test control | wind dump failed: {e.Message}");
            }
        }
    }
}
#endif
