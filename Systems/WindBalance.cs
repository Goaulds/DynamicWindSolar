using System;
using System.Globalization;
using System.IO;
using Unity.Mathematics;

namespace DynamicWindSolar
{
    public enum WindBalanceMode { Gentle, Balanced, Strong, Classic }
    public enum WindBalanceNoticeStatus { Unchecked, Ineligible, Eligible, Unknown }
}

namespace DynamicWindSolar.Systems
{
    internal readonly struct WindBalance
    {
        private readonly WindBalanceMode m_Mode;
        private readonly float m_Slider;
        internal readonly float Subtraction;

        internal WindBalance(WindBalanceMode mode, float typicalKmH, int strength)
        {
            m_Mode = mode;
            m_Slider = math.clamp(strength, 25, 200) / 100f;
            Subtraction = mode == WindBalanceMode.Classic || !math.isfinite(typicalKmH)
                ? 0f : typicalKmH <= 36f ? 0.35f * math.saturate((typicalKmH - 24f) / 12f)
                : math.lerp(0.35f, 0.45f, math.saturate((typicalKmH - 36f) / 9f));
        }

        // Classic keeps the slider at the start of the 1.4.1 calculation for float equality.
        internal float InitialStrength => m_Mode == WindBalanceMode.Classic ? m_Slider : 1f;

        internal bool UsesTrialF(Settings settings) => UsesTrialF(settings, m_Mode);

        internal static bool UsesTrialF(Settings settings, WindBalanceMode mode) =>
            mode != WindBalanceMode.Classic && settings?.DynamicWind == true;

        internal float Apply(float weatherStrength)
        {
            if (m_Mode == WindBalanceMode.Classic)
                return weatherStrength;

            float preset = m_Mode == WindBalanceMode.Gentle ? 0.85f : m_Mode == WindBalanceMode.Strong ? 1.15f : 1f;
            return Math.Max(0f, weatherStrength - Subtraction) * preset * m_Slider;
        }

        internal float Limit(float weatherStrength, float cap = 2f) =>
            math.clamp(Apply(weatherStrength), 0.1f, cap);
    }

    internal struct TypicalWind
    {
        internal const float DryDepth = 0.1f;
        private double m_Cubes;
        private int m_Count;

        internal void Add(float speedKmH, float depth)
        {
            if (depth >= 0f && depth <= DryDepth && speedKmH >= 0f && !float.IsInfinity(speedKmH))
            {
                m_Cubes += (double)speedKmH * speedKmH * speedKmH;
                m_Count++;
            }
        }

        internal float Speed => m_Count == 0 ? float.NaN : (float)Math.Pow(m_Cubes / m_Count, 1.0 / 3.0);
    }

    internal static class WindBaseline
    {
        internal static float Read(string path) =>
            float.TryParse(File.ReadAllText(path), NumberStyles.Float, CultureInfo.InvariantCulture, out float speed) &&
                math.isfinite(speed) && speed >= 0f ? speed : float.NaN;

        internal static float Store(string path, float speed)
        {
            if (path == null || !math.isfinite(speed) || speed < 0f)
                return speed;

            string folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            string temporary = Path.Combine(folder, Path.GetRandomFileName());
            try
            {
                File.WriteAllText(temporary, speed.ToString("R", CultureInfo.InvariantCulture));
                try
                {
                    File.Move(temporary, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    float saved = Read(path);
                    if (math.isfinite(saved))
                        return saved;
                    File.Replace(temporary, path, null);
                }
                return speed;
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
