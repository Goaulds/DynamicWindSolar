using System;
using System.IO;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Prefabs;
using Game.Serialization;
using Game.Simulation;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class WindSystemExtension : GameSystemBase, IPreSerialize
    {
        internal const int UpdateInterval = WeatherModel.WindReadInterval;
        internal const float FramesPerDay = WeatherModel.FramesPerDay;

        // The speed conversion uses 45 km/h at the map's common sampling height.
        internal const float ReferenceMapWind = 0.40f;
        // Local wind turns at most asin(1 / weight), or 50°, away from the prevailing direction.
        internal const float PrevailingWeight = 1.305f;
        private const float SiteGainKnee = 1.11f;
        private const float SiteGainLimit = 1.40f;
        private const double PassingCloudNoiseScale = 32.0;
        private const float PassingCloudSeed = 129.7f;

        private struct WindMapCell
        {
            public Wind Original;
            public Wind Written;
        }

        private struct WindField
        {
            public float2 Mean;
            public float2 Direction;
            public float Median;
            public float MeanCube;
        }

        [BurstCompile(FloatMode = FloatMode.Strict)]
        private partial struct ScaleWindJob : IJob
        {
            private const int SpeedBins = 120;
            // Float exponent and the top three mantissa bits give eight bins per octave from 2^-10.
            private const int FirstSpeedBin = (127 - 10) << 3;

            public NativeArray<Wind> Map;
            public NativeArray<WindMapCell> Cells;
            public NativeArray<WindField> Field;
            [ReadOnly] public NativeArray<LandscapeCell> Landscape;
            public int LandscapeWidth;
            public bool UseLandscape;
            // Off in Classic and in the survey of the map, which keep the 1.4.1 hills.
            public bool WindyHilltops;
            public bool HasPrevious;
            public bool Compress;
            public float2 ConstantWind;
            public float Strength;
            public float Cosine;
            public float Sine;
#if TESTCONTROL
            public float PrevailingWeight;
#endif

            public void Execute()
            {
                double2 sum = default;
                double cubeSum = 0;
                int count = 0;
                FixedList512Bytes<int> speeds = default;
                speeds.Length = SpeedBins;
                for (int i = 0; i < Map.Length; i++)
                {
                    Wind current = Map[i];
                    WindMapCell cell = HasPrevious ? Cells[i] : default;
                    Wind original = HasPrevious && SameWind(current, cell.Written) ? cell.Original : current;
                    float2 site = Compress ? CompressSiteWind(original.m_Wind) : original.m_Wind;
                    Cells[i] = new WindMapCell { Original = original, Written = new Wind { m_Wind = site } };
                    float speed = math.length(original.m_Wind);
                    if (!math.isfinite(speed))
                        continue;

                    // Keep bins for zero, positive speeds below the range, and speeds at or above the top.
                    int bin = speed == 0f ? 0 : math.clamp((int)(math.asuint(speed) >> 20) - FirstSpeedBin + 2, 1, SpeedBins - 1);
                    speeds[bin]++;
                    sum += (double2)original.m_Wind;
                    cubeSum += Cube(math.length(site));
                    count++;
                }

                int medianBin = 0;
                int rank = (count + 1) / 2;
                while (rank > speeds[medianBin])
                    rank -= speeds[medianBin++];
                float median = medianBin == 0 ? 0f : math.asfloat(((medianBin + FirstSpeedBin - 2) << 20) + (1 << 19));
                float2 mean = (float2)(sum / math.max(1, count));
                float meanCube = (float)(cubeSum / math.max(1, count));
                float2 previous = Field[0].Direction;
                var field = new WindField
                {
                    Mean = mean, Median = median,
                    Direction = PrevailingDirection(mean, median, previous, ConstantWind),
                    MeanCube = count > 0 ? meanCube : Cube(ReferenceMapWind)
                };
                Field[0] = field;

                bool shapeLandscape = UseLandscape && field.MeanCube > 0f;
                float2 balance = shapeLandscape ? PrepareLandscapeSpeeds(field) : default;
                for (int i = 0; i < Map.Length; i++)
                {
                    WindMapCell cell = Cells[i];
                    float2 site = cell.Written.m_Wind;
                    if (shapeLandscape)
                    {
                        // Interpolate the sine of the turn limit from 20° to 50°.
                        float inverseWeight = math.lerp(0.34202015f, 1f / WindSystemExtension.PrevailingWeight,
                            math.smoothstep(0.08f, 0.90f, Landscape[i].Relief) * (1f - Landscape[i].Offshore));
                        float scale = Landscape[i].Land > 0f ? balance.y : 1f;
                        float speed = CubeRoot(site.x * (1f + balance.x * site.y) * scale);
                        site = speed * ShapeDirection(cell.Original.m_Wind, field, 1f / inverseWeight);
                    }
#if TESTCONTROL
                    else if (PrevailingWeight > 0f)
#else
                    else
#endif
                        site = ShapeWind(cell.Original.m_Wind, site, field, PrevailingWeight);
                    cell.Written = new Wind { m_Wind = Strength * RotateWind(site, Cosine, Sine) };
                    Cells[i] = cell;
                    Map[i] = cell.Written;
                }
            }
        }

        // The panel measures compass heading from +y toward +x.
        private static float2 RotateWind(float2 wind, float cosine, float sine) =>
            new float2(wind.x * cosine + wind.y * sine, wind.y * cosine - wind.x * sine);

        private static float Cube(float value) => value * value * value;

        private static float CubeRoot(float value) => math.pow(value, 1f / 3f);

        private static float2 PrevailingDirection(float2 mean, float median, float2 previous, float2 constantWind)
        {
            bool hasPrevious = math.lengthsq(previous) > 0f;
            float weak = math.max(0.00001f, 0.2f * median);
            if (math.lengthsq(mean) <= weak * weak)
            {
                if (hasPrevious)
                    return previous;
                return math.isfinite(math.lengthsq(constantWind))
                    ? math.normalizesafe(constantWind, new float2(0f, 1f)) : new float2(0f, 1f);
            }

            float2 direction = math.normalize(mean);
            if (!hasPrevious || math.dot(previous, direction) >= 0.9659258f) // cos(15°)
                return direction;

            float turn = math.atan2(previous.y * direction.x - previous.x * direction.y, math.dot(previous, direction));
            math.sincos(math.clamp(turn, -math.PI / 12f, math.PI / 12f), out float sine, out float cosine);
            return math.normalize(RotateWind(previous, cosine, sine));
        }

        private static float2 ShapeDirection(float2 original, WindField field, float weight)
        {
            float squared = math.lengthsq(original);
            // Fade out direction at a calm core.
            float calm = math.max(0.00001f, 0.1f * field.Median);
            float2 local = math.isfinite(squared) ? original * math.rsqrt(squared + calm * calm) : default;
            return math.normalize(weight * field.Direction + local);
        }

        private static float ShapedCube(float2 site, WindField field)
        {
            // A 40% floor relative to the cubic-mean speed, with the old map's mean cube conserved.
            float speed = math.length(site);
            return math.isfinite(speed) ? math.lerp(Cube(speed), field.MeanCube, 0.064f) : field.MeanCube;
        }

        private static float2 ShapeWind(float2 original, float2 site, WindField field, float weight) =>
            CubeRoot(ShapedCube(site, field)) * ShapeDirection(original, field, weight);

        private static bool SameWind(Wind first, Wind second) =>
            math.all(math.asuint(first.m_Wind) == math.asuint(second.m_Wind));

        private static float2 CompressSiteWind(float2 wind)
        {
            const float knee = ReferenceMapWind * SiteGainKnee;
            float squared = math.lengthsq(wind);
            if (squared <= knee * knee || !math.isfinite(squared))
                return wind;

            // Both the local wind and its reference get the weather multiplier after this step.
            float gain = math.sqrt(squared) / ReferenceMapWind;
            float excess = math.max(0f, gain - SiteGainKnee);
            float scale = 1f + math.sqrt(excess / (SiteGainLimit - SiteGainKnee));
            return wind * ((SiteGainKnee + excess / (scale * scale)) / gain);
        }

        private WindSystem m_Wind;
        private WindSimulationSystem m_WindSimulation;
        private NativeArray<WindMapCell> m_WindMapCells;
        private NativeArray<WindField> m_WindField;
        private NativeArray<Wind> m_WrittenWindMap;
        private JobHandle m_WindMapJob;
        private bool m_WindMapNeedsResume;
        private SaveGameSystem m_SaveGame;
        private ClimateSystem m_Climate;
        private PlanetarySystem m_Planet;
        private TimeSystem m_Time;
        internal SolarTracking Tracking { get; } = new SolarTracking();
        private SimulationSystem m_Simulation;
        private EntityQuery m_ElectricityParameters;
        private readonly SeasonalClimate m_SeasonalClimate = new SeasonalClimate();

        private float m_CloudIncrease;
        private bool m_OwnsCloudOverride;
        private float m_PreviousCloudOverride;
        private float m_CloudOverrideWritten;
        private float m_CloudBeforeOverride;
        private uint? m_CloudValueWriteFrame;
        private float m_NaturalCloudValue;
        private float m_CloudValueWritten;
        private bool m_SolarCloudsWritten;
        private bool m_HazardOverrideSuspended;
        private (uint Frame, float Previous, float Natural, bool TemporaryWrite)? m_HazardCloudValue;
        private (float Natural, float Effective)? m_LastSolarClouds;
        private (uint Frame, float Date, float Clouds, WeatherModel.Sample Sample)? m_LastWeather;
        private (bool Dynamic, int Strength, int Variation, int Direction, int Offset, bool Seasonal, bool Fronts,
            WindBalanceMode Balance) m_WindSettings;
        private uint? m_LoggedFrontSlot;
        private bool m_Loaded;
        private uint? m_LastFrame;
        private Guid m_Session;

        private Entity m_SolarParameters;
        private float m_OriginalSolarPenalty;
        private float m_SolarPenaltyWritten;
        private bool m_SolarPenaltyCleanupPending;
#if TESTCONTROL
        private TestControl.WindFieldMode m_WindFieldMode;
#endif

        internal float Strength { get; private set; } = float.NaN;
        internal float DirectionChange { get; private set; }
        internal bool WindChangingQuickly { get; private set; }
        internal bool FrontActive { get; private set; }
        internal uint FrontSeed { get; private set; }
        internal float ClimateDate => SeasonalClimate.WrapDate((float)m_Climate.currentDate);
        internal Entity ClimateEntity => m_Climate.currentClimate;

        internal ForecastSystem.ForecastWeather FutureWeather(Settings settings, float? cloudOverride) =>
            new ForecastSystem.ForecastWeather(m_Climate, World.GetExistingSystemManaged<PrefabSystem>(), this,
                m_Time.daysPerYear, settings, cloudOverride);

        internal (float Natural, float Effective) SolarClouds
        {
            get
            {
                if (m_LastSolarClouds is { } clouds)
                    return clouds;

                // UI and paused mixed turbines can need solar input before the first production tick.
                float natural = ReadNaturalCloudValue();
                float cover = FrontActive && math.isfinite(natural) &&
                    !FeatureFailures.Disabled(Feature.FrontClouds) && !ForeignCloudOverride.HasValue
                    ? math.max(natural, math.min(1f, natural + m_CloudIncrease)) : natural;
                var settings = Mod.Options;
                return (natural, settings != null && !FeatureFailures.Disabled(Feature.Solar)
                    ? AdjustSolarClouds(settings, cover) : cover);
            }
        }

        internal float CurrentClearSun() => ForecastSystem.ReadCurrentSun(m_Planet);

        internal SolarLight CurrentSolarLight(bool tracking)
        {
            var (sine, intensity) = ForecastSystem.ReadSolarLight(m_Planet);
            bool fixedDaylight = SolarTracking.HasFixedDaylight;
            var k = tracking && !fixedDaylight
                ? Tracking.Coefficients(math.radians(m_Planet.latitude), m_Planet.dayOfYear, math.frac(m_Time.normalizedTime),
                    m_Time.daysPerYear, m_Simulation.frameIndex / (double)FramesPerDay, 0)
                : null;
            return new SolarLight(math.max(0f, sine ?? 0f), math.saturate(intensity), k, fixedDaylight);
        }

        internal float CurrentSolarFraction(bool forProduction = false) => ApplySolarCover(CurrentClearSun(), forProduction);

        internal float ReadProductionSunlight()
        {
            var (sine, intensity) = ForecastSystem.ReadSolarLight(m_Planet);
            float transmission = math.lerp(1f, 1f - ReadSolarPenalty(), m_Climate.cloudiness.value);
            return math.saturate(math.max(0f, sine ?? 0f) * intensity * transmission);
        }

        internal float ApplySolarCover(float sun, bool forProduction = false)
        {
            if (sun == 0f)
                return 0f;
            float penalty = ReadSolarPenalty();
            float clouds = forProduction ? m_Climate.cloudiness.value : SolarClouds.Effective;
            return SolarFraction(sun, clouds, penalty);
        }

        internal float ReadSolarPenalty()
        {
            m_ElectricityParameters.CompleteDependency();
            return m_ElectricityParameters.CalculateEntityCount() == 1
                ? m_ElectricityParameters.GetSingleton<ElectricityParameterData>().m_CloudinessSolarPenalty : float.NaN;
        }

        internal Entity HighVoltageWarningPrefab()
        {
            m_ElectricityParameters.CompleteDependency();
            return m_ElectricityParameters.CalculateEntityCount() == 1
                ? m_ElectricityParameters.GetSingleton<ElectricityParameterData>().m_HighVoltageNotConnectedPrefab : Entity.Null;
        }

        internal static float SolarFraction(float sun, float clouds, float penalty) =>
            sun == 0f ? 0f : math.isfinite(sun) && math.isfinite(clouds) && math.isfinite(penalty)
                ? math.saturate(sun * (1f - math.saturate(clouds) * math.saturate(penalty))) : float.NaN;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Wind = World.GetOrCreateSystemManaged<WindSystem>();
            m_WindSimulation = World.GetOrCreateSystemManaged<WindSimulationSystem>();
            m_WindTerrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_WindWater = World.GetOrCreateSystemManaged<WaterSystem>();
            m_MapWaterSources = GetEntityQuery(ComponentType.ReadOnly<Game.Simulation.WaterSourceData>(),
                ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Owner>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            m_SaveGame = World.GetOrCreateSystemManaged<SaveGameSystem>();
            m_Climate = World.GetOrCreateSystemManaged<ClimateSystem>();
            m_Planet = World.GetOrCreateSystemManaged<PlanetarySystem>();
            m_Time = World.GetOrCreateSystemManaged<TimeSystem>();
            m_Simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_ElectricityParameters = GetEntityQuery(ComponentType.ReadOnly<ElectricityParameterData>());
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => UpdateInterval;

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            m_Loaded = false;
            m_LastFrame = null;
            m_Session = Guid.Empty;
            FrontSeed = 0;
            LastWindFrame = 0;
            Strength = float.NaN;
            TypicalWindKmH = float.NaN;
            m_WindBaselinePath = null;
            m_NextWindSurvey = 0;
            ResetSiteWind();
            m_MeasureWindPending = false;
            DirectionChange = 0f;
            m_LastWeather = null;
            m_SeasonalClimate.Reset();
            Tracking.Clear();
#if TESTCONTROL
            TestControl.Clear();
#endif
            ApplySettings(null);
            base.OnGamePreload(purpose, mode);
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_Loaded = mode.IsGame();
            m_MeasureWindPending = mode.IsGameOrEditor();
            if (m_Loaded)
                LoadWindBaseline();
            TryMeasureTypicalWind(retryAfterLoad: true);
        }

        protected override void OnDestroy()
        {
            ResetSiteWind();
            ApplySettings(null);
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Wind);
#endif
            if (SaveInProgress)
                return;

            RetrySolarPenaltyCleanup();
            var settings = Mod.Options;
            if (settings == null)
                return;

            uint frame = m_Simulation.frameIndex;
            CheckTimeline(frame);
            ReleaseSolarCloudValue();
            ReleaseFrontCloudOverride();
#if TESTCONTROL
            TestControl.Poll(frame / (double)FramesPerDay, m_Time.normalizedTime);
#endif
            TryUpdateWind(settings, frame);
            RefreshSolarPenalty(settings);
            World.GetExistingSystemManaged<TurbineSystem>()?.ApplyHubHeight(settings.HubHeight);
        }

        internal bool SaveInProgress => m_SaveGame.Enabled;

        internal bool WindMapNeedsResume => m_WindMapNeedsResume;

        internal bool WindReady => m_LastWeather.HasValue && !m_WindMapNeedsResume && math.isfinite(Strength);

        internal bool HasRegionalWind(Settings settings, uint frame) =>
            WindReady && LastWindFrame <= frame && frame - LastWindFrame <= 2u * UpdateInterval &&
            m_WindSettings == WindSettings(settings);

        internal uint? RegionalFrontSlot => m_LastWeather?.Sample.ActiveFront?.Slot;

        internal void RefreshSolarPenalty(Settings settings)
        {
            if (!m_SolarPenaltyCleanupPending && !FeatureFailures.Disabled(Feature.Solar))
            {
                try
                {
                    ApplySolarPenalty(settings);
                }
                catch (Exception e)
                {
                    DisableSolar(e);
                }
            }
        }

        // Lets the turbines react to each new wind map once.
        internal uint WindVersion { get; private set; }
        internal uint LastWindFrame { get; private set; }

        internal void CheckTimeline(uint frame)
        {
            bool rollback = m_LastFrame.HasValue && frame < m_LastFrame.Value;
            m_LastFrame = frame;
            Guid session = m_Loaded ? Game.PSI.Telemetry.GetCurrentSession() : Guid.Empty;
            uint seed = session == m_Session ? FrontSeed : HashSession(session);
            m_Session = session;
            if (!rollback && seed == FrontSeed)
                return;

            FrontSeed = seed;
            ReleaseSolarCloudValue();
            ReleaseFrontCloudOverride();
            EndFront(frame / (double)FramesPerDay);
            m_LastWeather = null;
            m_LastSolarClouds = null;
            if (rollback)
            {
                Strength = float.NaN;
                LastWindFrame = 0;
                m_WindMapNeedsResume = false;
                m_WindMapJob.Complete();
                if (m_WindField.IsCreated)
                    m_WindField[0] = default;
#if TESTCONTROL
                TestControl.Clear();
#endif
                World.GetExistingSystemManaged<TurbineSystem>()?.ResetWeatherHistory();
            }
            World.GetExistingSystemManaged<ForecastSystem>()?.ResetWeatherHistory(rollback);
        }

        private static uint HashSession(Guid session)
        {
            if (session == Guid.Empty)
                return 0;
            uint hash = 2166136261u;
            foreach (byte value in session.ToByteArray())
                hash = unchecked((hash ^ value) * 16777619u);
            return hash == 0 ? 1u : hash;
        }

        internal SeasonalClimate ReadSeasonalClimate()
        {
            var (latitude, longitude) = MapLocation();
            m_SeasonalClimate.UpdateLocation(latitude, longitude);
            return m_SeasonalClimate;
        }

        // Other mods can move the sun by overwriting the planet's coordinates, so the seasons follow the map's own climate.
        internal (float Latitude, float Longitude) MapLocation()
        {
            if (Mod.Options?.WindBalance == WindBalanceMode.Classic)
                return (m_Planet.latitude, m_Planet.longitude);

            Unity.Entities.Entity climate = m_Climate.currentClimate;
            if (climate != Unity.Entities.Entity.Null &&
                World.GetExistingSystemManaged<Game.Prefabs.PrefabSystem>() is { } prefabs &&
                prefabs.TryGetPrefab(climate, out Game.Prefabs.PrefabBase prefab) &&
                prefab is Game.Prefabs.Climate.ClimatePrefab source)
                return (source.m_Latitude, source.m_Longitude);
            return (m_Planet.latitude, m_Planet.longitude);
        }

        private static (bool Dynamic, int Strength, int Variation, int Direction, int Offset, bool Seasonal, bool Fronts,
            WindBalanceMode Balance)
            WindSettings(Settings settings) => (settings.DynamicWind, settings.WindStrength, settings.WindVariation,
                settings.WindDirectionRange, settings.PrevailingDirectionOffset, settings.SeasonalWind, settings.WeatherFronts,
                settings.WindBalance);

        private bool TryUpdateWind(Settings settings, uint frame)
        {
            var map = m_Wind.GetMap(readOnly: true, out _);
            if (!map.IsCreated || map.Length == 0)
                return false;

            TryMeasureTypicalWind();
            double day = frame / (double)FramesPerDay;
            float date = ClimateDate;
            float natural = ReadNaturalCloudValue();
            var weather = WeatherModel.Evaluate(day, date, settings, natural, ReadSeasonalClimate(), Balance(settings), FrontSeed);
            WindChangingQuickly = weather.ActiveFront.HasValue;
            if (m_LastWeather is { } previous)
            {
                // Compare against a 5% strength change or a five-degree turn in 15 game minutes.
                float interval = 96f * math.max((uint)UpdateInterval, frame - previous.Frame) / FramesPerDay;
                float turn = UnityEngine.Mathf.DeltaAngle(math.degrees(previous.Sample.Angle), math.degrees(weather.Angle));
                WindChangingQuickly = math.abs(weather.Strength - previous.Sample.Strength) > 0.05f * previous.Sample.Strength * interval ||
                    math.abs(turn) > 5f * interval;
            }
            m_LastWeather = (frame, date, natural, weather);
            m_WindSettings = WindSettings(settings);
            bool wasFrontActive = FrontActive;
            if (weather.ActiveFront is WeatherModel.Front front)
            {
                m_CloudIncrease = weather.CloudIncrease;
                ApplyFrontClouds(refresh: false);
                FrontActive = true;
                if (m_LoggedFrontSlot != front.Slot)
                {
                    LogFrontEnd(day);
                    m_LoggedFrontSlot = front.Slot;
                    Mod.Log.Info(FormattableString.Invariant(
                        $"Weather front started on day {day:R}. Slot={front.Slot}, peak wind={front.PeakStrength:R}, turn={front.Turn:R}°."));
                }
            }
            else
            {
                EndFront(day);
            }
            Strength = weather.Strength;
            DirectionChange = math.degrees(weather.Angle);
            ApplyWindMap(weather.Angle, settings.DynamicWind, settings.WindBalance != WindBalanceMode.Classic);
            LastWindFrame = frame;
            WindVersion++;

            if (!wasFrontActive && settings.ShowNotifications && weather.ActiveFront.HasValue)
                World.GetExistingSystemManaged<ForecastSystem>()?.RefreshForecastOnWeatherChange();
            return true;
        }

        private void ApplyWindMap(float angle, bool compress, bool windyHilltops)
        {
            var map = m_Wind.GetMap(readOnly: false, out var accesses);
            if (!map.IsCreated || map.Length == 0)
                return;
            if (!m_WindField.IsCreated || !m_WindMapCells.IsCreated || m_WindMapCells.Length != map.Length)
            {
                DisposeWindMapCells();
                m_WindMapCells = new NativeArray<WindMapCell>(map.Length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                m_WindField = new NativeArray<WindField>(1, Allocator.Persistent);
            }
            UpdateWindLandscape(map.Length);

            // WindSystem copies from the separate solver buffer. Reuse an original if our previous write is still there.
            math.sincos(angle, out float sine, out float cosine);
            var job = new ScaleWindJob
            {
                Map = map, Cells = m_WindMapCells, Field = m_WindField, HasPrevious = map.Equals(m_WrittenWindMap),
                Compress = compress, ConstantWind = m_WindSimulation.constantWind,
                Strength = Strength, Cosine = cosine, Sine = sine,
                Landscape = m_WindLandscape, UseLandscape = m_LandscapeReady, WindyHilltops = windyHilltops, LandscapeWidth = m_Wind.TextureSize.x
            };
#if TESTCONTROL
            m_WindFieldMode = TestControl.WindField;
            job.UseLandscape &= m_WindFieldMode == TestControl.WindFieldMode.Land;
            job.PrevailingWeight = m_WindFieldMode switch
            {
                TestControl.WindFieldMode.Old => 0f,
                TestControl.WindFieldMode.Thirty => 2f,
                _ => PrevailingWeight
            };
#endif
            m_WindMapJob = job.Schedule(JobHandle.CombineDependencies(accesses, m_WindMapJob));
            m_WrittenWindMap = map;
            m_WindMapNeedsResume = false;
            m_Wind.AddWriter(m_WindMapJob);
            UpdateSiteWind(compress, cosine, sine);
#if TESTCONTROL
            if (m_LandscapeReady && TestControl.TakeWindDump())
                DumpWindField(compress, cosine, sine);
#endif
        }

        private bool RestoreWindMap()
        {
            if (!m_WrittenWindMap.IsCreated)
                return false;

            var map = m_Wind.GetMap(readOnly: false, out var accesses);
            JobHandle.CombineDependencies(accesses, m_WindMapJob).Complete();
            if (map.Equals(m_WrittenWindMap))
            {
                for (int i = 0; i < map.Length; i++)
                {
                    var cell = m_WindMapCells[i];
                    if (SameWind(map[i], cell.Written))
                        map[i] = cell.Original;
                }
            }
            m_WrittenWindMap = default;
            return true;
        }

        private void DisposeWindMapCells()
        {
            m_WrittenWindMap = default;
            m_WindMapJob.Complete();
            DisposeWindLandscape();
            if (m_WindMapCells.IsCreated)
                m_WindMapCells.Dispose();
            if (m_WindField.IsCreated)
                m_WindField.Dispose();
        }

        internal bool RefreshWindMap(Settings settings, bool whilePaused = false)
        {
            if (!m_Loaded || SaveInProgress || (!whilePaused && !m_WindMapNeedsResume &&
                m_LastWeather.HasValue && m_WindSettings == WindSettings(settings)))
                return false;

#if TESTCONTROL
            if (whilePaused)
                TestControl.Poll(m_Simulation.frameIndex / (double)FramesPerDay, m_Time.normalizedTime, whilePaused: true);
#endif
            bool landscapeChanged = whilePaused && m_WindLandscape.IsCreated &&
                UpdateWindLandscape(m_WindLandscape.Length, whilePaused: true);
            bool refresh = !m_LastWeather.HasValue || m_WindSettings != WindSettings(settings) || landscapeChanged;
#if TESTCONTROL
            refresh |= m_WindFieldMode != TestControl.WindField || (TestControl.WindDumpRequested && m_LandscapeReady);
#endif
            if (refresh)
            {
                uint frame = m_Simulation.frameIndex;
                CheckTimeline(frame);
                if (!TryUpdateWind(settings, frame))
                    return false;
                RefreshSolarPenalty(settings);
                return true;
            }

            if (!m_WindMapNeedsResume)
                return false;
            var map = m_Wind.GetMap(readOnly: true, out _);
            if (!map.IsCreated || map.Length == 0)
                return false;

            ApplyWindMap(m_LastWeather.Value.Sample.Angle, settings.DynamicWind, settings.WindBalance != WindBalanceMode.Classic);
            return true;
        }

        private void LogFrontEnd(double day)
        {
            uint? loggedSlot = m_LoggedFrontSlot;
            m_LoggedFrontSlot = null;
            if (loggedSlot is uint slot)
                Mod.Log.Info(FormattableString.Invariant($"Weather front ended on day {day:R}. Slot={slot}."));
        }

        private void EndFront(double day)
        {
            FrontActive = false;
            m_CloudIncrease = 0f;
            LogFrontEnd(day);
        }

        private void TrySetCloudOverride()
        {
            var clouds = m_Climate.cloudiness;
            float natural = ReadNaturalCloudValue();
            if (clouds.overrideState || m_CloudIncrease <= 0f || !math.isfinite(natural))
                return;

            float target = math.min(1f, natural + m_CloudIncrease);
            if (target <= natural)
                return;

            m_PreviousCloudOverride = clouds.overrideValue;
            m_CloudBeforeOverride = natural;
            m_OwnsCloudOverride = true;
            SetCloudOverride(target);
            m_Climate.cloudiness.overrideState = true;
        }

        private bool OwnsCloudOverride()
        {
            if (!m_OwnsCloudOverride)
                return false;
            var clouds = m_Climate.cloudiness;
            return (clouds.overrideState || m_HazardOverrideSuspended) &&
                clouds.overrideValue == m_CloudOverrideWritten;
        }

        internal float? ForeignCloudOverride =>
            m_Climate.cloudiness.overrideState && !OwnsCloudOverride() ? m_Climate.cloudiness.overrideValue : null;

        private float ReadNaturalCloudValue() => ForeignCloudOverride ?? ReadNaturalCachedCloudValue();

        private float ReadNaturalCachedCloudValue()
        {
            float value = m_Climate.cloudiness.value;
            if (OwnsCloudValue())
                value = m_NaturalCloudValue;
            // ClimateSystem can copy our override into its cached value between updates.
            return m_OwnsCloudOverride && value == m_CloudOverrideWritten ? m_CloudBeforeOverride : value;
        }

        internal void SuspendCloudsForHazards()
        {
            RestoreCloudsAfterHazards();
            bool ownsValue = OwnsCloudValue();
            if (!ownsValue && (!m_OwnsCloudOverride || ForeignCloudOverride.HasValue))
                return;

            var clouds = m_Climate.cloudiness;
            float previous = clouds.value;
            float natural = ReadNaturalCachedCloudValue();
            // The solar write can already be in progress when the hazard check runs.
            if (!previous.Equals(natural))
            {
                m_HazardCloudValue = (m_Simulation.frameIndex, previous, natural, ownsValue);
                clouds.value = natural;
            }
            if (OwnsCloudOverride())
            {
                m_HazardOverrideSuspended = true;
                clouds.overrideState = false;
            }
        }

        internal void RestoreCloudsAfterHazards()
        {
            if (!m_HazardOverrideSuspended && !m_HazardCloudValue.HasValue)
                return;

            var clouds = m_Climate.cloudiness;
            if (m_HazardOverrideSuspended)
            {
                if (!clouds.overrideState && OwnsCloudOverride())
                    clouds.overrideState = true;
                m_HazardOverrideSuspended = false;
            }
            if (m_HazardCloudValue is { } saved)
            {
                var (frame, previous, natural, temporaryWrite) = saved;
                // Cleanup or another writer may have taken over since suspension.
                if (frame == m_Simulation.frameIndex && clouds.value == natural &&
                    (temporaryWrite ? m_CloudValueWriteFrame == frame : m_OwnsCloudOverride && !ForeignCloudOverride.HasValue))
                    clouds.value = previous;
                m_HazardCloudValue = null;
            }
        }

        private void SetCloudOverride(float value)
        {
            m_Climate.cloudiness.overrideValue = value;
            m_CloudOverrideWritten = value;
        }

        internal void ApplySolarClouds(Settings settings)
        {
            RetrySolarPenaltyCleanup();
            ReleaseSolarCloudValue();
            float natural = ReadNaturalCloudValue();
            float cloudCover = FrontActive ? ApplyFrontClouds(refresh: true) : natural;
            if (!FeatureFailures.Disabled(Feature.Solar))
            {
                try
                {
                    WriteSolarCloudValue(settings, natural, cloudCover);
                    return;
                }
                catch (Exception e)
                {
                    DisableSolar(e);
                }
            }
            if (cloudCover > natural && !FeatureFailures.Disabled(Feature.FrontClouds))
            {
                try
                {
                    WriteCloudValue(natural, cloudCover, solarAdjustment: false);
                }
                catch (Exception e)
                {
                    DisableFrontClouds(e);
                }
            }
            else
                m_LastSolarClouds = (natural, natural);
        }

        private float ApplyFrontClouds(bool refresh)
        {
            float natural = ReadNaturalCloudValue();
            if (FeatureFailures.Disabled(Feature.FrontClouds))
                return natural;
            try
            {
                if (!refresh || (m_CloudIncrease > 0f && !OwnsCloudOverride()))
                    TrySetCloudOverride();
                if (refresh && math.isfinite(natural) && OwnsCloudOverride())
                {
                    float cloudCover = math.max(natural, math.min(1f, natural + m_CloudIncrease));
                    m_CloudBeforeOverride = natural;
                    SetCloudOverride(cloudCover);
                    return cloudCover;
                }
            }
            catch (Exception e)
            {
                DisableFrontClouds(e);
            }
            return natural;
        }

        private void WriteSolarCloudValue(Settings settings, float natural, float cloudCover)
        {
            float effective = AdjustSolarClouds(settings, cloudCover);
            WriteCloudValue(natural, effective, effective != cloudCover);
        }

        private float AdjustSolarClouds(Settings settings, float cloudCover)
        {
            if (!math.isfinite(cloudCover))
                return cloudCover;

            float effective = cloudCover;
            if (settings.SeasonalSunshine)
            {
                effective = math.saturate(effective + ReadSeasonalClimate().CloudShift(ClimateDate));
            }
            if (settings.PassingClouds)
            {
                double day = m_Simulation.frameIndex / (double)FramesPerDay;
                float variation = math.clamp(WeatherModel.Noise(day * PassingCloudNoiseScale, PassingCloudSeed), -1f, 1f);
                effective = math.saturate(effective + 2f * effective * (1f - effective) * variation);
            }
            return effective;
        }

        private void WriteCloudValue(float natural, float effective, bool solarAdjustment)
        {
            m_LastSolarClouds = (natural, effective);
            // With another mod's cloud override the cached value can differ even without an adjustment.
            if (!math.isfinite(natural) || (effective == natural && effective == m_Climate.cloudiness.value))
                return;

            // PowerPlantAISystem reads the cached cloud value directly.
            m_NaturalCloudValue = ForeignCloudOverride.HasValue ? m_Climate.cloudiness.value : natural;
            m_CloudValueWritten = effective;
            m_CloudValueWriteFrame = m_Simulation.frameIndex;
            m_SolarCloudsWritten = solarAdjustment;
            m_Climate.cloudiness.value = effective;
        }

        // In a later frame the climate system may have written the same value independently.
        private bool OwnsCloudValue() => m_CloudValueWriteFrame == m_Simulation.frameIndex &&
            m_Climate.cloudiness.value == m_CloudValueWritten;

        private void ReleaseCloudValue()
        {
            if (OwnsCloudValue())
                m_Climate.cloudiness.value = m_NaturalCloudValue;
            m_CloudValueWriteFrame = null;
            m_SolarCloudsWritten = false;
        }

        private void ReleaseCloudOverride()
        {
            if (m_OwnsCloudOverride && !ForeignCloudOverride.HasValue &&
                m_Climate.cloudiness.value == m_CloudOverrideWritten)
                m_Climate.cloudiness.value = m_CloudBeforeOverride;
            if (OwnsCloudOverride())
            {
                m_Climate.cloudiness.overrideValue = m_PreviousCloudOverride;
                m_Climate.cloudiness.overrideState = false;
            }
            m_OwnsCloudOverride = false;
            m_HazardOverrideSuspended = false;
        }

        private void ApplySolarPenalty(Settings settings)
        {
            if (!settings.EnhancedSolarLoss || m_ElectricityParameters.CalculateEntityCount() != 1)
            {
                RestoreSolarPenalty();
                return;
            }

            m_ElectricityParameters.CompleteDependency();
            var entity = m_ElectricityParameters.GetSingletonEntity();
            if (m_SolarParameters != entity)
                RestoreSolarPenalty();

            var parameters = m_ElectricityParameters.GetSingleton<ElectricityParameterData>();
            float current = parameters.m_CloudinessSolarPenalty;
            float target = math.clamp(settings.OvercastSolarLoss, 10, 90) / 100f;
            if (current == target)
                return;

            float original = m_SolarParameters != Entity.Null && current == m_SolarPenaltyWritten
                ? m_OriginalSolarPenalty : current;
            parameters.m_CloudinessSolarPenalty = target;
            EntityManager.SetComponentData(entity, parameters);
            m_SolarParameters = entity;
            m_OriginalSolarPenalty = original;
            m_SolarPenaltyWritten = target;
        }

        private void RestoreSolarPenalty()
        {
            m_SolarPenaltyCleanupPending = m_SolarParameters != Entity.Null;
            if (m_SolarParameters != Entity.Null && EntityManager.HasComponent<ElectricityParameterData>(m_SolarParameters))
            {
                m_ElectricityParameters.CompleteDependency();
                var parameters = EntityManager.GetComponentData<ElectricityParameterData>(m_SolarParameters);
                if (parameters.m_CloudinessSolarPenalty == m_SolarPenaltyWritten)
                {
                    parameters.m_CloudinessSolarPenalty = m_OriginalSolarPenalty;
                    EntityManager.SetComponentData(m_SolarParameters, parameters);
                }
            }
            m_SolarParameters = Entity.Null;
            m_SolarPenaltyCleanupPending = false;
        }

        private void RetrySolarPenaltyCleanup()
        {
            if (!m_SolarPenaltyCleanupPending)
                return;
            try
            {
                RestoreSolarPenalty();
            }
            catch (Exception e)
            {
                if (FeatureFailures.Record(Feature.Solar, e))
                    FeatureFailures.Notify(Feature.Solar);
            }
        }

        internal void ApplySettings(Settings settings)
        {
            var cleanup = new Cleanup();
            if (settings == null)
            {
                m_WindMapNeedsResume = false;
                cleanup.Run("wind map", () => RestoreWindMap());
                cleanup.Run("wind map cells", DisposeWindMapCells);
            }
            ReleaseSolarCloudValue(cleanup);
            m_LastSolarClouds = null;
            if (settings?.WeatherFronts != true)
            {
                ReleaseFrontCloudOverride(cleanup);
                cleanup.Run("active weather front", () => EndFront(m_Simulation.frameIndex / (double)FramesPerDay));
            }
            if (settings?.EnhancedSolarLoss != true)
                cleanup.Run("solar penalty", RestoreSolarPenalty, DisableSolar);
            cleanup.Report("Weather settings");
        }

        internal void ReleaseSolarCloudValue(Cleanup cleanup = null)
        {
            if (cleanup != null)
            {
                cleanup.Run("cached cloud value", ReleaseCloudValue, m_SolarCloudsWritten ? DisableSolar : DisableFrontClouds);
                return;
            }

            try
            {
                ReleaseCloudValue();
            }
            catch (Exception e)
            {
                if (m_SolarCloudsWritten)
                    DisableSolar(e);
                else
                    DisableFrontClouds(e);
            }
        }

        private void ReleaseFrontCloudOverride(Cleanup cleanup = null)
        {
            if (cleanup != null)
            {
                cleanup.Run("front cloud override", ReleaseCloudOverride, DisableFrontClouds);
                return;
            }

            try
            {
                ReleaseCloudOverride();
            }
            catch (Exception e)
            {
                DisableFrontClouds(e);
            }
        }

        private void DisableFrontClouds(Exception exception)
        {
            var cleanup = new Cleanup();
            cleanup.Record("front clouds", exception, error => ReportCloudFailure(Feature.FrontClouds, error));
            if (!m_SolarCloudsWritten && m_CloudValueWriteFrame.HasValue)
            {
                m_LastSolarClouds = null;
                cleanup.Run("cached cloud value", ReleaseCloudValue, error => ReportCloudFailure(Feature.FrontClouds, error));
            }
            cleanup.Run("front cloud override", ReleaseCloudOverride, error => ReportCloudFailure(Feature.FrontClouds, error));
            cleanup.Report("Disabling weather front clouds");
        }

        private void DisableSolar(Exception exception)
        {
            var cleanup = new Cleanup();
            cleanup.Record("solar cloud effects", exception, error => ReportCloudFailure(Feature.Solar, error));
            m_LastSolarClouds = null;
            if (m_SolarCloudsWritten)
                cleanup.Run("cached cloud value", ReleaseCloudValue, error => ReportCloudFailure(Feature.Solar, error));
            cleanup.Run("solar penalty", RestoreSolarPenalty, error => ReportCloudFailure(Feature.Solar, error));
            cleanup.Report("Disabling solar cloud effects");
        }

        private static void ReportCloudFailure(Feature feature, Exception error)
        {
            if (FeatureFailures.Record(feature, error))
                FeatureFailures.Notify(feature);
        }

        internal void WriteReport(TextWriter report)
        {
            var climate = ReadSeasonalClimate();
            climate.WriteReport(report);
            float date = ClimateDate;
            var settingsNow = Mod.Options;
            var season = climate.Sample(date);
            report.WriteLine("Current season | strength factor={0:R}, clockwise degrees={1:R}, solar cloud shift={2:R}",
                settingsNow.SeasonalWind ? season.x : 1f, settingsNow.SeasonalWind ? season.y : 0f,
                settingsNow.SeasonalSunshine && !FeatureFailures.Disabled(Feature.Solar) ? climate.CloudShift(date) : 0f);
            if (m_LastWeather is { } last)
            {
                var sample = last.Sample;
                var settings = m_WindSettings;
                report.WriteLine("Wind evaluation frame={0}, day={1:R}, natural cloudiness at evaluation={2:R}, " +
                    "strength={3:R}, direction change (degrees)={4:R}, angle (radians)={5:R}, wind version={6}",
                    last.Frame, last.Frame / (double)FramesPerDay, last.Clouds, sample.Strength,
                    DirectionChange, sample.Angle, WindVersion);
                report.WriteLine($"Evaluation settings | climate date={{0:R}}, {Localization.WindChangesOverTimeLabel}={{1}}, prevailing strength={{2}}, " +
                    $"variation={{3}}, direction range={{4}}, prevailing offset={{5}}, seasonal wind={{6}}, {Localization.WeatherFrontsLabel}={{7}}",
                    last.Date, settings.Dynamic, settings.Strength, settings.Variation, settings.Direction,
                    settings.Offset, settings.Seasonal, settings.Fronts);
                if (sample.ActiveFront is WeatherModel.Front front)
                    report.WriteLine("Active front | slot={0}, start day={1:R}, hold={2:R}, duration={3:R}, " +
                        "peak wind={4:R}, turn={5:R}, peak clouds={6:R}, cloud increase={7:R}",
                        front.Slot, front.StartDay, front.Hold, front.Duration, front.PeakStrength,
                        front.Turn, front.PeakClouds, sample.CloudIncrease);
                else
                    report.WriteLine("Active front: none");
            }
            else
                report.WriteLine("Wind evaluation: unavailable");

            var clouds = SolarClouds;
            report.WriteLine("Solar clouds | natural={0:R}, effective={1:R}", clouds.Natural, clouds.Effective);
            m_ElectricityParameters.CompleteDependency();
            if (m_ElectricityParameters.CalculateEntityCount() == 1)
                report.WriteLine("Solar cloudiness penalty={0:R}",
                    m_ElectricityParameters.GetSingleton<ElectricityParameterData>().m_CloudinessSolarPenalty);
            else
                report.WriteLine("Solar cloudiness penalty: unavailable");
        }

        public void PreSerialize(Context context)
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.Wind);
            if (SaveInProgress)
                TestDiary.MarkSave();
#endif
            var cleanup = new Cleanup();
            cleanup.Run("wind map", () => m_WindMapNeedsResume |= RestoreWindMap());
            ReleaseSolarCloudValue(cleanup);
            ReleaseFrontCloudOverride(cleanup);
            m_HazardCloudValue = null;
            if (m_SolarPenaltyCleanupPending)
                cleanup.Run("solar penalty", RestoreSolarPenalty, error => ReportCloudFailure(Feature.Solar, error));
            cleanup.Report("Weather save cleanup");
        }

        internal static NativeArray<Wind> ReadWindMap(WindSystem system)
        {
            var map = system.GetMap(readOnly: true, out var writer);
            writer.Complete();
            return map;
        }

        internal static float MeasureWind(float3 position, NativeArray<Wind> map) => math.length(MeasureWindVector(position, map));

        internal static float2 MeasureWindVector(float3 position, NativeArray<Wind> map)
        {
            if (!map.IsCreated || map.Length == 0 || !math.all(math.isfinite(position)))
                return new float2(float.NaN);

            return WindSystem.GetWind(position, map).m_Wind;
        }

        internal static float ToKilometresPerHour(float wind) => wind * (45f / ReferenceMapWind);
    }

    public partial class SolarCloudApplySystem : GameSystemBase
    {
        private WindSystemExtension m_Weather;
        private TurbineSystem m_Turbines;
        private PowerPlantAISystem m_PowerPlants;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
            m_PowerPlants = World.GetOrCreateSystemManaged<PowerPlantAISystem>();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateOffset(phase);

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.CloudsApply);
#endif
            var settings = Mod.Options;
            if (settings == null || m_Weather.SaveInProgress)
                return;
            m_Weather.RefreshWindMap(settings);
            m_Weather.ApplySolarClouds(settings);
            m_Turbines.RefreshMixedOutput();
        }
    }

    public partial class SolarCloudRestoreSystem : GameSystemBase
    {
        private WindSystemExtension m_Weather;
        private PowerPlantAISystem m_PowerPlants;
        private TurbineSystem m_Turbines;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
            m_PowerPlants = World.GetOrCreateSystemManaged<PowerPlantAISystem>();
            m_Turbines = World.GetOrCreateSystemManaged<TurbineSystem>();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_PowerPlants.GetUpdateOffset(phase);

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.CloudsRestore);
#endif
            if (!m_Weather.SaveInProgress)
            {
                try
                {
                    m_Weather.ReleaseSolarCloudValue();
                }
                finally
                {
                    m_Turbines.RestoreTrackingFactors();
                }
#if TESTCONTROL
                m_Turbines.PollTrackingLog();
#endif
            }
        }
    }

    public partial class HazardCloudSuspendSystem : GameSystemBase
    {
        private WeatherHazardSystem m_Hazards;
        private WindSystemExtension m_Weather;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Hazards = World.GetOrCreateSystemManaged<WeatherHazardSystem>();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => m_Hazards.GetUpdateInterval(phase);

        public override int GetUpdateOffset(SystemUpdatePhase phase) => m_Hazards.GetUpdateOffset(phase);

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.HazardSuspend);
#endif
            if (!m_Weather.SaveInProgress)
                m_Weather.SuspendCloudsForHazards();
        }
    }

    public partial class HazardCloudRestoreSystem : GameSystemBase
    {
        private WindSystemExtension m_Weather;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Weather = World.GetOrCreateSystemManaged<WindSystemExtension>();
        }

        // Retry on the next simulation tick if an exception interrupts the current tick.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 1;

        protected override void OnUpdate()
        {
#if TESTCONTROL
            using var update = TestDiary.MeasureUpdate(TestDiary.DiarySystem.HazardRestore);
#endif
            if (!m_Weather.SaveInProgress)
                m_Weather.RestoreCloudsAfterHazards();
        }
    }
}
