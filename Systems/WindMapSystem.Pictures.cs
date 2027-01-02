using System;
using System.Diagnostics;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace DynamicWindSolar.Systems
{
    internal partial class WindMapSystem
    {
        private readonly WindMapPictures<NowFrame> m_Pictures = new(s_MapHeights.Length);
        private NowFrame m_PartialPicture;
        private bool m_Prewarming;
        private uint m_PictureRevision;
        private bool m_RefreshLive;
        private const double AverageDrawSliceSeconds = 0.0007;

        private readonly struct PictureInputs : IEquatable<PictureInputs>
        {
            internal readonly (Entity Prefab, Entity Original, int Height, bool Average) Selection;
            internal readonly (bool Hub, float Shadow, bool Storm, bool Boost, bool G45) Settings;
            internal readonly (uint Climate, uint Farm, uint Terrain, uint Settings) Revisions;
            internal readonly (float Rated, int Production, float CutOut, float SiteScale, float PrefabScale,
                (float Height, float Diameter) Rotor) Rating;

            internal PictureInputs((Entity Prefab, Entity Original, int Height, bool Average) selection,
                (bool Hub, float Shadow, bool Storm, bool Boost, bool G45) settings,
                (uint Climate, uint Farm, uint Terrain, uint Settings) revisions,
                (float, int, float, float, float, (float, float)) rating)
            {
                Selection = selection;
                Settings = settings;
                Revisions = revisions;
                Rating = rating;
            }

            public bool Equals(PictureInputs other) => Selection.Equals(other.Selection) && Settings.Equals(other.Settings) &&
                Revisions.Equals(other.Revisions) && Rating.Equals(other.Rating);
            public override bool Equals(object obj) => obj is PictureInputs other && Equals(other);
            public override int GetHashCode() => (Selection, Settings, Revisions, Rating).GetHashCode();
        }

        private PictureInputs ReadPictureInputs(bool average, Entity prefab, Entity original, int height, Settings settings,
            out WindPoweredData rated)
        {
            float shadow = settings.WindShadow && m_Turbines.LocalWindEnabled(settings) ? WindFarm.Strength(settings) : 0f;
            bool storm = settings.StormControl && !FeatureFailures.Disabled(Feature.Storm);
            var sites = m_Turbines.SitePlacement;
            (float, int, float, float, float, (float, float)) rating = default;
            rated = default;
            if (average && prefab != Entity.Null)
            {
                rated = m_Turbines.ReadMapRating(prefab, original);
                var heights = m_Turbines.SiteSpeedMultipliers(original, prefab, settings.HubHeight);
                rating = (rated.m_MaximumWind, rated.m_Production, sites.SiteCutOut(m_Turbines, prefab, heights.Prefab / heights.Site),
                    heights.Site, heights.Prefab, m_Turbines.WakeDimensions(original, prefab));
            }
            return new PictureInputs((prefab, original, height, average),
                (settings.HubHeight, shadow, storm, m_Turbines.PowerBoostEnabled(settings), WindFarm.UsesG45(settings)),
                (sites.ClimateRevision, sites.FarmRevision, m_Turbines.MapTerrainRevision, m_PictureRevision), rating);
        }

        private bool PictureWork => m_NowCapturing || m_NowWork != null || m_NowProjecting;

        private static bool CameraMatters(PictureInputs inputs) => !inputs.Selection.Average || inputs.Settings.Shadow > 0f;

        private bool ExactPicture(NowFrame picture, PictureInputs inputs, (int2 Cell, float Spacing) view, Matrix4x4 camera) =>
            picture != null && picture.Stamp.Matches(inputs, view, camera, CameraMatters(inputs)) &&
            picture.Deleting.SetEquals(m_Deleting);

        private void ShowPicture(PictureInputs inputs, (int2 Cell, float Spacing) view, Matrix4x4 camera, double time)
        {
            int heightIndex = Array.IndexOf(s_MapHeights, inputs.Selection.Height);
            bool average = inputs.Selection.Average;
            var picture = heightIndex < 0 ? null : m_Pictures.Get(average, heightIndex);
            if (!Drawable(picture))
                picture = null;
            if (Drawable(m_PartialPicture) && (picture == null ||
                (ExactPicture(m_PartialPicture, inputs, view, camera) && !ExactPicture(picture, inputs, view, camera))))
                picture = m_PartialPicture;
            // On a first visit, keep the previous height until the new picture is ready. The legend names the height shown.
            if (picture == null && !average && heightIndex >= 0 && m_NowFront != null)
            {
                var shown = m_NowFront.Stamp.Inputs;
                if (!shown.Selection.Average && shown.Selection.Height != 0 && m_NowFront.Deleting.SetEquals(m_Deleting) &&
                    m_NowFront.Stamp.CanDraw(shown, view, false, time, Radius))
                    picture = m_NowFront;
            }
            SetFrontPicture(picture);

            bool Drawable(NowFrame candidate) => candidate != null && candidate.Deleting.SetEquals(m_Deleting) &&
                candidate.Stamp.CanDraw(inputs, view, average, time, candidate.Preview ? 0 : Radius);
        }

        private void SetFrontPicture(NowFrame picture)
        {
            m_NowFront = picture;
            int height = picture?.Stamp.Inputs.Selection.Height ?? 0;
            int rotor = picture?.RotorHeight ?? 0;
            if (DisplayedHeight.value != height)
                DisplayedHeight.Update(height);
            if (RotorHeight.value != rotor)
                RotorHeight.Update(rotor);
        }

        private void UpdatePictures((int2 Cell, float Spacing) view, Settings settings)
        {
            var camera = m_Camera.activeCamera;
            if (camera == null)
                return;
            var frustum = camera.nonJitteredProjectionMatrix * camera.worldToCameraMatrix;
            var sites = m_Turbines.SitePlacement;
            bool average = Average.value;
            long deadline = TurbineSystem.PlacementWind.ClimateDeadline();
            m_AnnualCursor = null;
            if (average)
            {
                long drawSlice = PictureWork ? (long)(Stopwatch.Frequency * AverageDrawSliceSeconds) : 0;
                sites.PrepareSiteClimate(m_Turbines, settings, deadline - drawSlice);
            }
            var (_, placement, height) = m_NowSelection;
            Entity prefab = average && height != 0 ? HeightPrefab(height) : placement;
            var inputs = ReadPictureInputs(average, prefab, m_Original, height, settings, out var rated);
            double time = UnityEngine.Time.realtimeSinceStartupAsDouble;
            ShowPicture(inputs, view, frustum, time);

            bool exact = ExactPicture(m_NowFront, inputs, view, frustum);
            bool needsPicture = average ? !exact || !m_NowFront.Refined : m_RefreshLive || !exact ||
                time - m_NowFront.Stamp.CapturedAt >= NowRefreshSeconds;
            if (PictureWork && (m_Prewarming ? needsPicture :
                !m_NowCapture.Inputs.Equals(inputs) || !m_NowDeleting.SetEquals(m_Deleting) ||
                (exact && !m_NowCapture.MatchesView(view, frustum, CameraMatters(inputs)))))
                CancelNow();
            if (average && placement != Entity.Null && m_NowFront != null && sites.YearReady && Stopwatch.GetTimestamp() < deadline)
                UpdateAnnualCursor(sites, settings, prefab, rated, deadline);

            bool foreground = needsPicture || (PictureWork && !m_Prewarming);
#if TESTCONTROL
            long started = Stopwatch.GetTimestamp();
#endif
            bool built = false;
            if (foreground)
            {
#if TESTCONTROL
                m_NowTiming.BeginFrame(started);
#endif
                if (PictureWork)
                    built = AdvanceNow(average ? deadline : long.MaxValue);
                else if (!average || (prefab != Entity.Null && sites.YearReady &&
                    UpdateAverage(inputs, rated, view, settings, deadline, prewarm: false) &&
                    (!exact || m_NowFront.Preview || m_NowFront.AnnualVersion != m_AnnualMapVersion)))
                {
                    if (StartPicture(inputs, view, frustum, time, average && m_NowFront == null))
                        m_RefreshLive = false;
                }
                if (built)
                    ShowPicture(inputs, view, frustum, time);
            }

            if (m_NowFront != null)
                DrawNow(camera.projectionMatrix * camera.worldToCameraMatrix);
#if TESTCONTROL
            if (foreground)
                ReportPictureWork(average, built, started);
#endif
            if (!foreground && height != 0 && Stopwatch.GetTimestamp() < deadline)
                WarmAveragePictures(height, view, frustum, settings, deadline, time);
        }

        private bool StartPicture(PictureInputs inputs, (int2 Cell, float Spacing) view, Matrix4x4 frustum,
            double time, bool preview)
        {
            if (!CaptureNow(inputs.Selection.Average, inputs.Settings.Shadow > 0f && !preview))
                return false;
            m_NowCapture = new WindMapPictureStamp<PictureInputs, Matrix4x4>(inputs, view, frustum, time);
            GeometryUtility.CalculateFrustumPlanes(frustum, m_NowFrustum);
            m_NowPreview = preview;
            m_NowDeleting.Clear();
            m_NowDeleting.UnionWith(m_Deleting);
            return true;
        }

        private void WarmAveragePictures(int selectedHeight, (int2 Cell, float Spacing) view, Matrix4x4 frustum,
            Settings settings, long deadline, double time)
        {
            var sites = m_Turbines.SitePlacement;
            sites.PrepareSiteClimate(m_Turbines, settings, deadline);
            if (!sites.YearReady || Stopwatch.GetTimestamp() >= deadline)
                return;
            for (int i = 0; i < s_MapHeights.Length; i++)
            {
                int height = s_MapHeights[i];
                if (height == selectedHeight)
                    continue;
                Entity prefab = HeightPrefab(height);
                if (prefab == Entity.Null)
                    continue;
                var inputs = ReadPictureInputs(true, prefab, Entity.Null, height, settings, out var rated);
                var picture = m_Pictures.Get(true, i);
                if (picture?.Refined == true && ExactPicture(picture, inputs, view, frustum))
                    continue;
                if (PictureWork)
                {
                    if (m_NowCapture.Matches(inputs, view, frustum, CameraMatters(inputs)) &&
                        m_NowDeleting.SetEquals(m_Deleting))
                    {
                        AdvanceNow(deadline);
                        return;
                    }
                    CancelNow();
                }
                if (UpdateAverage(inputs, rated, view, settings, deadline, prewarm: true) && Stopwatch.GetTimestamp() < deadline &&
                    StartPicture(inputs, view, frustum, time, preview: false))
                    m_Prewarming = true;
                return;
            }
        }
    }
}
