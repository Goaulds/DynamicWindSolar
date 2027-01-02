using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal static class WindMapAnnualScale
    {
        internal static readonly string Stops = $"{WindSiteClimate.FairFrom},{WindSiteClimate.GoodFrom},{WindSiteClimate.ExcellentFrom}";
        // Now, Average and both legends share the wind colours. The last colour is the legend's wind shadow.
        internal const string Palette = "#A8D9FF,#43D9B6,#E6A22C,#FF8874,#A756F2";
        internal const string OutlineColor = "#0C1018";
        internal const string ShadowStreakColor = "#E3C4FF";

        internal static SiteRating Rating(float percent) =>
            WindSiteClimate.BandAt(WindSiteClimate.RoundPercent(percent)).Rating;

        internal static bool AverageMode(bool? playerChoice, bool placement) => playerChoice ?? placement;
    }

    internal struct WindMapPalette
    {
        private float3x4 m_Stops;
        internal readonly float3 Shadow;
        internal readonly float3 ShadowStreak;
        internal readonly float3 Outline;

        internal WindMapPalette(string legend)
        {
            var colors = Array.ConvertAll(legend.Split(','), ParseColor);
            m_Stops = new float3x4(colors[0], colors[1], colors[2], colors[3]);
            Shadow = colors[4];
            ShadowStreak = ParseColor(WindMapAnnualScale.ShadowStreakColor);
            Outline = ParseColor(WindMapAnnualScale.OutlineColor);
        }

        internal static float SpeedIndex(float speed) => speed < 25f ? math.saturate((speed - 10f) / 15f) :
            speed < 35f ? 1f + (speed - 25f) / 10f : 2f + math.saturate((speed - 35f) / 10f);

        internal float3 ColorAt(float index)
        {
            int first = (int)index;
            return math.lerp(m_Stops[first], m_Stops[math.min(first + 1, 3)], index - first);
        }

        internal static float3 ParseColor(string hex)
        {
            int rgb = Convert.ToInt32(hex.Substring(1), 16);
            return new float3(rgb >> 16, (rgb >> 8) & 255, rgb & 255) / 255f;
        }
    }

    internal readonly struct WindMapShadowPalette
    {
        private static readonly float3 s_DayPatch = WindMapPalette.ParseColor("#602895");
        private static readonly float3 s_DarkStreak = WindMapPalette.ParseColor("#5A189A");
        private static readonly float3 s_DaylightStreak = WindMapPalette.ParseColor("#380968");
        private static readonly float3 s_LightOutline = WindMapPalette.ParseColor("#F2DFFF");
        private static readonly float3 s_DaylightOutline = WindMapPalette.ParseColor("#281335");
        private static readonly float3 s_DaylightSeparator = WindMapPalette.ParseColor("#79549C");

        internal readonly float3 Patch, Streak, Outline, Separator;
        internal readonly float OutlineWidthMultiplier, SeparatorShare;
        private readonly float m_OpacityScale, m_Daylight;

        internal WindMapShadowPalette(WindMapPalette palette, float groundBrightness, float daylight = 0f)
        {
            float streakBlend = math.max(daylight, math.smoothstep(0.20f, 0.43f, groundBrightness));
            float patchBlend = math.max(daylight, math.smoothstep(0.22f, 0.55f, groundBrightness));
            // Hold the dark outline through the streak's low-contrast transition.
            float outlineBlend = math.smoothstep(0.63f, 0.71f, groundBrightness);
            Patch = math.lerp(palette.Shadow, s_DayPatch, patchBlend);
            Streak = math.lerp(math.lerp(palette.ShadowStreak, s_DarkStreak, streakBlend), s_DaylightStreak, daylight);
            Outline = math.lerp(math.lerp(palette.Outline, s_LightOutline, outlineBlend), s_DaylightOutline, daylight);
            Separator = math.lerp(Streak, s_DaylightSeparator, daylight);
            SeparatorShare = 0.10f * daylight;
            OutlineWidthMultiplier = 1f + 2f * streakBlend * (1f - streakBlend);
            m_OpacityScale = math.lerp(1f, 1.3f, patchBlend);
            m_Daylight = daylight;
        }

        internal float PatchOpacity(float opacity)
        {
            // Map the combined wake strength once. The soft toe preserves the fade to transparent.
            float strength = math.saturate(opacity / WindMapShadows.MaxOpacity);
            float daylightOpacity = 0.50f * math.lerp(strength * (2f - strength),
                math.smoothstep(0f, 1f, strength), 0.75f);
            return math.lerp(opacity * m_OpacityScale, daylightOpacity, m_Daylight);
        }

        internal float StreakTaper(float segmentOpacity) =>
            math.lerp(segmentOpacity, math.sqrt(segmentOpacity), m_Daylight);

        internal static WindMapShadowPalette ForLighting(WindMapPalette palette, float? sunSine, float sunIntensity, float cloudiness)
        {
            // Sun elevation gives a stable daylight transition even when lux underestimates the lit terrain.
            float sine = sunSine.GetValueOrDefault();
            float daylight = math.isfinite(sine) ? math.smoothstep(0.20f, 0.42f, sine) : 0f;
            return new WindMapShadowPalette(palette, EstimateGroundBrightness(sunSine, sunIntensity, cloudiness), daylight);
        }

        internal static float EstimateGroundBrightness(float? sunSine, float sunIntensity, float cloudiness)
        {
            // Approximate display luminance from ambient night light and the live sun on flat ground.
            float sine = sunSine.GetValueOrDefault();
            float sunlight = math.isfinite(sine) && math.isfinite(sunIntensity)
                ? math.saturate(math.max(0f, sine) * math.saturate(sunIntensity) / 0.8f) : 0f;
            float cloudCover = math.isfinite(cloudiness) ? math.saturate(cloudiness) : 0f;
            return 0.055f + 0.665f * sunlight * sunlight * math.lerp(1f, 0.7f, cloudCover);
        }
    }

    internal sealed class WindMapAnnualCache<TInputs, TCell, TValue>
    {
        private readonly Dictionary<TCell, TValue> m_Cells = new();
        private TInputs m_Inputs;
        private bool m_HasInputs;

        internal int Count => m_Cells.Count;

        internal bool Select(TInputs inputs)
        {
            if (m_HasInputs && EqualityComparer<TInputs>.Default.Equals(m_Inputs, inputs))
                return false;
            m_Inputs = inputs;
            m_HasInputs = true;
            m_Cells.Clear();
            return true;
        }

        internal bool TryGet(TCell cell, out TValue value) => m_Cells.TryGetValue(cell, out value);
        internal void Store(TCell cell, TValue value) => m_Cells[cell] = value;

        internal void ClearCells() => m_Cells.Clear();

        internal void Clear()
        {
            m_HasInputs = false;
            m_Cells.Clear();
        }
    }
}
