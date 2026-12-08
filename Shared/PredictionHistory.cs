namespace WolMultiplayer.Network
{
    // Compare the server with the acknowledged past, never with the player's future.
    internal sealed class PredictionHistory
    {
        private struct Sample { internal uint Sequence; internal float X, Y; }
        private readonly Sample[] _samples = new Sample[256];
        private uint _lastAck;
        internal void Reset() { System.Array.Clear(_samples, 0, _samples.Length); _lastAck = 0; }
        internal void Record(uint sequence, float x, float y)
        { _samples[sequence % (uint)_samples.Length] = new Sample { Sequence = sequence, X = x, Y = y }; }
        internal bool Reconcile(uint ack, float x, float y, out float dx, out float dy, float deadZone = 0)
        {
            dx = dy = 0;
            if (ack == 0 || ack <= _lastAck) return false;
            _lastAck = ack;
            var sample = _samples[ack % (uint)_samples.Length];
            if (sample.Sequence != ack) return false;
            dx = x - sample.X; dy = y - sample.Y;
            if (dx * dx + dy * dy <= deadZone * deadZone) { dx = dy = 0; return true; }
            // Shift later baselines too, so another ack cannot apply the same error twice.
            for (int i = 0; i < _samples.Length; i++)
                if (_samples[i].Sequence >= ack) { _samples[i].X += dx; _samples[i].Y += dy; }
            return true;
        }
    }
}
