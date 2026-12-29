using System;
using System.Diagnostics;

namespace DynamicWindSolar.Systems
{
    internal struct UpdateTimings
    {
        private const uint LogInterval = 8192;
        private uint m_FirstFrame;
        private int m_Count;
        private double m_TotalMs;
        private double m_MaxMs;

        public void Record(string operation, uint frame, long start)
        {
            double elapsed = (Stopwatch.GetTimestamp() - start) * (1000.0 / Stopwatch.Frequency);
            if (m_Count == 0)
                m_FirstFrame = frame;
            m_Count++;
            m_TotalMs += elapsed;
            m_MaxMs = Math.Max(m_MaxMs, elapsed);
            if (frame - m_FirstFrame < LogInterval)
                return;

            Mod.Log.Info($"{operation} | {m_Count} samples, average={m_TotalMs / m_Count:F3} ms, maximum={m_MaxMs:F3} ms.");
            this = default;
        }
    }
}
