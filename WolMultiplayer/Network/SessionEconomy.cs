using System;
using System.IO;
using UnityEngine;

namespace WolMultiplayer.Network
{
    internal static class SessionEconomy
    {
        private static byte[]? _pending;
        private static float _nextSend;
        private static readonly SnapshotGate Outgoing = new SnapshotGate(4);
        private static uint _serial, _applied;
        internal static void Receive(byte[] data) { _pending = data; }
        internal static void Reset() { _pending = null; _nextSend = 0; _serial = _applied = 0; Outgoing.Reset(); }
        internal static void Tick()
        {
            if (!NetManager.IsConnected || LoadingScreen.loading || Player.goldWallet == null || Player.platWallet == null || Player.goldDebtWallet == null) return;
            if (NetManager.IsHost)
            {
                if (Time.unscaledTime < _nextSend) return;
                _nextSend = Time.unscaledTime + 0.1f;
                using (var stream = new MemoryStream()) using (var w = new BinaryWriter(stream))
                {
                    w.Write(++_serial);
                    PacketIO.Text(w, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                    w.Write(Player.goldWallet.balance); w.Write(Player.platWallet.balance); w.Write(Player.goldDebtWallet.balance);
                    w.Write(GameController.levelGold); w.Write(GameController.totalGold); w.Write(GameController.levelPlat); w.Write(GameController.totalPlat);
                    byte[] snapshot = stream.ToArray();
                    if (Outgoing.Send(snapshot, Time.unscaledTime))
                    {
                        NetManager.SendMsg(MsgType.WalletState, snapshot);
#if DEBUG
                        Plugin.Log.LogInfo("[EconomyTrace] host revision=" + _serial + " gold=" + Player.goldWallet.balance + " plat=" + Player.platWallet.balance);
#endif
                    }
                }
                return;
            }
            var data = _pending;
            if (data == null) return;
            _pending = null;
            try
            {
              using (var r = new BinaryReader(new MemoryStream(data)))
              {
                uint serial = r.ReadUInt32();
                string scene = PacketIO.Text(r);
                int gold = PacketIO.Number(r), platinum = PacketIO.Number(r), debt = PacketIO.Number(r);
                int levelGold = PacketIO.Number(r), totalGold = PacketIO.Number(r), levelPlat = PacketIO.Number(r), totalPlat = PacketIO.Number(r);
                PacketIO.End(r);
                if (scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name || serial <= _applied) return;
                _applied = serial;
#if DEBUG
                Plugin.Log.LogInfo("[EconomyTrace] guest revision=" + serial + " gold=" + Player.goldWallet.balance + "->" + gold + " plat=" + Player.platWallet.balance + "->" + platinum);
#endif
                Player.goldWallet.balance = Mathf.Min(gold, Player.goldWallet.maxBalance);
                Player.platWallet.balance = Mathf.Min(platinum, Player.platWallet.maxBalance);
                Player.goldDebtWallet.balance = Mathf.Min(debt, Player.goldDebtWallet.maxBalance);
                GameController.levelGold = levelGold; GameController.totalGold = totalGold;
                GameController.levelPlat = levelPlat; GameController.totalPlat = totalPlat;
              }
            }
            catch (Exception e) { _pending = null; Plugin.Log.LogWarning("[Economy] Invalid wallet snapshot dropped: " + e.Message); }
        }
        internal static void PlayerStartPrefix(Player __instance, out int[]? __state)
        {
            __state = null;
            if (NetManager.State == ConnectionState.Idle || GameController.playerScripts == null) return;
            foreach (var other in GameController.playerScripts)
                if (other != null && other != __instance && other.fsm != null && Player.goldWallet != null && Player.platWallet != null && Player.goldDebtWallet != null)
                { __state = new[] { Player.goldWallet.balance, Player.platWallet.balance, Player.goldDebtWallet.balance }; return; }
        }
        internal static void PlayerStartPostfix(int[]? __state)
        {
            if (__state == null) return;
            Player.goldWallet.balance = __state[0]; Player.platWallet.balance = __state[1]; Player.goldDebtWallet.balance = __state[2];
        }
    }
}
