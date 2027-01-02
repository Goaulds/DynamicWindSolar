using System;

namespace DynamicWindSolar.Systems
{
    [Flags]
    internal enum WindMapCapture
    {
        None = 0,
        Wind = 1,
        Sites = 2,
        Terrain = 4,
        BackFrame = 8,
        Now = Wind | Sites | Terrain | BackFrame
    }

    internal static class WindMapCaptureExtensions
    {
        // Each acquired input belongs to this build, even if its producer starts writing again.
        internal static bool Accept(this ref WindMapCapture pending, WindMapCapture input, bool ready)
        {
            if (!ready || (pending & input) == 0)
                return false;
            pending &= ~input;
            return true;
        }
    }
}
