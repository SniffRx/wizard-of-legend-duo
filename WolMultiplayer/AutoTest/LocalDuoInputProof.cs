#if DEBUG
using System;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Devices;

namespace WolMultiplayer.AutoTest
{
    internal sealed class LocalDuoInputProof : IAutoTestScenario
    {
        private readonly IScenarioHost _host;
        private int _phase;
        private float _started, _at;
        private readonly Vector2[] _baseline = new Vector2[2];
        public string[] RequiredTags => new string[0];
        public string[] ResidueTags => new string[0];
        internal LocalDuoInputProof(IScenarioHost host) { _host = host; }
        private void Key(int player, int key, bool down) { AssignedInput.DebugKeyboard(player, "qa-keyboard-" + player, key, down); }
        public void Tick(float now)
        {
            if (_phase == 99) return;
            if (_started == 0) _started = now;
            if (now - _started > 100) { Fail("local-duo-timeout", "phase=" + _phase + " " + AssignedInput.DebugDescribe()); return; }
            try
            {
                AssignedInput.DebugHardware = true;
                AssignedInput.Focus(true);
                AssignedInput.DebugClosePanel();
                if (_phase == 0)
                {
                    var title = UnityEngine.Object.FindObjectOfType<TitleScreen>();
                    if (title == null || LoadingScreen.loading || GameDataManager.gameData == null) return;
                    GameController.coopOn = true;
                    title.StartGame(loadPvP: false);
                    _phase = 1; _at = now;
                    return;
                }
                if (_phase == 1)
                {
                    if (LoadingScreen.loading || now - _at < 2) return;
                    int active = 0;
                    foreach (var panel in UnityEngine.Object.FindObjectsOfType<PlayerCharacterSelectUI>()) if (panel.activated) active++;
                    if (active < 2) return;
                    Plugin.Log.LogInfo("[AUTOTEST] Both local join panels active in " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                    // Enter goes through the assigned-keyboard event queue and the real char-select prefix.
                    Key(0, 13, true); Key(1, 13, true); _phase = 2; _at = now; return;
                }
                if (_phase == 2)
                {
                    if (now - _at < 0.3f) return;
                    Key(0, 13, false); Key(1, 13, false);
                    var players = GameController.playerScripts;
                    if (players == null || players.Length < 2 || players[0] == null || players[1] == null) return;
                    _host.Pass("local-duo-spawn", "Two players joined via separate assigned keyboard Confirm events");
                    for (int i = 0; i < 2; i++) _baseline[i] = players[i].transform.position;
                    Key(0, 68, true); _phase = 3; _at = now; return;
                }
                if (_phase == 3 && now - _at >= 0.8f)
                {
                    var players = GameController.playerScripts;
                    float a = Vector2.Distance(_baseline[0], players[0].transform.position);
                    float b = Vector2.Distance(_baseline[1], players[1].transform.position);
                    if (a < 0.3f || b > 0.15f) { Fail("keyboard-isolation-p1", "P1=" + a + " P2=" + b); return; }
                    _host.Pass("keyboard-isolation-p1", "Only P1 moved: " + a + ", P2 drift=" + b);
                    Key(0, 68, false); Key(1, 68, true);
                    for (int i = 0; i < 2; i++) _baseline[i] = players[i].transform.position;
                    _phase = 4; _at = now; return;
                }
                if (_phase == 4 && now - _at >= 0.8f)
                {
                    var players = GameController.playerScripts;
                    float a = Vector2.Distance(_baseline[0], players[0].transform.position);
                    float b = Vector2.Distance(_baseline[1], players[1].transform.position);
                    if (b < 0.3f || a > 0.15f) { Fail("keyboard-isolation-p2", "P1=" + a + " P2=" + b); return; }
                    _host.Pass("keyboard-isolation-p2", "Same D key moved only P2: " + b + ", P1 drift=" + a);
                    Key(1, 68, false); _phase = 5; _at = now; return;
                }
                if (_phase == 5 && now - _at >= 0.3f)
                {
                    Key(0, 27, true); _phase = 6; _at = now; return;
                }
                if (_phase == 6 && now - _at >= 0.15f)
                {
                    if (!AssignedInput.Button(0, "Cancel").Held || !AssignedInput.Button(0, "Menu").Held || AssignedInput.Button(1, "Cancel").Held)
                    { Fail("local-escape", "Escape was not routed to the owning keyboard's cancellation and pause"); return; }
                    _host.Pass("local-escape", "Escape cancels/pauses only its assigned local player");
                    Key(0, 27, false); _phase = 7; _at = now; return;
                }
                if (_phase == 7 && now - _at >= 0.3f)
                {
                    AssignedInput.DebugHardware = false; AssignedInput.Focus(false);
                    if (AssignedInput.Move(0) != Vector2.zero || AssignedInput.Move(1) != Vector2.zero)
                    { Fail("focus-reset", "Movement remained held"); return; }
                    _host.Pass("focus-reset", "Loss of focus neutralized both players");
                    _phase = 99; _host.Finish();
                }
            }
            catch (Exception e) { Fail("local-duo-exception", e.ToString()); }
        }
        private void Fail(string name, string detail) { _phase = 99; _host.Fail(name, detail); _host.Finish(); }
    }
}
#endif
