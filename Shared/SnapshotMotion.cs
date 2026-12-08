using System;
namespace WolMultiplayer.Network
{
    internal static class SnapshotMotion
    {
        // Packet arrival spacing is not simulation time, especially when a burst
        // is drained in one frame. Never project farther than one world unit.
        internal static void Extrapolate(float ax, float ay, float at, float bx, float by, float bt, float ahead, out float x, out float y)
        {
            x = bx; y = by;
            float elapsed = bt - at;
            if (elapsed <= 0.0001f) return;
            float ratio = Math.Max(0, Math.Min(ahead, 0.15f)) / elapsed;
            float dx = (bx - ax) * ratio, dy = (by - ay) * ratio;
            float distance = (float)Math.Sqrt(dx * dx + dy * dy);
            if (distance > 1) { dx /= distance; dy /= distance; }
            x += dx; y += dy;
        }
    }
}
