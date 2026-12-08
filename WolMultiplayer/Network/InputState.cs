using System.Collections.Generic;
using UnityEngine;

namespace WolMultiplayer.Network
{
    /// <summary>
    /// Snapshot of one player's input for a single frame, sent over the network.
    /// </summary>
    public class InputState
    {
        // V2 WIRE FORMAT: [slot byte][move.xy][aim.xy][held][pressed][released].
        // Slot identifies WHICH player this input drives — required since one host
        // now relays inputs for up to 3 clients, and each client needs every OTHER
        // player's stream for its puppets.
        public byte Slot;
        public uint Sequence;
        public uint LastEdge;
        internal bool ReadyAfter(uint replayedEdge) => LastEdge <= replayedEdge;
        public Vector2 MoveVector;
        // Real aim (mouse-aware) — attacks fire toward this. Approximating aim
        // with MoveVector made stationary attacks fire in a garbage direction.
        public Vector2 AimVector;
        public HashSet<string> HeldButtons = new HashSet<string>();
        public HashSet<string> PressedButtons = new HashSet<string>();
        public HashSet<string> ReleasedButtons = new HashSet<string>();

        public byte[] Serialize() => SerializeWithSlot();

        public byte[] SerializeWithSlot()
        {
            using var ms = new System.IO.MemoryStream();
            using var w = new System.IO.BinaryWriter(ms);

            w.Write(Slot);
            w.Write(MoveVector.x);
            w.Write(MoveVector.y);
            w.Write(AimVector.x);
            w.Write(AimVector.y);

            WriteSet(w, HeldButtons);
            WriteSet(w, PressedButtons);
            WriteSet(w, ReleasedButtons);
            w.Write(Sequence);
            w.Write(LastEdge);

            return ms.ToArray();
        }

        public static InputState Deserialize(byte[] data)
        {
            using var ms = new System.IO.MemoryStream(data);
            using var r = new System.IO.BinaryReader(ms);

            var state = new InputState();
            state.Slot = r.ReadByte();
            state.MoveVector = new Vector2(r.ReadSingle(), r.ReadSingle());
            state.AimVector  = new Vector2(r.ReadSingle(), r.ReadSingle());
            state.HeldButtons = ReadSet(r);
            state.PressedButtons = ReadSet(r);
            state.ReleasedButtons = ReadSet(r);
            state.Sequence = r.ReadUInt32();
            state.LastEdge = r.ReadUInt32();
            if (state.LastEdge > state.Sequence) throw new System.IO.InvalidDataException("Invalid input edge dependency");
            if (ms.Position != ms.Length || !ValidVector(state.MoveVector) || !ValidVector(state.AimVector))
                throw new System.IO.InvalidDataException("Invalid input vector or trailing input bytes");
            return state;
        }
        private static bool ValidVector(Vector2 v) => !float.IsNaN(v.x) && !float.IsNaN(v.y)
            && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && v.sqrMagnitude <= 1.01f;

        private static void WriteSet(System.IO.BinaryWriter w, HashSet<string> set)
        {
            w.Write(set.Count);
            foreach (var s in set)
                w.Write(s);
        }

        private static HashSet<string> ReadSet(System.IO.BinaryReader r)
        {
            int count = r.ReadInt32();
            // Wire-safety cap: our own sets never exceed the GameplayActions list.
            // A hostile/corrupt count would otherwise loop unboundedly on garbage.
            if (count < 0 || count > 64)
                throw new System.IO.InvalidDataException($"InputState button-set count out of range: {count}");
            var set = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                string action = r.ReadString();
                if (!GameplayActions.Contains(action)) throw new System.IO.InvalidDataException("Unknown gameplay action");
                set.Add(action);
            }
            return set;
        }
    }
}
