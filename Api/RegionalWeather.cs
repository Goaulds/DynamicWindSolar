namespace DynamicWindSolar.Api
{
    /// <summary>Regional weather for main-thread readers. Array getters return independent copies.</summary>
    public static class RegionalWeather
    {
        internal const int Hours = 25;

        internal sealed class Series
        {
            internal readonly float[] Wind = new float[Hours];
            internal readonly float[] Solar = new float[Hours];
            internal readonly float[] SolarUsual = new float[Hours];
            internal readonly float[] ForecastUncertainty = new float[Hours];
            internal readonly float[] WindLow = new float[Hours];
            internal readonly float[] WindHigh = new float[Hours];
            internal readonly float[] SolarUsualLow = new float[Hours];
            internal readonly float[] SolarUsualHigh = new float[Hours];
            internal readonly bool[] StormCutout = new bool[Hours];

            internal Series(Series previous = null)
            {
                if (previous == null)
                    return;
                previous.Wind.CopyTo(Wind, 0);
                previous.Solar.CopyTo(Solar, 0);
                previous.SolarUsual.CopyTo(SolarUsual, 0);
                previous.ForecastUncertainty.CopyTo(ForecastUncertainty, 0);
                previous.WindLow.CopyTo(WindLow, 0);
                previous.WindHigh.CopyTo(WindHigh, 0);
                previous.SolarUsualLow.CopyTo(SolarUsualLow, 0);
                previous.SolarUsualHigh.CopyTo(SolarUsualHigh, 0);
                previous.StormCutout.CopyTo(StormCutout, 0);
            }
        }

        private static Series s_Series = new Series();

        public static int ApiVersion => 1;
        public static ulong WorldId { get; private set; }
        public static uint SampleFrame { get; private set; }
        /// <summary>The current simulation hour, or -1 when there is no sample.</summary>
        public static int StartHour { get; private set; } = -1;
        /// <summary>Changes after all values in a new publication have been set.</summary>
        public static int Revision { get; private set; }
        /// <summary>Index 0 can be used.</summary>
        public static bool CurrentValid { get; private set; }
        /// <summary>Indexes 1 through 24 can also be used.</summary>
        public static bool ForecastValid { get; private set; }
        /// <summary>Daylight is fixed or the simulation clock is stationary while frames advance.</summary>
        public static bool IsTimeFrozen { get; private set; }

        // Index 0 is the sample at SampleFrame. Indexes 1–24 are the next whole clock hours.
        /// <summary>Reference turbine output as a fraction of rated power, with storm protection.</summary>
        public static float[] Wind => (float[])s_Series.Wind.Clone();
        /// <summary>Fixed-panel output as a fraction of rated power, from sunlight and cloud cover.</summary>
        public static float[] Solar => (float[])s_Series.Solar.Clone();
        /// <summary>Fixed-panel output using the usual sunlight cycle even when daylight is fixed.</summary>
        public static float[] SolarUsual => (float[])s_Series.SolarUsual.Clone();
        /// <summary>Error weight for each hour, measured from the forecast run's issue time.</summary>
        public static float[] ForecastUncertainty => (float[])s_Series.ForecastUncertainty.Clone();
        /// <summary>Lower bound around the reference turbine forecast.</summary>
        public static float[] WindLow => (float[])s_Series.WindLow.Clone();
        /// <summary>Upper bound around the reference turbine forecast.</summary>
        public static float[] WindHigh => (float[])s_Series.WindHigh.Clone();
        /// <summary>Lower bound around the usual-cycle solar forecast.</summary>
        public static float[] SolarUsualLow => (float[])s_Series.SolarUsualLow.Clone();
        /// <summary>Upper bound around the usual-cycle solar forecast.</summary>
        public static float[] SolarUsualHigh => (float[])s_Series.SolarUsualHigh.Clone();
        /// <summary>The reference turbine reached its storm cut-out threshold.</summary>
        public static bool[] StormCutout => (bool[])s_Series.StormCutout.Clone();

        internal static void Publish(Series series, ulong world, uint frame, int hour, bool frozen, bool current, bool forecast)
        {
            s_Series = series;
            WorldId = world;
            SampleFrame = frame;
            StartHour = hour;
            IsTimeFrozen = frozen;
            CurrentValid = current;
            ForecastValid = forecast;
            Revision = unchecked(Revision + 1);
        }

        internal static void Clear(bool frozen = false)
        {
            if (CurrentValid || IsTimeFrozen != frozen)
                Publish(new Series(), 0, 0, -1, frozen, false, false);
        }
    }
}
