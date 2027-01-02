using System;
using System.Collections.Generic;
using System.Globalization;

namespace DynamicWindSolar.Systems
{
    internal static class ForecastWindEvents
    {
        internal enum Level { Normal, Calm, Weak, Strong, Storm }
        internal enum Effect { Storm, Calm, Weak, Strong, Clouds, PicksUp, Drops, Turns, ReducedPower, FrontArrival }
        internal enum Compass { N, NE, E, SE, S, SW, W, NW }

        internal const int MinutesPerHour = 60;
        internal const int MinutesPerDay = 1440;
        internal const double FrontWindChange = 0.15;
        private const double LastingWindChange = 0.25;
        private const double MoreClouds = 0.10;

        internal struct WindClock
        {
            private uint? m_Frame;
            private double m_Clock;
            internal double Minute { get; private set; }

            internal bool Observe(uint frame, double clock, double ticksPerDay)
            {
                bool jumped = false;
                if (m_Frame is uint previous)
                {
                    double expected = (frame - (double)previous) / ticksPerDay;
                    double elapsed = clock - m_Clock;
                    // Unwrap midnight using simulation progress, even across a long refresh gap.
                    elapsed += Math.Round(expected - elapsed);
                    // Allow the clock and frame to update separately during simulation.
                    jumped = frame < previous || elapsed < 0 || (elapsed != 0 &&
                        (frame == previous || Math.Abs(elapsed - expected) >= 1.0 / MinutesPerDay));
                    Minute = jumped ? 0 : Minute + elapsed * MinutesPerDay;
                }
                m_Frame = frame;
                m_Clock = clock;
                return jumped;
            }
        }

        internal struct WindReadings
        {
            private const int ConfirmationMinutes = 3;
            private int m_Count;
            private double m_Minute;
            private (double Since, double Low, double High) m_Current, m_Previous, m_Third, m_Fourth, m_Fifth;

            internal void Observe(double minute, double strength)
            {
                if (double.IsNaN(strength) || double.IsInfinity(strength))
                    return;
                if (m_Count != 0 && minute < m_Minute)
                    this = default;
                if (m_Count != 0 && Math.Floor(minute) == Math.Floor(m_Minute))
                {
                    m_Current.Low = Math.Min(m_Current.Low, strength);
                    m_Current.High = Math.Max(m_Current.High, strength);
                }
                else
                {
                    m_Count = Math.Min(m_Count + 1, 5);
                    (m_Fifth, m_Fourth, m_Third, m_Previous, m_Current) =
                        (m_Fourth, m_Third, m_Previous, m_Current, (minute, strength, strength));
                }
                m_Minute = minute;
            }

            internal (double Low, double High) ConfirmedRange
            {
                get
                {
                    // Use the nearest reading at least three minutes back and every reading since.
                    // Five occupied minute buckets cover the window even with fractional timestamps.
                    var range = (m_Current.Low, m_Current.High);
                    double cutoff = m_Minute - ConfirmationMinutes;
                    return Include(m_Previous, 2, cutoff, ref range) || Include(m_Third, 3, cutoff, ref range) ||
                        Include(m_Fourth, 4, cutoff, ref range) || Include(m_Fifth, 5, cutoff, ref range)
                        ? range : (double.NegativeInfinity, double.PositiveInfinity);
                }
            }

            private bool Include((double Since, double Low, double High) reading, int count, double cutoff,
                ref (double Low, double High) range)
            {
                if (m_Count < count)
                    return false;
                range = (Math.Min(range.Low, reading.Low), Math.Max(range.High, reading.High));
                return reading.Since <= cutoff;
            }
        }

        internal static float UsualWindStrength(Settings settings, SeasonalClimate climate, WindBalance balance,
            Func<float, float> cloudAt)
        {
            // This deterministic year samples the wind after balance, caps and the Classic
            // slider. The chart and this reference share the map's base speed, which cancels
            // in the ratio. Today's weather, forecast uncertainty and scripted fronts stay out.
            const int months = 12, samplesPerMonth = 8;
            const uint seed = 0x6a09e667u;
            double sum = 0;
            for (int month = 0; month < months; month++)
            {
                float date = (month + 0.5f) / months;
                float clouds = cloudAt(date);
                for (int sample = 0; sample < samplesPerMonth; sample++)
                {
                    // This spacing samples different phases of the noise and synthetic fronts.
                    double day = (month * samplesPerMonth + sample + 0.5) * 1.61803398875;
                    sum += WeatherModel.Evaluate(day, date, settings, clouds, climate, balance, seed, synthetic: true).Strength;
                }
            }
            return (float)(sum / (months * samplesPerMonth));
        }

        // The storm input comes from each turbine's cut-out and restart state independently of the usual wind.
        internal static Level Classify(double ratio, bool storm, Level previous = Level.Normal)
        {
            if (storm) return Level.Storm;
            if (double.IsNaN(ratio) || double.IsInfinity(ratio)) return Level.Normal;
            if (ratio <= (previous == Level.Calm ? 0.40 : 0.35)) return Level.Calm;
            if (ratio <= (previous is Level.Weak or Level.Calm ? 0.75 : 0.70)) return Level.Weak;
            if (ratio >= (previous == Level.Strong ? 1.25 : 1.30)) return Level.Strong;
            return Level.Normal;
        }

        internal readonly struct Band
        {
            internal readonly int From, To;
            internal readonly Level Level;

            internal Band(int from, int to, Level level) => (From, To, Level) = (from, to, level);
        }

        internal static void Join(IReadOnlyList<Level> levels, List<Band> bands, Level leading = Level.Normal)
        {
            bands.Clear();
            for (int first = 0; first < levels.Count;)
            {
                Level level = levels[first];
                int end = first + 1;
                while (end < levels.Count && levels[end] == level)
                    end++;
                int hours = end - first + (first == 0 && leading == level ? 1 : 0);
                if (level != Level.Normal && (hours >= 2 || level == Level.Storm))
                    bands.Add(new Band(first, end, level));
                first = end;
            }
        }

        // Wind-map float2 stores world X/Z. atan2(X,Z) is the existing arrow's clockwise
        // heading from north (+Z), pointing downwind. Wind names describe the source.
        internal static float ArrowHeading(float x, float z) => x == 0 && z == 0
            ? float.NaN : (float)(Math.Atan2(x, z) * (180 / Math.PI));

        internal static Compass? FromHeading(double heading) =>
            double.IsNaN(heading) || double.IsInfinity(heading) ? null :
                (Compass)((int)Math.Floor((heading % 360 + 180 + 360 + 22.5) / 45) % 8);

        internal struct Hour
        {
            internal readonly long Start;
            internal readonly Level Level;
            internal readonly double Ratio, WindMw, FrontDelta, CloudDelta, Shadow;
            internal readonly uint? Front;
            internal readonly bool Uncertain;
            internal Compass? From;

            internal Hour(long start, Level level, double ratio, double windMw = double.NaN, uint? front = null,
                double frontDelta = 0, double cloudDelta = 0, bool uncertain = false, Compass? from = null,
                double shadow = double.NaN)
            {
                (Start, Level, Ratio, WindMw, Front) = (start, level, ratio, windMw, front);
                (FrontDelta, CloudDelta, Uncertain, From, Shadow) = (frontDelta, cloudDelta, uncertain, from, shadow);
            }
        }

        internal struct Event
        {
            internal readonly Effect Kind;
            internal long Start, Through;
            internal long? End, FrontArrival, StormOnset;
            internal uint? Front;
            internal bool Clouds, Uncertain, EndUncertain, AlreadyStarted, WeakFollows;
            internal bool IsBandPickup;
            internal double PeakMw, ShadowFrom, ShadowTo, Reference;
            internal Compass? From, To;

            internal Event(Effect kind, long start, long through)
            {
                this = default;
                (Kind, Start, Through) = (kind, start, through);
                PeakMw = ShadowFrom = ShadowTo = Reference = double.NaN;
            }

            internal int Priority => Kind == Effect.Storm ? 0 : Front.HasValue ? 1 : Kind == Effect.Turns ? 3 : 2;
            internal bool IsStormImpact => Kind is Effect.Storm or Effect.ReducedPower;
            internal long NoticeStart => IsStormImpact ? Start : FrontArrival ?? Start;

            internal bool IsUpcoming(long now, long lead) => !AlreadyStarted && NoticeStart > now && NoticeStart - now <= lead;
        }

        internal static Event? Prefer(Event? selected, Event? candidate)
        {
            return candidate is Event next && IsPreferred(selected, next) ? next : selected;
        }

        internal static bool IsPreferred(Event? selected, Event next)
        {
            if (selected is not Event current)
                return true;
            if (next.IsBandPickup != current.IsBandPickup)
                return next.IsBandPickup ? PreferBandPickup(next, current) : !PreferBandPickup(current, next);
            return next.Priority < current.Priority ||
                (next.Priority == current.Priority && next.Start < current.Start);
        }

        private static bool PreferBandPickup(Event pickup, Event other)
        {
            if (other.IsStormImpact || other.Kind == Effect.Calm)
                return false;
            if (!other.Front.HasValue)
                return true;
            // A front can name a precise arrival within the first hour of the same band.
            bool sameBand = other.Kind == Effect.Strong && other.Through == pickup.Through &&
                other.Start < pickup.Start + MinutesPerHour;
            return !sameBand && pickup.Start < other.Start;
        }

        internal static bool HasUpcoming(IReadOnlyList<Event> events, long now, long lead)
        {
            foreach (var weather in events)
                if (weather.IsUpcoming(now, lead))
                    return true;
            return false;
        }

        private static Effect? LevelEffect(Level level) => level switch
        {
            Level.Calm => Effect.Calm,
            Level.Weak => Effect.Weak,
            Level.Strong => Effect.Strong,
            _ => null
        };

        private static Event Window(IReadOnlyList<Hour> hours, int first, int end, Effect effect, long now,
            long? frontStart = null, uint? front = null, bool clouds = false)
        {
            long start = hours[first].Start;
            if (frontStart is long arrival && arrival >= start && arrival < start + MinutesPerHour)
                start = arrival;
            double peak = double.NaN;
            if (effect == Effect.PicksUp)
            {
                for (int i = first; i < end; i++)
                    if (!double.IsNaN(hours[i].WindMw) && (double.IsNaN(peak) || hours[i].WindMw > peak))
                        peak = hours[i].WindMw;
            }
            long through = hours[end - 1].Start + MinutesPerHour;
            long? finish = LevelEffect(hours[first].Level) == effect && end < hours.Count ? through : null;
            return new Event(effect, start, through)
            {
                End = finish, Front = front, Clouds = clouds, FrontArrival = frontStart, PeakMw = peak,
                Uncertain = hours[first].Uncertain,
                EndUncertain = finish.HasValue && hours[end].Uncertain,
                AlreadyStarted = start <= now,
                WeakFollows = effect == Effect.Calm && end + 1 < hours.Count &&
                    hours[end].Level == Level.Weak && hours[end + 1].Level == Level.Weak
            };
        }

        // A front is only credited with a wind level its own contribution pushes toward.
        // A wind effect keeps its meaning. A cloud-only forecast can gain a wind band on renewal.
        internal static Event? FindFront(IReadOnlyList<Hour> hours, List<Band> bands, uint slot, long start, long now,
            Event? previous, bool wind, bool cloudEffects)
        {
            bool held = previous is Event remembered && remembered.Front == slot;
            Effect? expected = held ? previous.Value.Kind : null;
            Event? result = null;
            if (wind)
            {
                foreach (var band in bands)
                {
                    if (LevelEffect(band.Level) is not Effect effect || (held && expected != Effect.Clouds && effect != expected))
                        continue;
                    for (int i = band.From; i < band.To; i++)
                    {
                        var hour = hours[i];
                        bool continued = expected == effect && hour.Start < previous.Value.Through &&
                            hour.Start + MinutesPerHour > previous.Value.Start;
                        double delta = effect == Effect.Strong ? hour.FrontDelta : -hour.FrontDelta;
                        if (!continued && (hour.Front != slot || !(delta >= FrontWindChange)))
                            continue;
                        var candidate = Window(hours, i, band.To, effect, now, start, slot,
                            cloudEffects && HasClouds(hours, i, band.To, slot));
                        result = Prefer(result, candidate);
                        break;
                    }
                }
                if (result.HasValue)
                    return result;

                for (int i = 0; i < hours.Count; i++)
                {
                    var first = hours[i];
                    bool rises = first.FrontDelta > 0;
                    Effect effect = rises ? Effect.PicksUp : Effect.Drops;
                    if ((held && expected != effect) || first.Level != Level.Normal || first.Front != slot || !ClearFrontWind(first, rises))
                        continue;
                    int end = i + 1;
                    while (end < hours.Count && hours[end].Level == Level.Normal && hours[end].Front == slot &&
                        ClearFrontWind(hours[end], rises))
                        end++;
                    bool ongoing = held && previous.Value.Start <= now && now < previous.Value.Through &&
                        first.Start <= now && first.Start + MinutesPerHour > previous.Value.Start;
                    int minimumHours = rises ? 2 : 3;
                    if (end - i >= minimumHours || ongoing)
                        return Window(hours, i, end, effect, now, start, slot, cloudEffects && HasClouds(hours, i, end, slot));
                }
            }
            if (cloudEffects && (!held || expected == Effect.Clouds))
            {
                for (int i = 0; i < hours.Count; i++)
                {
                    if (hours[i].Front != slot || !(hours[i].CloudDelta >= MoreClouds))
                        continue;
                    int end = i + 1;
                    while (end < hours.Count && hours[end].Front == slot && hours[end].CloudDelta >= MoreClouds)
                        end++;
                    return Window(hours, i, end, Effect.Clouds, now, start, slot);
                }
            }
            return null;
        }

        private static bool ClearFrontWind(Hour hour, bool rises) =>
            (rises ? hour.FrontDelta : -hour.FrontDelta) >= FrontWindChange;

        private static bool HasClouds(IReadOnlyList<Hour> hours, int first, int end, uint slot)
        {
            for (int i = first; i < end; i++)
                if (hours[i].Front == slot && hours[i].CloudDelta >= MoreClouds)
                    return true;
            return false;
        }

        internal static Event? FindChange(IReadOnlyList<Hour> hours, IReadOnlyList<Band> bands,
            double current, long now, Event? previous, Event? shown = null, WindReadings? readings = null,
            double usualWind = 1)
        {
            var range = readings?.ConfirmedRange;
            double riseReference = range?.High / usualWind ?? current;
            var pickup = FindBandPickup(hours, bands, riseReference, range?.Low / usualWind ?? double.NegativeInfinity, now, shown);
            if (pickup is Event band && shown is Event heldBand && heldBand.IsBandPickup && SameEvent(heldBand, band))
                return pickup;
            if (previous is Event held && held.Priority == 2 && !held.IsBandPickup && now < held.Through)
            {
                bool lowWind = held.Kind is (Effect.Calm or Effect.Weak) && current <= 0.75;
                bool transitionAhead = held.Start > now && Math.Abs(current - held.Reference) < LastingWindChange;
                if (lowWind || transitionAhead)
                {
                    var ongoing = ScanChange(hours, bands, held.Reference, held.Reference, now, held);
                    if (ongoing.HasValue) return Prefer(ongoing, pickup);
                }
            }
            return Prefer(ScanChange(hours, bands, current, riseReference, now, ongoing: null), pickup);
        }

        private static Event? FindBandPickup(IReadOnlyList<Hour> hours, IReadOnlyList<Band> bands,
            double high, double low, long now, Event? shown)
        {
            Event? first = null;
            foreach (var band in bands)
            {
                if (band.Level != Level.Strong)
                    continue;
                long start = hours[band.From].Start;
                long through = hours[band.To - 1].Start + MinutesPerHour;
                if (through <= now)
                    continue;
                double floor = double.PositiveInfinity, peak = double.NegativeInfinity;
                for (int i = band.From; i < band.To; i++)
                {
                    floor = Math.Min(floor, hours[i].Ratio);
                    peak = Math.Max(peak, hours[i].Ratio);
                }
                if (low >= floor)
                    continue;
                bool held = shown is Event previous && previous.IsBandPickup &&
                    start < previous.Through && through > previous.Start;
                if (!held && (first.HasValue || !(peak - high >= LastingWindChange)))
                    continue;
                var pickup = Window(hours, band.From, band.To, Effect.PicksUp, now);
                pickup.IsBandPickup = true;
                if (held)
                    return pickup;
                first = pickup;
            }
            return first;
        }

        internal static Event? FindBandInterruption(IReadOnlyList<Hour> hours, IReadOnlyList<Band> bands,
            IReadOnlyList<Event> candidates, long start, long now)
        {
            Event? interruption = null;
            foreach (var weather in candidates)
            {
                if ((weather.IsStormImpact || weather.Kind == Effect.Calm) && weather.Start < start &&
                    (weather.End ?? weather.Through) > now)
                    interruption = Prefer(interruption, weather);
                else if (weather.StormOnset is long onset && onset < start && weather.Start > now)
                    interruption = Prefer(interruption, new Event(Effect.ReducedPower, onset, weather.Start)
                    {
                        Uncertain = weather.Uncertain,
                        AlreadyStarted = onset <= now
                    });
            }
            foreach (var band in bands)
            {
                if (band.Level != Level.Calm || hours[band.From].Start >= start ||
                    hours[band.To - 1].Start + MinutesPerHour <= now)
                    continue;
                interruption = Prefer(interruption, Window(hours, band.From, band.To, Effect.Calm, now));
                break;
            }
            return interruption;
        }

        private static Event? ScanChange(IReadOnlyList<Hour> hours, IReadOnlyList<Band> bands,
            double reference, double riseReference, long now, Event? ongoing)
        {
            for (int i = 0; i < hours.Count; i++)
            {
                var first = hours[i];
                bool rises = first.Ratio >= reference;
                double baseline = rises ? riseReference : reference;
                double delta = rises ? first.Ratio - baseline : baseline - first.Ratio;
                if (!(delta >= LastingWindChange) || first.Front.HasValue ||
                    first.Level == Level.Storm)
                    continue;
                Effect effect = rises ? Effect.PicksUp : Effect.Drops;
                if (!rises && first.Level is Level.Calm or Level.Weak)
                    effect = LevelEffect(first.Level).Value;
                bool level = effect is Effect.Calm or Effect.Weak;
                int end = i + 1;
                while (end < hours.Count && !hours[end].Front.HasValue && hours[end].Level != Level.Storm &&
                    (rises ? hours[end].Ratio - baseline : baseline - hours[end].Ratio) >= LastingWindChange &&
                    (!level || hours[end].Level is (Level.Calm or Level.Weak)))
                    end++;
                bool continued = ongoing is Event held && (held.Kind == effect || (held.Kind is (Effect.Calm or Effect.Weak) && level)) &&
                    first.Start < held.Through && hours[end - 1].Start + MinutesPerHour > held.Start &&
                    (effect != Effect.Drops || end - i >= 3 || (held.Start <= now && first.Start <= now));
                if (continued || (ongoing == null && end - i >= 3))
                {
                    if (!level)
                    {
                        var change = Window(hours, i, end, effect, now);
                        change.Reference = baseline;
                        return change;
                    }

                    // Weak and Calm qualify as one lasting drop. Each label ends where its chart band ends.
                    while (end < hours.Count && !hours[end].Front.HasValue && hours[end].Level is (Level.Calm or Level.Weak))
                        end++;
                    foreach (var band in bands)
                    {
                        if (band.To <= i || band.From >= end || band.Level is not (Level.Calm or Level.Weak))
                            continue;
                        var change = Window(hours, band.From, band.To, LevelEffect(band.Level).Value, now);
                        change.Through = hours[end - 1].Start + MinutesPerHour;
                        change.Reference = reference;
                        return change;
                    }
                }
                i = end - 1;
            }
            return null;
        }

        internal static Event? FindTurn(IReadOnlyList<Hour> hours, Compass? from, double shadow, long now, Event? previous = null)
        {
            if (previous is Event held && held.Kind == Effect.Turns && held.Start > now && from != held.To)
            {
                var existing = ScanTurn(hours, from, shadow, now, held);
                if (existing.HasValue) return existing;
            }
            return ScanTurn(hours, from, shadow, now, null);
        }

        private static Event? ScanTurn(IReadOnlyList<Hour> hours, Compass? from, double shadow, long now, Event? held)
        {
            if (!from.HasValue || double.IsNaN(shadow)) return null;
            foreach (var hour in hours)
            {
                long at = hour.Start + MinutesPerHour;
                if (at > now + MinutesPerDay) break;
                if (at <= now || !hour.From.HasValue || hour.From == from || !(Math.Abs(hour.Shadow - shadow) >= 0.05 - 1e-8))
                    continue;
                if (held is Event previous && (previous.To != hour.From || Math.Abs(previous.Start - at) > MinutesPerHour))
                    continue;
                return new Event(Effect.Turns, at, at)
                {
                    Uncertain = true, From = from, To = hour.From, ShadowFrom = shadow, ShadowTo = hour.Shadow
                };
            }
            return null;
        }

        internal static bool SameEvent(Event previous, Event next)
        {
            if (previous.Priority != next.Priority || previous.Kind != next.Kind ||
                previous.From != next.From || previous.To != next.To)
                return false;
            if (previous.Kind == Effect.Storm)
            {
                if (previous.Front.HasValue && next.Front.HasValue && previous.Front != next.Front)
                    return false;
                return Math.Abs(previous.Start - next.Start) <= MinutesPerHour ||
                    (next.AlreadyStarted && next.Start <= previous.Through && next.Through >= previous.Start);
            }
            if (previous.Front.HasValue)
                return previous.Front == next.Front;
            if (previous.IsBandPickup || next.IsBandPickup)
                return previous.Start < next.Through && next.Start < previous.Through;
            return Math.Abs(previous.Start - next.Start) <= MinutesPerHour ||
                (previous.Priority == 2 && next.AlreadyStarted &&
                    next.Start <= previous.Through && next.Through >= previous.Start);
        }

        // Compare with the displayed anchor, so repeated small changes cannot hide a larger revision.
        // A clipped leading edge is the same ongoing event. An observed new end updates the sentence.
        internal static Event Stabilize(Event? shown, Event current, long now)
        {
            if (shown is not Event anchor || !SameEvent(anchor, current))
                return current;
            if (anchor.Start <= now && (anchor.Kind == Effect.Turns || current.Start > now))
                return current;
            bool ongoing = anchor.Start <= now && current.Start < anchor.Through &&
                (current.Kind != Effect.Storm || current.AlreadyStarted);
            bool nearby = Math.Abs(anchor.Start - current.Start) < MinutesPerHour &&
                (current.Kind != Effect.Storm || anchor.Start > now || current.AlreadyStarted);
            bool sameEnd = anchor.End == current.End || (anchor.End is long a && current.End is long b &&
                a > now && Math.Abs(a - b) < MinutesPerHour);
            if (nearby || ongoing)
            {
                current.Start = anchor.Start;
                if (current.Kind != Effect.Storm)
                    current.AlreadyStarted = current.Start <= now;
                if (sameEnd)
                {
                    current.End = anchor.End;
                    current.Clouds = anchor.Clouds;
                    current.ShadowFrom = anchor.ShadowFrom;
                    current.ShadowTo = anchor.ShadowTo;
                }
            }
            return current;
        }

        [Flags]
        internal enum DeliveryStage { None = 0, Forecast = 1, Arrival = 2 }

        internal sealed class Episode
        {
            internal Event Weather;
            internal bool Matched;
            private DeliveryStage m_Delivered;

            internal DeliveryStage Eligible(long now, long lead)
            {
                if (Weather.AlreadyStarted && now <= Weather.Through &&
                    (Weather.Kind == Effect.Storm || (!Weather.IsStormImpact && Weather.Front.HasValue)))
                    return DeliveryStage.Arrival;
                return (m_Delivered & DeliveryStage.Arrival) == 0 && Weather.IsUpcoming(now, lead)
                    ? DeliveryStage.Forecast : DeliveryStage.None;
            }

            internal bool Delivered(DeliveryStage stage) => (m_Delivered & stage) != 0;
            internal void Deliver(DeliveryStage stage) => m_Delivered |= stage;

            internal void Renew(Event next)
            {
                if (next.IsStormImpact && !next.Front.HasValue)
                {
                    next.Front = Weather.Front;
                    next.FrontArrival = Weather.FrontArrival;
                }
                Weather = next;
                Matched = true;
            }

            internal double MatchDistance(Event next)
            {
                if (!Weather.IsStormImpact && !next.IsStormImpact)
                {
                    if (Weather.Front.HasValue)
                        return Weather.Front == next.Front ? 0 : double.PositiveInfinity;
                    return SameEvent(Weather, next) ? Math.Abs(Weather.Start - next.Start) : double.PositiveInfinity;
                }
                if (!Weather.IsStormImpact || !next.IsStormImpact || (Weather.AlreadyStarted && !next.AlreadyStarted))
                    return double.PositiveInfinity;

                bool sameFront = Weather.Front.HasValue && next.Front.HasValue;
                if (sameFront && Weather.Front != next.Front)
                    return double.PositiveInfinity;
                long shift = sameFront ? next.FrontArrival.GetValueOrDefault() - Weather.FrontArrival.GetValueOrDefault() : 0;
                long distance = Math.Abs(next.Start - (Weather.Start + shift));
                bool overlaps = Overlaps(next, 0) || (shift != 0 && Overlaps(next, shift));
                return overlaps || (sameFront && !Weather.AlreadyStarted && distance <= 30) ? distance : double.PositiveInfinity;
            }

            private bool Overlaps(Event next, long shift) =>
                next.Start < Weather.Through + shift && next.Through > Weather.Start + shift;
        }

        internal sealed class DeliveryHistory
        {
            private readonly List<Episode> m_Episodes = new List<Episode>();
            private readonly List<Episode> m_Current = new List<Episode>();

            internal void Reset(bool all) => m_Episodes.RemoveAll(episode => all || episode.Weather.Front.HasValue);

            internal IReadOnlyList<Episode> Refresh(IReadOnlyList<Event> events, long now)
            {
                m_Episodes.RemoveAll(episode => episode.Weather.Through < now - MinutesPerDay);
                foreach (var episode in m_Episodes)
                    episode.Matched = false;
                m_Current.Clear();
                for (int i = 0; i < events.Count; i++)
                    m_Current.Add(null);

                // Closest pairs first. One previous shutdown can match only one revised shutdown.
                while (true)
                {
                    Episode closest = null;
                    int index = -1;
                    double distance = double.PositiveInfinity;
                    foreach (var episode in m_Episodes)
                    {
                        if (episode.Matched)
                            continue;
                        for (int i = 0; i < events.Count; i++)
                        {
                            if (m_Current[i] != null)
                                continue;
                            double candidate = episode.MatchDistance(events[i]);
                            if (candidate < distance)
                            {
                                (closest, index, distance) = (episode, i, candidate);
                            }
                        }
                    }
                    if (closest == null)
                        break;
                    closest.Renew(events[index]);
                    m_Current[index] = closest;
                }

                // A restart ends the observed shutdown even if its old prediction extended farther.
                m_Episodes.RemoveAll(episode => !episode.Matched && episode.Weather.Kind == Effect.Storm && episode.Weather.AlreadyStarted);
                for (int i = 0; i < events.Count; i++)
                {
                    if (m_Current[i] != null)
                        continue;
                    var episode = new Episode { Weather = events[i] };
                    m_Episodes.Add(episode);
                    m_Current[i] = episode;
                }
                return m_Current;
            }
        }

        internal static string Clock(long minute, bool twelveHours = false)
        {
            long withinDay = (minute % MinutesPerDay + MinutesPerDay) % MinutesPerDay;
            long hour = withinDay / MinutesPerHour;
            long minutes = withinDay % MinutesPerHour;
            return twelveHours
                ? string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00} {2}",
                    (hour + 11) % 12 + 1, minutes, hour < 12 ? "AM" : "PM")
                : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", hour, minutes);
        }

        internal static string Time(long minute, long now, bool halfHours, Func<string, object[], string> text,
            bool approximate = false, bool twelveHours = false)
        {
            if (halfHours)
                minute = (long)Math.Floor((minute + 15) / 30.0) * 30;
            long day = (long)Math.Floor(minute / (double)MinutesPerDay) - (long)Math.Floor(now / (double)MinutesPerDay);
            string clock = Clock(minute, twelveHours);
            if (approximate)
                clock = text("WeatherAround", new object[] { clock });
            return day switch
            {
                -1 => text("WeatherYesterday", new object[] { clock }),
                0 => clock,
                1 => text("WeatherTomorrow", new object[] { clock }),
                _ => text("WeatherDay", new object[] { day, clock })
            };
        }

        internal static string ApproximatePowerTime(int minute, Func<string, object[], string> text, bool twelveHours)
        {
            string clock = text("WeatherAround", new object[] { Clock(minute, twelveHours) });
            return minute >= MinutesPerDay ? text("WeatherTomorrow", new object[] { clock }) : clock;
        }

        internal static string Describe(Event weather, long now, Func<string, object[], string> text,
            long? restartMinute = null, bool twelveHours = false)
        {
            if (weather.Kind == Effect.Storm && weather.AlreadyStarted)
                return restartMinute is long restart
                    ? text("WeatherStormRestart", new object[] { Time(restart, now, false, text, approximate: true, twelveHours: twelveHours) })
                    : text("WeatherStormNow", Array.Empty<object>());
            bool round = !weather.Front.HasValue;
            string start = Time(weather.Start, now, round, text,
                approximate: weather.Uncertain || weather.Kind == Effect.Turns, twelveHours: twelveHours);
            if (weather.Kind == Effect.Turns)
                return text("WeatherTurn", new object[] { weather.From, weather.To, start, 100 * weather.ShadowFrom, 100 * weather.ShadowTo });
            string at = weather.Uncertain ? start : text("WeatherFrom", new object[] { start });
            string until = weather.End is long finish ?
                text("WeatherUntil", new object[] { Time(finish, now, round, text, approximate: weather.EndUncertain, twelveHours: twelveHours) }) : null;
            if (weather.Kind == Effect.Storm)
                return text(weather.Uncertain ? "WeatherStormLikely" : "WeatherStorm",
                    new object[] { at });
            if (weather.Kind is Effect.ReducedPower or Effect.FrontArrival)
                return text("Weather" + weather.Kind, new object[] { at });
            string key = "Weather" + weather.Kind;
            bool changes = weather.Kind is Effect.PicksUp or Effect.Drops;
            if (weather.Clouds && changes)
                key += "Clouds";
            bool started = weather.AlreadyStarted || weather.Start <= now;
            if (started && changes)
                key += "Now";
            string name = text(key, Array.Empty<object>());
            if (weather.Clouds && !changes)
                name = text("WeatherAndClouds", new object[] { name });
            if (weather.Uncertain && until != null && !started)
                at = text("WeatherFrom", new object[] { start });
            string timing = started
                ? until : until == null ? at : text("WeatherRange", new object[] { at, until });
            string message = timing == null ? name : text("WeatherRange", new object[] { name, timing });
            if (weather.Kind == Effect.PicksUp && weather.PeakMw >= 0.5)
                message = text("WeatherPeak", new object[] { message, weather.PeakMw });
            if (weather.WeakFollows)
                message += ". " + text("WeatherWeakFollows", Array.Empty<object>());
            return message;
        }

        internal static string DescribeDelivery(Event weather, DeliveryStage stage, long now,
            Func<string, object[], string> text, bool twelveHours = false)
        {
            if (stage == DeliveryStage.Arrival && !weather.IsStormImpact)
                return text("WeatherFrontArrived", Array.Empty<object>());
            return Describe(weather, now, text, twelveHours: twelveHours);
        }

        internal static bool MatchesPanelForecast(Event? panel, Event weather) =>
            panel is Event shown && SameEvent(shown, weather);
    }
}
