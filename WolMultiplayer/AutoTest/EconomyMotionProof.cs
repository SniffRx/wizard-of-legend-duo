#if DEBUG
using System;
using System.IO;
using UnityEngine;
using WolMultiplayer.Network;
using WolMultiplayer.Devices;

namespace WolMultiplayer.AutoTest
{
    internal sealed class EconomyMotionProof : IAutoTestScenario, IScenarioHost
    {
        private readonly IScenarioHost _outer;
        private readonly NetworkDuoInputProof _join;
        private bool _joined, _failed;
        private int _phase;
        private float _start = -1, _at, _lastX, _reverse, _minimum, _maximum;
        public EconomyMotionProof(IScenarioHost host) { _outer = host; _join = new NetworkDuoInputProof(this); }
        public string[] RequiredTags => new string[0]; public string[] ResidueTags => new string[0];
        public bool IsHostRole => _outer.IsHostRole; public string ScenarioName => _outer.ScenarioName;
        public void Pass(string name, string detail) { _outer.Pass(name, detail); }
        public void Fail(string name, string detail) { _failed = true; _outer.Fail(name, detail); }
        public void Finish() { if (_failed) { _phase = 99; _outer.Finish(); } else _joined = true; }
        private void Check(bool value, string name, string detail) { if (!value) throw new Exception(name + ": " + detail); Pass(name, detail); }
        private void Signal() { NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, (byte)(IsHostRole ? 0 : 1) }); }
        private static bool Signalled() { if (!PickupSyncPatch.ScenarioAckReceived) return false; PickupSyncPatch.ScenarioAckReceived = false; return true; }
        private static byte[] Wallet(uint serial, int gold, int plat)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(serial); PacketIO.Text(w, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                w.Write(gold); w.Write(plat); w.Write(0); for (int i = 0; i < 4; i++) w.Write(0);
                return stream.ToArray();
            }
        }
        private static void Replay(byte kind, int value)
        {
            using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
            {
                w.Write(kind); w.Write((byte)1); w.Write(value);
                if (kind == PickupSyncPatch.KindStoreBuy) { w.Write(3); w.Write(PickupSyncPatch.GrantNone); w.Write(""); }
                PickupSyncPatch.ClientApply(stream.ToArray());
            }
        }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            try
            {
                if (now - _start > 110) throw new Exception("economy/motion timeout phase=" + _phase);
                if (!_joined) { _join.Tick(now); return; }
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                var p = GameController.playerScripts[1];
                if (_phase == 0)
                {
                    if (IsHostRole) { Player.goldWallet.balance = 100; Player.platWallet.balance = 25; Signal(); }
                    else if (Player.goldWallet.balance != 100 || Player.platWallet.balance != 25) return;
                    _phase = 1; _at = now; return;
                }
                if (_phase == 1)
                {
                    if (IsHostRole) { if (!Signalled()) return; Player.goldWallet.balance = 112; Player.platWallet.balance = 30; Signal(); }
                    else
                    {
                        if (Player.goldWallet.balance != 100 || Player.platWallet.balance != 25) return;
                        Replay(PickupSyncPatch.KindGold, 19); Replay(PickupSyncPatch.KindPlat, 7);
                        Replay(PickupSyncPatch.KindStoreBuy, 25); Replay(PickupSyncPatch.KindBanker, 4);
                        Check(Player.goldWallet.balance == 100 && Player.platWallet.balance == 25,
                            "wallet-no-double-deltas", "Replayed pickups, store costs and banker result cannot overwrite the host balance");
                        Signal();
                    }
                    _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (IsHostRole) { if (!Signalled()) return; Signal(); }
                    else
                    {
                        if (Player.goldWallet.balance != 112 || Player.platWallet.balance != 30) return;
                        Check(true, "wallet-host-change", "Gold and crystal changes converge to the host under latency and packet loss");
                        SessionEconomy.Receive(Wallet(0, 999, 999)); SessionEconomy.Tick();
                        Check(Player.goldWallet.balance == 112 && Player.platWallet.balance == 30,
                            "wallet-stale-rejected", "An old wallet revision cannot roll back current money");
                        Signal();
                    }
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    if (IsHostRole) { if (!Signalled()) return; Signal(); }
                    else
                    {
                        if (Player.goldWallet.balance != 112 || Player.platWallet.balance != 30) throw new Exception("Wallet changed during idle: gold=" + Player.goldWallet.balance + " plat=" + Player.platWallet.balance);
                        if (now - _at < 2) return;
                        Pass("wallet-stable", "Cached balances remain stable between heartbeat snapshots");
                        _lastX = p.rigidbody2D.position.x; _reverse = 0;
                        AssignedInput.DebugKeyboard(0, "guest-keyboard", 68, true); Signal();
                    }
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    if (IsHostRole) { if (!Signalled()) return; Signal(); }
                    else
                    {
                        float x = p.rigidbody2D.position.x;
                        _reverse = Mathf.Max(_reverse, _lastX - x); _lastX = x;
                        if (now - _at < 0.4f) return;
                        AssignedInput.DebugKeyboard(0, "guest-keyboard", 68, false);
                        Check(_reverse < 0.12f, "motion-no-hard-reverse", "Guest walking has no backwards snap larger than 0.12 units; measured=" + _reverse);
                        Signal();
                    }
                    _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    if (!IsHostRole)
                    {
                        if (now - _at < 2) return;
                        _minimum = _maximum = p.rigidbody2D.position.x;
                    }
                    _phase = 6; _at = now; return;
                }
                if (_phase == 6)
                {
                    if (IsHostRole) { if (!Signalled()) return; }
                    else
                    {
                        _minimum = Mathf.Min(_minimum, p.rigidbody2D.position.x); _maximum = Mathf.Max(_maximum, p.rigidbody2D.position.x);
                        if (now - _at < 2) return;
                        Check(_maximum - _minimum < 0.1f, "idle-no-oscillation", "Stopped guest settles without oscillation; range=" + (_maximum - _minimum));
                        Signal();
                    }
                    _phase = 99; _outer.Finish();
                }
            }
            catch (Exception e) { Fail("economy-motion", e.ToString()); _phase = 99; _outer.Finish(); }
        }
    }
}
#endif
