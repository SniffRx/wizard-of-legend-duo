#if DEBUG
using System;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // Own physical-keyboard queue on each PC; no scripted input provider and no direct spawn.
    internal sealed class NetworkDuoInputProof : IAutoTestScenario
    {
        private readonly IScenarioHost _host;
        private int _phase;
        private bool _readySent;
        private float _start = -1, _at, _retry;
        private readonly Vector2[] _baseline = new Vector2[2];
        public string[] RequiredTags => new string[0];
        public string[] ResidueTags => new string[0];
        internal NetworkDuoInputProof(IScenarioHost host) { _host = host; }
        private void Key(int key, bool down) { AssignedInput.DebugKeyboard(0, _host.IsHostRole ? "host-keyboard" : "guest-keyboard", key, down); }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_start < 0) _start = now;
            if (now - _start > 110) { Fail("timeout", "phase=" + _phase); return; }
            try
            {
                AssignedInput.DebugHardware = true;
                AssignedInput.Focus(true); AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    if (UnityEngine.Object.FindObjectOfType<TitleScreen>() == null || LoadingScreen.loading) return;
                    GameDataManager.gameData.tutorialCleared = false;
                    Key(0, true);
                    if (_host.IsHostRole) NetManager.StartHost(); else NetManager.StartClient(Plugin.HostIP.Value);
                    _phase = 1; _retry = now + 3; return;
                }
                if (_phase == 1)
                {
                    if (NetManager.State == ConnectionState.Idle && !_host.IsHostRole && now > _retry)
                    { NetManager.StartClient(Plugin.HostIP.Value); _retry = now + 3; }
                    if (!NetManager.IsConnected) return;
                    if (_host.IsHostRole && !TitleScreenPatch.TryStartRun()) return;
                    _phase = 2; _at = -1; return;
                }
                if (_phase == 2)
                {
                    string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                    if (LoadingScreen.loading || scene == "TitleScreen" || scene == "InitialLoad") return;
                    if (_at < 0) _at = now;
                    var players = GameController.playerScripts;
                    if (!_host.IsHostRole)
                    {
                        // Deliberately confirm early: a guest must not claim either native join panel.
                        Key(13, now - _at < 1);
                        if (now - _at < 2) return;
                        if (players[0] != null || players[1] != null)
                        { Fail("guest-join-ownership", "Guest created a wizard before the host joined"); return; }
                        _host.Pass("guest-join-ownership", "Early guest Confirm did not create local wizards");
                        _phase = 3; _at = now; return;
                    }
                    if (now - _at < 4) return;
                    if (players[1] != null && players[0] == null)
                    { Fail("host-join-ownership", "Host remote slot appeared before host local slot"); return; }
                    Key(32, true); // Space is the key shown by the original join prompt.
                    _phase = 3; _at = now; return;
                }
                if (_phase == 3)
                {
                    var players = GameController.playerScripts;
                    if (_host.IsHostRole && now - _at > 5 && players[0] == null)
                    { Fail("host-space-join", "Assigned Space did not join the host's first slot"); return; }
                    if (players == null || players[0] == null || players[1] == null) return;
                    Key(32, false); Key(13, false);
                    if (players[0] == players[1] || players[0].playerID != 0 || players[1].playerID != 1
                        || players[0].inputDevice.playerID != 0 || players[1].inputDevice.playerID != 1)
                    { Fail("distinct-slots", "same=" + (players[0] == players[1]) + " playerIDs=" + players[0].playerID + "/" + players[1].playerID
                        + " deviceIDs=" + players[0].inputDevice.playerID + "/" + players[1].inputDevice.playerID); return; }
                    if (!_host.IsHostRole) foreach (var panel in UnityEngine.Object.FindObjectsOfType<PlayerCharacterSelectUI>())
                        if (panel.activated) { Fail("guest-panels", "Guest local join prompt is still active"); return; }
                    _host.Pass("distinct-slots", "Two separate wizard objects, slots 0/1 and matching device IDs");
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4)
                {
                    if (now - _at < 2) return;
                    if (_host.IsHostRole)
                    {
                        if (!PickupSyncPatch.ScenarioAckReceived) return;
                        PickupSyncPatch.ScenarioAckReceived = false;
                        NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    }
                    else if (!_readySent)
                    {
                        _readySent = true;
                        NetManager.SendMsg(MsgType.LootEvent, new byte[] { PickupSyncPatch.KindScenarioAck, 1 });
                        return;
                    }
                    else { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); }
                    Baseline(); Key(68, _host.IsHostRole); _phase = 5; _at = now; return;
                }
                if (_phase == 5)
                {
                    if (now - _at > 0.8f) Key(68, false);
                    if (now - _at < 1.5f) return;
                    if (!CheckMovement(0)) return;
                    if (_host.IsHostRole) NetManager.SendMsg(MsgType.DriveGo, new byte[0]);
                    _phase = 6; _at = now; return;
                }
                if (_phase == 6)
                {
                    if (!_host.IsHostRole) { if (!NetManager.PendingDriveGo) return; NetManager.ConsumeDriveGo(); }
                    Baseline(); Key(68, !_host.IsHostRole); _phase = 7; _at = now; return;
                }
                if (_phase == 7)
                {
                    if (now - _at > 0.8f) Key(68, false);
                    if (now - _at < 1.8f) return;
                    if (!CheckMovement(1)) return;
                    _phase = 8; _at = now; return;
                }
                if (_phase == 8)
                {
                    if (!_host.IsHostRole) Key(13, (int)((now - _at) * 4) % 2 == 0);
                    else if (NetManager.RemoteInputs[1].PressedButtons.Contains("Confirm"))
                    { GameController.LoadLevel("PlayerRoom"); _phase = 9; _at = now; }
                    if (!_host.IsHostRole && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "PlayerRoom")
                    { Key(13, false); _phase = 9; _at = now; }
                    return;
                }
                if (_phase == 9)
                {
                    if (LoadingScreen.loading || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name != "PlayerRoom") return;
                    var players = GameController.playerScripts;
                    if (_host.IsHostRole && players[0] == null) { Key(32, (int)((now - _at) * 4) % 2 == 0); return; }
                    Key(32, false);
                    if (players[0] == null || players[1] == null || now - _at < 2) return;
                    if (players[0] == players[1] || players[0].playerID != 0 || players[1].playerID != 1
                        || players[0].inputDevice.playerID != 0 || players[1].inputDevice.playerID != 1)
                    { Fail("hub-slots", "Slot ownership collapsed during Tutorial -> PlayerRoom"); return; }
                    _host.Pass("hub-slots", "Tutorial -> PlayerRoom retained two separate wizard and device slots");
                    if (Array.IndexOf(Environment.GetCommandLineArgs(), "-wol-ui-capture") >= 0)
                        Application.CaptureScreenshot(System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "separate-wizards.png"));
                    _phase = 99; _host.Finish();
                }
            }
            catch (Exception e) { Fail("exception", e.ToString()); }
        }
        private void Baseline() { for (int i = 0; i < 2; i++) _baseline[i] = GameController.playerScripts[i].transform.position; }
        private bool CheckMovement(int moved)
        {
            float a = Vector2.Distance(_baseline[moved], GameController.playerScripts[moved].transform.position);
            float b = Vector2.Distance(_baseline[1 - moved], GameController.playerScripts[1 - moved].transform.position);
            if (a < 0.3f || b > 0.15f) { Fail("owned-keyboard-slot-" + moved, "moved=" + a + " other=" + b); return false; }
            _host.Pass("owned-keyboard-slot-" + moved, "Only slot " + moved + " moved: " + a + "; other drift=" + b);
            return true;
        }
        private void Fail(string name, string detail) { _phase = 99; _host.Fail(name, detail); _host.Finish(); }
    }
}
#endif
