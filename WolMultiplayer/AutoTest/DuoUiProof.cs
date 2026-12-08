#if DEBUG
using System.IO;
using BepInEx;
using UnityEngine;
using WolMultiplayer.Devices;
using WolMultiplayer.Network;
using HarmonyLib;

namespace WolMultiplayer.AutoTest
{
    internal sealed class DuoUiProof : IAutoTestScenario
    {
        private readonly IScenarioHost _host;
        private float _start = -1;
        private bool _requested, _finished;
        private bool _opened, _hosting;
        private int _navigation;
        public string[] RequiredTags => new string[0];
        public string[] ResidueTags => new string[0];
        internal DuoUiProof(IScenarioHost host) { _host = host; }
        public void Tick(float now)
        {
            if (_finished) return;
            bool navigation = _host.ScenarioName == "duo-ui-navigation";
            bool session = _host.ScenarioName == "duo-ui-session";
            if (_host.ScenarioName == "duo-ui-online-controls")
            {
                if (!_hosting) { NetManager.StartHost(); _hosting = true; }
                AssignedInput.PanelOpen = true;
                if (_start < 0) _start = now;
                string controls = Path.Combine(Paths.GameRootPath, "duo-online-controls.png");
                if (!_requested && now - _start > 4) { Application.CaptureScreenshot(controls); _requested = true; }
                if (_requested && File.Exists(controls) && new FileInfo(controls).Length > 0)
                { _host.Pass("online-controls", "Automatic keyboard/mouse; optional gamepad; " + controls); _finished = true; _host.Finish(); }
                return;
            }
            bool online = _host.ScenarioName != "duo-ui-preview" && !navigation;
            AssignedInput.PanelOpen = !online;
            if (_start < 0) _start = now;
            if (navigation && _navigation < 3)
            {
                if (AssignedInput.DebugActionCount == 0) return;
                if (_navigation == 0)
                {
                    AssignedInput.DebugFocus(1); AssignedInput.DebugActivate();
                    if (AssignedInput.DebugPadClaim != 0) { _host.Fail("pad-detect", "Detect did not listen for this profile"); _finished = true; _host.Finish(); return; }
                    AssignedInput.DebugActivate();
                    if (AssignedInput.DebugPadClaim != -1) { _host.Fail("pad-detect", "Detection did not cancel"); _finished = true; _host.Finish(); return; }
                    _host.Pass("pad-detect", "Detect starts and cancels gamepad assignment for the selected local profile");
                    AssignedInput.DebugFocus(1); AssignedInput.DebugActivate(); _navigation = 1; return;
                }
                if (_navigation == 1)
                {
                    if (AssignedInput.DebugPicker != 0) { _host.Fail("menu-focus", "Gamepad selector did not open"); _finished = true; _host.Finish(); return; }
                    AssignedInput.DebugActivate(); _navigation = 2; return;
                }
                if (AssignedInput.DebugPicker != -1) { _host.Fail("menu-focus", "Gamepad choice did not close"); _finished = true; _host.Finish(); return; }
                AssignedInput.DebugFocus(-1); AssignedInput.DebugActivate();
                if (AssignedInput.PanelOpen) { _host.Fail("menu-focus", "Wrapped focus did not reach Done"); _finished = true; _host.Finish(); return; }
                _host.Pass("menu-focus", "Navigation opened a device picker, selected an option, wrapped focus and closed setup");
                _navigation = 3; AssignedInput.PanelOpen = true; _start = now;
            }
            var title = AccessTools.Field(typeof(TitleScreenPatch), "_ts").GetValue(null) as TitleScreen;
            if (online && title != null && !_opened)
            {
                title.currentState = TitleScreen.TitleScreenState.Menu;
                if (!session) AccessTools.Method(typeof(TitleScreenPatch), "OpenNetPanel").Invoke(null, new object[] { title });
                if (_host.ScenarioName == "duo-ui-join") AccessTools.Method(typeof(TitleScreenPatch), "BeginIpEdit").Invoke(null, null);
                _opened = true;
                _start = now;
            }
            if ((_host.ScenarioName == "duo-ui-host" || session) && _opened && !_hosting)
            { NetManager.StartHost(); _hosting = true; }
            if ((_host.ScenarioName == "duo-ui-host" || session) && SteamTransport.LobbyId.Length == 0) return;
            if (session) UI.SessionPanel.Expanded = true;
            if (online && !_opened) return;
            string path = Path.Combine(Paths.GameRootPath, "duo-setup.png");
            if (!_requested && now - _start > 4)
            { Application.CaptureScreenshot(path); _requested = true; }
            if (_requested && File.Exists(path) && new FileInfo(path).Length > 0)
            { _host.Pass("ui-capture", path); _finished = true; _host.Finish(); }
            else if (now - _start > 30)
            { _host.Fail("ui-capture", "Screenshot did not materialize"); _finished = true; _host.Finish(); }
        }
    }
}
#endif
