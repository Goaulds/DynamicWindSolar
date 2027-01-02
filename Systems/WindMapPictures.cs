using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    internal sealed class WindMapPictures<T> where T : class, IDisposable
    {
        private readonly T[] m_Pictures;
        private readonly int m_Heights;

        internal WindMapPictures(int heights)
        {
            m_Heights = heights;
            m_Pictures = new T[2 * heights];
        }

        internal T Get(bool average, int heightIndex) => m_Pictures[Slot(average, heightIndex)];

        internal T Replace(bool average, int heightIndex, T picture)
        {
            int slot = Slot(average, heightIndex);
            var previous = m_Pictures[slot];
            m_Pictures[slot] = picture;
            return previous;
        }

        internal void Clear()
        {
            for (int i = 0; i < m_Pictures.Length; i++)
            {
                m_Pictures[i]?.Dispose();
                m_Pictures[i] = null;
            }
        }

        private int Slot(bool average, int heightIndex) => (average ? m_Heights : 0) + heightIndex;
    }

    internal readonly struct WindMapPictureStamp<TInputs, TCamera>
    {
        // A saved Now picture bridges the quarter second until its refresh, which starts at once.
        internal const double LiveSeconds = 60d;
        internal readonly TInputs Inputs;
        internal readonly (int2 Cell, float Spacing) View;
        internal readonly TCamera Camera;
        internal readonly double CapturedAt;

        internal WindMapPictureStamp(TInputs inputs, (int2 Cell, float Spacing) view, TCamera camera, double capturedAt)
        {
            Inputs = inputs;
            View = view;
            Camera = camera;
            CapturedAt = capturedAt;
        }

        internal bool Matches(TInputs inputs, (int2 Cell, float Spacing) view, TCamera camera, bool cameraMatters) =>
            EqualityComparer<TInputs>.Default.Equals(Inputs, inputs) && MatchesView(view, camera, cameraMatters);

        internal bool MatchesView((int2 Cell, float Spacing) view, TCamera camera, bool cameraMatters) =>
            View.Equals(view) && (!cameraMatters || EqualityComparer<TCamera>.Default.Equals(Camera, camera));

        internal static bool IsFresh(double capturedAt, double now) => now >= capturedAt && now - capturedAt <= LiveSeconds;

        internal bool CanDraw(TInputs inputs, (int2 Cell, float Spacing) view, bool average, double now, int radius)
        {
            if (!average && !IsFresh(CapturedAt, now))
                return false;

            // Paths and patches are projected into world space. Keep the overlapping part until the new grid is ready.
            var delta = (float2)View.Cell * View.Spacing - (float2)view.Cell * view.Spacing;
            return EqualityComparer<TInputs>.Default.Equals(Inputs, inputs) && math.all(math.abs(delta) <= radius * View.Spacing);
        }
    }
}
