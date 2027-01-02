namespace DynamicWindSolar.Systems
{
    internal struct ForecastCapacityWait
    {
        // Plants count after three checks. The closed panel checks every five seconds, the open one every second.
        private const double WaitSeconds = 10;

        internal double? Deadline { get; private set; }

        internal bool Update(double now, bool empty, bool hasRenewablePlants)
        {
            if (!empty || !hasRenewablePlants)
            {
                Deadline = null;
                return false;
            }

            Deadline ??= now + WaitSeconds;
            return now < Deadline.Value;
        }
    }
}
