namespace WolMultiplayer.Network
{
    internal sealed class SnapshotGate
    {
        private readonly int _skip;
        private byte[]? _last;
        private float _sent;
        internal SnapshotGate(int skip = 0) { _skip = skip; }
        internal void Reset() { _last = null; _sent = 0; }
        internal bool Send(byte[] data, float now)
        {
            bool same = _last != null && _last.Length == data.Length;
            if (same) for (int i = _skip; i < data.Length; i++) if (_last![i] != data[i]) { same = false; break; }
            if (same && now - _sent < 1) return false;
            _last = data; _sent = now; return true;
        }
    }
}
