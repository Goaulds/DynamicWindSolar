using System;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    public partial class ForecastSystem
    {
        private struct StoredPower
        {
            public double Charge, Capacity, ChargeLimit, DischargeLimit, StepEnergy;
            public double DepletionPower;
            public double DieselOutput, DieselStart, DieselStop;
            public WindChargeForecast WindCharging;
            public bool Solar, Emergency, DieselRunning;

            public double AvailableDischarge(bool atNight) => Solar && atNight ? 0 : DischargeLimit;
        }

        private struct WindChargeForecast
        {
            public readonly float[] Output;
            private readonly double m_LimitNow, m_MaxLimit;
            public double IntervalLimit;

            public WindChargeForecast(float[] output, double limitNow, double maxLimit)
            {
                Output = output;
                m_LimitNow = math.clamp(limitNow, 0, maxLimit);
                m_MaxLimit = maxLimit;
                IntervalLimit = m_LimitNow;
            }

            public readonly double LimitAt(int right, double mix)
            {
                double current = Output[0];
                double future = math.lerp((double)Output[right - 1], Output[right], mix);
                if (!math.isfinite(current) || !math.isfinite(future))
                    return m_LimitNow;

                // Follow changes in this turbine's weather-driven output from its live charge ceiling.
                // On a mixed plant this approximates the game's efficiency factors with the combined output.
                // A zero live ceiling supplies no ratio. Use nominal power to scale recovery from that reading.
                double scale = m_LimitNow > 0 && current > 0 ? m_LimitNow / current : m_MaxLimit;
                return math.clamp(m_LimitNow + (future - current) * scale, 0, m_MaxLimit);
            }
        }

        private void UpdateWindChargeLimits(int right, double mix)
        {
            for (int i = 0; i < m_Storage.Count; i++)
            {
                var cell = m_Storage[i];
                if (cell.WindCharging.Output == null)
                    continue;
                cell.WindCharging.IntervalLimit = cell.WindCharging.LimitAt(right, mix);
                m_Storage[i] = cell;
            }
        }

        private struct WarningWindow
        {
            public double? Start;
            public double End;

            public bool Overlaps(double from, double to) => Start.HasValue && from < End && to > Start.Value;

            public void Observe(double from, double to, bool active, double hours, WarningWindow previous, double now)
            {
                if (Start.HasValue && End - Start.Value >= hours / 24 - 1e-8 && (!active || from > End))
                    return;
                if (!active)
                {
                    Start = null;
                    return;
                }
                if (!Start.HasValue || from > End)
                    Start = from == now && previous.Overlaps(from, to) && previous.Start < now ? previous.Start : from;
                End = to;
            }

            public WarningWindow Qualified(double hours) =>
                End - Start >= hours / 24 - 1e-8 ? this : default;
        }

        private readonly struct StorageDaylight
        {
            private readonly bool m_StartsLit;
            private readonly System.Collections.Generic.List<double> m_Changes;

            public StorageDaylight(bool startsLit, double firstChange = double.PositiveInfinity,
                double secondChange = double.PositiveInfinity)
            {
                m_StartsLit = startsLit;
                m_Changes = double.IsPositiveInfinity(firstChange) ? null : new System.Collections.Generic.List<double>(2) { firstChange };
                if (m_Changes != null && !double.IsPositiveInfinity(secondChange))
                    m_Changes.Add(secondChange);
            }

            private StorageDaylight(bool startsLit, System.Collections.Generic.List<double> changes)
            {
                m_StartsLit = startsLit;
                m_Changes = changes;
            }

            public static StorageDaylight ForDay(double midnight, Func<double, float> sun)
            {
                const int probesPerDay = 96;
                const double interval = 1.0 / probesPerDay;
                double middle = midnight;
                float before = sun(midnight - interval), current = sun(midnight);
                bool startsLit = current > 0;
                System.Collections.Generic.List<double> changes = null;
                for (int i = 1; i <= probesPerDay + 1; i++)
                {
                    double right = midnight + i * interval;
                    float after = sun(right);
                    bool lit = current > 0;
                    if ((after > 0) != lit)
                    {
                        if (i <= probesPerDay)
                            AddCrossing(middle, right, lit);
                    }
                    else if ((before > 0) == lit && (lit
                        ? current < before && current <= after
                        : current > before && current >= after))
                    {
                        // Near a polar sunrise or sunset, both crossings can fall between probes.
                        double a = math.max(midnight, middle - interval), b = math.min(midnight + 1, right);
                        for (int j = 0; j < 20; j++)
                        {
                            double u = math.lerp(a, b, 1.0 / 3), v = math.lerp(a, b, 2.0 / 3);
                            if (lit ? sun(u) > sun(v) : sun(u) < sun(v))
                                a = u;
                            else
                                b = v;
                        }
                        double extreme = (a + b) / 2;
                        if ((sun(extreme) > 0) != lit)
                        {
                            AddCrossing(math.max(midnight, middle - interval), extreme, lit);
                            AddCrossing(extreme, math.min(midnight + 1, right), !lit);
                        }
                    }
                    middle = right;
                    before = current;
                    current = after;
                }
                return new StorageDaylight(startsLit, changes);

                void AddCrossing(double a, double b, bool lit)
                {
                    for (int i = 0; i < 20; i++)
                    {
                        double probe = (a + b) / 2;
                        if ((sun(probe) > 0) == lit)
                            a = probe;
                        else
                            b = probe;
                    }
                    (changes ??= new System.Collections.Generic.List<double>(2)).Add((a + b) / 2);
                }
            }

            public bool Split(double from, ref double to)
            {
                bool lit = m_StartsLit;
                if (m_Changes != null)
                    foreach (double change in m_Changes)
                    {
                        if (from < change)
                        {
                            to = math.min(to, change);
                            break;
                        }
                        lit = !lit;
                    }
                return lit;
            }
        }

        private double ChargeBattery(double powerStart, double powerEnd, float light, double ticks, bool firstPart)
        {
            double added = 0;
            for (double at = 0; (1 - at) * ticks > 1e-8;)
            {
                double available = 0, untilFull = double.PositiveInfinity;
                for (int i = 0; i < m_Storage.Count; i++)
                {
                    var cell = m_Storage[i];
                    double room = cell.Capacity - cell.Charge;
                    if (m_HasDiesel && firstPart && at == 0)
                    {
                        // Keep the original headroom cap through every split of the diesel tick.
                        cell.StepEnergy = room;
                        m_Storage[i] = cell;
                    }
                    double limit = room > EmptyCharge ? Limit(cell) : 0;
                    if (limit > 0)
                    {
                        available += limit;
                        untilFull = math.min(untilFull, room / limit);
                    }
                }
                if (available <= 0)
                    break;

                double start = math.lerp(powerStart, powerEnd, at);
                double next = 1;
                if ((start < available && powerEnd > available) || (start > available && powerEnd < available))
                {
                    double crossing = math.lerp(at, 1, (available - start) / (powerEnd - start));
                    if (crossing > at + 1e-10)
                        next = crossing;
                }

                double shareA = math.clamp(start / available, 0, 1);
                double shareB = math.clamp(math.lerp(powerStart, powerEnd, next) / available, 0, 1);
                double span = (next - at) * ticks;
                double atLimit = (shareA + shareB) / 2 * span;
                if (atLimit >= untilFull)
                {
                    // Integrate the capped ramp only as far as the first full pack.
                    double rate = untilFull / span;
                    double root = math.sqrt(math.max(0, shareA * shareA + 2 * (shareB - shareA) * rate));
                    next = math.lerp(at, next, math.saturate(2 * rate / (shareA + root)));
                    atLimit = untilFull;
                }
                for (int i = 0; i < m_Storage.Count; i++)
                {
                    var cell = m_Storage[i];
                    double room = cell.Capacity - cell.Charge;
                    if (room <= EmptyCharge)
                        continue;
                    double moved = math.min(room, Limit(cell) * atLimit);
                    if (moved <= 0)
                        continue;
                    cell.Charge += moved;
                    cell.DepletionPower = 0;
                    if (!cell.Emergency)
                        added += moved;
                    m_Storage[i] = cell;
                }
                at = next;
            }
            return added;

            double Limit(StoredPower cell)
            {
                double limit = cell.WindCharging.Output != null
                    ? cell.WindCharging.IntervalLimit : cell.ChargeLimit * (cell.Solar ? light : 1);
                return m_HasDiesel ? math.min(limit, cell.StepEnergy) : limit;
            }
        }

        private const double EmptyCharge = 0.0001;

        private double UsableCharge(bool solarBlocked)
        {
            double charge = 0;
            foreach (var cell in m_Storage)
                if (!cell.Emergency && cell.AvailableDischarge(solarBlocked) > 0)
                    charge += cell.Charge;
            return charge;
        }

        private double DischargeLimit(bool solarBlocked, out double ticksToFirstEmpty, out double normalPower,
            out double lostNormalPower)
        {
            double power = normalPower = lostNormalPower = 0;
            ticksToFirstEmpty = double.PositiveInfinity;
            for (int i = 0; i < m_Storage.Count; i++)
            {
                var cell = m_Storage[i];
                double limit = cell.AvailableDischarge(solarBlocked);
                cell.StepEnergy = cell.Charge > EmptyCharge ? (m_HasDiesel ? math.min(limit, cell.Charge) : limit) : 0;
                if (cell.StepEnergy > 0)
                {
                    power += cell.StepEnergy;
                    if (!cell.Emergency)
                        normalPower += cell.StepEnergy;
                    ticksToFirstEmpty = math.min(ticksToFirstEmpty, cell.Charge / cell.StepEnergy);
                }
                else if (!cell.Emergency && limit > 0)
                    lostNormalPower += cell.DepletionPower;
                m_Storage[i] = cell;
            }
            return power;
        }

        private double DischargeBattery(double ticksAtLimit, out bool normalDepleted)
        {
            double daily = 0;
            normalDepleted = false;
            for (int i = 0; i < m_Storage.Count; i++)
            {
                var cell = m_Storage[i];
                double moved = math.min(cell.Charge, cell.StepEnergy * ticksAtLimit);
                cell.Charge -= moved;
                if (!cell.Emergency)
                {
                    daily += moved;
                    if (moved > 0)
                    {
                        // Retain usable power before the per-tick energy cap tapers toward zero.
                        cell.DepletionPower = math.max(cell.DepletionPower, cell.StepEnergy);
                        normalDepleted |= cell.Charge <= EmptyCharge;
                    }
                }
                m_Storage[i] = cell;
            }
            return daily;
        }

        private void RechargeFromDiesel(double ticks)
        {
            for (int i = 0; i < m_Storage.Count; i++)
            {
                var cell = m_Storage[i];
                if (cell.DieselOutput <= 0)
                    continue;
                double threshold = cell.DieselRunning ? cell.DieselStop : cell.DieselStart;
                cell.DieselRunning = cell.Charge < threshold * cell.Capacity;
                if (cell.DieselRunning)
                    cell.Charge = math.min(cell.Capacity, cell.Charge + cell.DieselOutput * ticks);
                m_Storage[i] = cell;
            }
        }

        private double ModelledBatteryCharge()
        {
            double charge = 0;
            foreach (var cell in m_Storage)
                if (!cell.Emergency)
                    charge += cell.Charge;
            return charge;
        }

        private void RecordActiveBatteryCharge(double day) =>
            m_ActiveBatteryCurve.Add((day, m_UnmodelledBatteryCharge + ModelledBatteryCharge()));

        private void SimulateStorage(double from, double to, double deficitA, double deficitB, bool predictBattery,
            bool daylight, bool nightSupply, Func<double, float> sunlight, double threshold, ref WarningWindow shortage,
            ref double charge, ref (double Day, double Deficit)? firstDepletion, ref double? firstRecovery)
        {
            double tick = 1 / m_BatteryTicksPerDay;
            bool diesel = predictBattery && m_HasDiesel;
            bool surplus = deficitA + deficitB < 0;
            bool solarBlocked = !daylight && !nightSupply;
            double duration = to - from;
            bool solarCharging = predictBattery && surplus && daylight && sunlight != null &&
                m_Storage.Exists(cell => cell.Solar && cell.ChargeLimit > 0 && cell.Capacity - cell.Charge > EmptyCharge);
            int lightParts = solarCharging ? Math.Max(1, (int)Math.Ceiling(duration * (1440.0 / 5) - 1e-9)) : 0;
            int lightPart = 0;
            double lightEnd = from;
            float light = 0f;
            for (double start = from; start < to;)
            {
                // Diesel adds energy after the grid flow, with its own start and stop thresholds.
                double end = diesel ? math.min(to, start + tick) : to;
                double a = math.lerp(deficitA, deficitB, (start - from) / duration);
                double b = math.lerp(deficitA, deficitB, (end - from) / duration);
                double ticks = (end - start) * m_BatteryTicksPerDay;
                if (predictBattery && surplus)
                {
                    double usableBefore = UsableCharge(solarBlocked);
                    double partPower = -a;
                    bool firstPart = true;
                    for (double partStart = start; partStart < end;)
                    {
                        if (solarCharging && partStart >= lightEnd)
                        {
                            double next = ++lightPart == lightParts ? to : math.lerp(from, to, lightPart / (double)lightParts);
                            light = sunlight((lightEnd + next) / 2);
                            lightEnd = next;
                        }
                        double partEnd = solarCharging ? math.min(end, lightEnd) : end;
                        double powerEnd = partEnd == end ? -b : -math.lerp(deficitA, deficitB, (partEnd - from) / duration);
                        double partTicks = (partEnd - partStart) * m_BatteryTicksPerDay;
                        if (partTicks > 1e-8)
                        {
                            charge += ChargeBattery(partPower, powerEnd, light, partTicks, firstPart);
                            firstPart = false;
                        }
                        partStart = partEnd;
                        partPower = powerEnd;
                    }
                    if (UsableCharge(solarBlocked) > usableBefore + EmptyCharge)
                        firstRecovery ??= start;
                }
                else if (!surplus)
                    DispatchDeficit(start, end, a, b, predictBattery, solarBlocked, threshold,
                        ref shortage, ref charge, ref firstDepletion);
                if (diesel)
                    RechargeFromDiesel(ticks);
                start = end;
            }
            if (surplus)
                shortage.Observe(from, to, false, 1, m_Shortage, m_PowerDay);
        }

        private void DispatchDeficit(double from, double to, double deficitA, double deficitB, bool useBattery,
            bool solarBlocked, double threshold, ref WarningWindow shortage,
            ref double charge, ref (double Day, double Deficit)? firstDepletion)
        {
            double ticks = (to - from) * m_BatteryTicksPerDay;
            for (double at = 0; at < 1;)
            {
                double start = math.lerp(deficitA, deficitB, at);
                double ticksToEmpty = double.PositiveInfinity;
                double cap = useBattery ? DischargeLimit(solarBlocked, out ticksToEmpty, out _, out _) : 0;
                double next = 1;
                if ((start < cap && deficitB > cap) || (start > cap && deficitB < cap))
                {
                    double crossing = math.lerp(at, 1, (cap - start) / (deficitB - start));
                    if (crossing > at + 1e-10)
                        next = crossing;
                }

                double suppliedA = math.clamp(start, 0, cap);
                double suppliedB = math.clamp(math.lerp(deficitA, deficitB, next), 0, cap);
                double span = (next - at) * ticks;
                double moved = (suppliedA + suppliedB) / 2 * span;
                double reserve = cap > 0 ? cap * ticksToEmpty : double.PositiveInfinity;
                bool depleted = moved > 0 && moved >= reserve - EmptyCharge;
                if (depleted)
                {
                    // Integrate the linear supply up to the exact time this cell runs out.
                    double rate = reserve / span;
                    double root = math.sqrt(math.max(0, suppliedA * suppliedA + 2 * (suppliedB - suppliedA) * rate));
                    next = math.lerp(at, next, math.saturate(2 * rate / (suppliedA + root)));
                    moved = reserve;
                }
                double day = math.lerp(from, to, next);
                if (moved > 0)
                {
                    double normalEnergy = DischargeBattery(depleted ? ticksToEmpty : moved / cap, out bool normalDepleted);
                    if (normalEnergy > 0)
                    {
                        charge = math.max(0, charge - normalEnergy);
                        if (normalDepleted && !firstDepletion.HasValue)
                        {
                            double demandGap = math.lerp(deficitA, deficitB, next);
                            double remaining = DischargeLimit(solarBlocked, out _, out double normalRemaining,
                                out double lostNormalPower);
                            // Count lost regular reserve only where it was needed to cover the deficit.
                            if (charge <= EmptyCharge ||
                                math.min(demandGap, normalRemaining + lostNormalPower) - normalRemaining > CityPowerTolerance)
                                firstDepletion = (day, math.max(0, demandGap - remaining));
                        }
                        if (!m_HasDiesel && next < 1 && day > m_BatteryCurve[m_BatteryCurve.Count - 1].Day)
                        {
                            m_BatteryCurve.Add((day, charge));
                            if (m_ActiveBatteryCurve.Count > 0 && day <= m_PowerDay + 1)
                                RecordActiveBatteryCharge(day);
                        }
                    }
                }

                double end = math.lerp(deficitA, deficitB, next);
                double startDay = math.lerp(from, to, at);
                double suppliedAtEnd = math.clamp(end, 0, cap);
                double gapA = start - suppliedA;
                double gapB = end - suppliedAtEnd;
                ObserveShortage(startDay, day, gapA, gapB, threshold, ref shortage);
                at = next;
            }
        }

        private void ObserveShortage(double from, double to, double start, double end, double threshold,
            ref WarningWindow shortage)
        {
            bool first = start > threshold, last = end > threshold;
            if (first != last)
            {
                double crossing = math.lerp(from, to, (threshold - start) / (end - start));
                if (crossing > from)
                    shortage.Observe(from, crossing, first, 1, m_Shortage, m_PowerDay);
                from = crossing;
            }
            if (to > from)
                shortage.Observe(from, to, last, 1, m_Shortage, m_PowerDay);
        }
    }
}
