using System;
namespace WolMultiplayer.Network
{
    internal sealed class ReconciliationSmoother
    {
        internal float PendingX, PendingY, ViewX, ViewY;
        internal void Reset() { PendingX = PendingY = ViewX = ViewY = 0; }
        internal void Add(float x, float y) { PendingX += x; PendingY += y; }
        internal void Step(float dt, bool defer, out float x, out float y)
        {
            dt = Math.Max(0, Math.Min(dt, 0.05f));
            x = y = 0;
            float length = (float)Math.Sqrt(PendingX * PendingX + PendingY * PendingY);
            if (!defer && length > 0.00001f)
            {
                float fraction = Math.Min(1, 4 * dt / length);
                x = PendingX * fraction; y = PendingY * fraction;
                PendingX -= x; PendingY -= y;
                ViewX -= x; ViewY -= y;
            }
            float decay = (float)Math.Exp(-12 * dt);
            ViewX *= decay; ViewY *= decay;
        }
    }
}
