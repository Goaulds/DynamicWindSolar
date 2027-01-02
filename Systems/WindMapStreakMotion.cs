using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal static class WindMapStreakMotion
    {
        internal const float PathCells = 3f;
        internal const float WakeSpeedScale = 0.9f;
        internal const int Segments = 9;
        internal const float MinDrawSpan = 0.01f;
        internal const float MinWakeOpacity = 0.005f;

        internal static float WindLength(float strength) => math.lerp(0.4f, 1.6f, strength) / PathCells;

        internal static float WindRate(float strength, float length) =>
            (0.05f + 1.3f * strength * math.sqrt(strength)) / PathCells / (1f + length);

        // Close wakes cycle along their own path. Extra travel spaces out short wakes in the distance.
        internal static float WakeTravel(float windPath, float wakePath, float length, float cameraSpacing) =>
            wakePath + length + ZoomThinning(cameraSpacing) * math.max(0f, windPath - wakePath);

        internal static float WakeRate(float windRate, float windTravel, float wakeTravel) =>
            WakeSpeedScale * windRate * math.min(1f, windTravel / wakeTravel);

        internal static float WakeOpacity(float cameraSpacing, float separation)
        {
            float start = math.clamp(separation, 32f, 256f);
            return (1f - math.smoothstep(128f, 256f, cameraSpacing)) *
                (1f - ZoomThinning(cameraSpacing) * math.smoothstep(start, 2f * start, cameraSpacing));
        }

        private static float ZoomThinning(float cameraSpacing) => math.smoothstep(96f, 192f, cameraSpacing);

        internal static float SegmentOpacity(int part) => math.smoothstep(0.10f, 1f, part / (float)Segments);

        internal static float WakeSpan(float phase, float path, float length, float travel, out float tail, out float head)
        {
            float front = (phase - 0.5f) * travel + 0.5f * (path + length);
            tail = math.saturate((front - length) / path);
            head = math.saturate(front / path);
            float visiblePhase = front / (path + length);
            float fade = math.lerp(0.25f, 0.5f, math.smoothstep(0.75f, 1f, length / path));
            return math.smoothstep(0f, fade, math.min(visiblePhase, 1f - visiblePhase));
        }

        internal static float RecenterWake(float phase, float previousLength, float previousTravel, float length, float travel)
        {
            // Keep the head of the copy nearest the middle in place while its length and pitch ease to the new zoom.
            float offset = phase - 0.5f * math.round(2f * phase);
            return phase + (offset * (previousTravel - travel) + 0.5f * (previousLength - length)) / travel;
        }
    }
}
