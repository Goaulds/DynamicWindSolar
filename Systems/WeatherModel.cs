using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal static class WeatherModel
    {
        internal const double FrontSpacing = 2.5;
        private const double FrontRise = 0.02;
        private const double FrontHold = 0.15;
        private const double FrontDecay = 0.13;
        private const double FrontTurnDecay = 0.30;

        internal readonly struct Front
        {
            public readonly uint Slot;
            public readonly double StartDay;
            public readonly double RealStartDay;
            public readonly float Turn;
            public readonly float PeakStrength;
            public readonly float PeakClouds;
            public readonly double Hold;
            public readonly bool Scripted;

            public double Duration => FrontRise + Hold + FrontDecay + FrontTurnDecay;

            public Front(uint slot, double startDay, float turn, float peakStrength, float peakClouds, double hold,
                double? realStartDay = null, bool scripted = false)
            {
                Slot = slot;
                StartDay = startDay;
                RealStartDay = realStartDay ?? startDay;
                Turn = turn;
                PeakStrength = peakStrength;
                PeakClouds = peakClouds;
                Hold = hold;
                Scripted = scripted;
            }
        }

        internal readonly struct Sample
        {
            public readonly float Strength;
            public readonly float Angle;
            public readonly Front? ActiveFront;
            public readonly float CloudIncrease;
            public readonly float BackgroundStrength;

            public Sample(float strength, float angle, Front? activeFront, float cloudIncrease, float backgroundStrength)
            {
                Strength = strength;
                Angle = angle;
                ActiveFront = activeFront;
                CloudIncrease = cloudIncrease;
                BackgroundStrength = backgroundStrength;
            }
        }

        internal static (float Strength, float Direction) PrevailingWind(Settings settings, float3 season)
        {
            float strength = math.clamp(settings.WindStrength, 25, 200) / 100f;
            float direction = math.clamp(settings.PrevailingDirectionOffset, -180, 180);
            if (settings.SeasonalWind)
            {
                strength *= season.x;
                direction += season.y;
            }
            return (strength, direction);
        }

        internal static float ClampNonFrontStrength(float strength) => math.clamp(strength, 0.1f, 2f);

        internal static Sample Evaluate(double day, float date, Settings settings, float naturalCloudiness,
            SeasonalClimate climate, uint frontSeed) =>
            Evaluate(day, date, settings, naturalCloudiness, climate, settings.WeatherFronts ? ActiveFront(day, frontSeed) : null);

        internal static Sample Evaluate(double day, float date, Settings settings, float naturalCloudiness,
            SeasonalClimate climate, Front? activeFront, float windFactor = 1f, float directionError = 0f)
        {
            var (strength, direction) = PrevailingWind(settings, climate.Sample(date));
            if (settings.DynamicWind)
            {
                float slow = Noise(day * 0.8, 11.3f);
                float gust = Noise(day * 4.0, 47.9f);
                float clouds = math.isfinite(naturalCloudiness) ? math.saturate(naturalCloudiness) - 0.25f : 0f;
                float variation = math.clamp(settings.WindVariation, 10, 100) / 100f;
                strength *= 1f + variation * (0.7f * slow + 0.4f * gust + 0.3f * clouds);
                float turn = Noise(day * 0.6, 83.1f);
                direction += math.clamp(settings.WindDirectionRange, 0, 180) * turn * math.abs(turn);
            }
            strength *= windFactor;
            float angle = math.radians(direction);
            if (directionError != 0f)
                angle += directionError;

            float background = ClampNonFrontStrength(strength);
            if (!(activeFront is Front front))
                return new Sample(background, angle, null, 0f, background);

            double age = day - front.StartDay;
            float rise = math.smoothstep(0f, 1f, (float)(age / FrontRise));
            float decay = 1f - math.smoothstep(0f, 1f, (float)((age - FrontRise - front.Hold) / FrontDecay));
            float turnDecay = 1f - math.smoothstep(0f, 1f, (float)((age - FrontRise - front.Hold - FrontDecay) / FrontTurnDecay));
            float intensity = rise * decay;
            float peakStrength = front.PeakStrength;
            strength *= math.lerp(1f, peakStrength, intensity);
            angle += math.radians(front.Turn) * rise * turnDecay;
            float frontStrength = intensity * math.saturate(math.unlerp(1f, 1.9f, peakStrength));
            return new Sample(math.clamp(strength, 0.1f, math.lerp(2f, 2.5f, frontStrength)), angle, front,
                intensity * front.PeakClouds, background);
        }

        private static Front? ActiveFront(double day, uint seed)
        {
#if TESTCONTROL
            if (TestControl.TryGetFront(day, out var scripted))
                return scripted;
            if (!TestControl.AutomaticFronts)
                return null;
#endif
            var front = FrontForSlot((uint)(day / FrontSpacing), seed);
            return day >= front.StartDay && day < front.StartDay + front.Duration ? front : (Front?)null;
        }

        internal static Front FrontForSlot(uint slot, uint seed)
        {
            uint index = slot ^ seed;
            var random = Random.CreateFromIndex(index == uint.MaxValue ? 0u : index);
            double start = slot * FrontSpacing + random.NextFloat(0.10f, 1.80f);
            float turn = random.NextFloat(60f, 140f) * (random.NextBool() ? 1f : -1f);
            float peakStrength = random.NextFloat(1.4f, 1.9f);
            return new Front(slot, start, turn, peakStrength, random.NextFloat(0.35f, 0.65f), FrontHold);
        }

        internal static float Noise(double time, float seed) =>
            noise.snoise(new float2((float)(time % 100000.0), seed));
    }
}
