using System;
using System.Collections.Generic;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer.UI
{
    internal static class SessionPanel
    {
        internal static bool Expanded;
        private static int _selected;
        private static int _scene;
        internal static bool Minimal => !Expanded && GameController.playerScripts != null
            && Array.Exists(GameController.playerScripts, p => p != null);
        private static readonly List<Action> Actions = new List<Action>();
        private static bool Available => NetManager.State != ConnectionState.Idle || SteamTransport.Status.Length > 0;
        internal static void Tick()
        {
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetHashCode();
            if (scene != _scene) { _scene = scene; Expanded = false; }
            if (Devices.AssignedInput.PanelOpen || TitleScreenPatch.PanelActive) { Expanded = false; return; }
            if (!Available) { Expanded = false; return; }
            if (UnityEngine.Input.GetKeyDown(KeyCode.F7)) Expanded = !Expanded;
            if (!Expanded || Devices.AssignedInput.PanelOpen || Actions.Count == 0) return;
            bool up = UnityEngine.Input.GetKeyDown(KeyCode.UpArrow), down = UnityEngine.Input.GetKeyDown(KeyCode.DownArrow) || UnityEngine.Input.GetKeyDown(KeyCode.Tab);
            bool confirm = UnityEngine.Input.GetKeyDown(KeyCode.Return), cancel = UnityEngine.Input.GetKeyDown(KeyCode.Escape);
            if (ReInput.isReady) foreach (var player in InputController.Players)
            {
                up |= player.GetButtonDown("MoveVertical"); down |= player.GetNegativeButtonDown("MoveVertical");
                confirm |= player.GetButtonDown("Confirm"); cancel |= player.GetButtonDown("Cancel");
            }
            if (cancel) Expanded = false;
            else if (up) _selected = (_selected + Actions.Count - 1) % Actions.Count;
            else if (down) _selected = (_selected + 1) % Actions.Count;
            else if (confirm) Actions[Math.Min(_selected, Actions.Count - 1)]();
        }
        internal static void Draw()
        {
            if (!Available) return;
            if (Expanded && Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.Tab
                || Event.current.keyCode == KeyCode.UpArrow || Event.current.keyCode == KeyCode.DownArrow)) Event.current.Use();
            float scale = Mathf.Clamp(Screen.height / 800f, 0.75f, 1.25f);
            Matrix4x4 old = GUI.matrix; GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            if (Minimal)
            {
                Actions.Clear();
                string latency = NetManager.IsConnected ? Math.Max(0, NetManager.LastRttMs) + " ms" : "Offline";
                float side = NetManager.OwnSlot == 0 ? 24 : Screen.width / scale - 86;
                DuoTheme.Label(new Rect(side, 108, 76, 20), latency, 12, DuoTheme.Muted);
                GUI.matrix = old; return;
            }
            float x = Screen.width / scale - 356, y = 104;
            bool connected = NetManager.IsConnected;
            string status = connected ? "Connected" : NetManager.State == ConnectionState.Hosting ? "Waiting" : NetManager.State == ConnectionState.Connecting ? "Connecting" : "Offline";
            Color tone = connected ? DuoTheme.Mint : NetManager.State == ConnectionState.Idle ? DuoTheme.Muted : DuoTheme.Gold;
            DuoTheme.Frame(new Rect(x, y, 332, Expanded ? 218 : 88), DuoTheme.Ground, DuoTheme.Line);
            DuoTheme.Label(new Rect(x + 16, y + 9, 155, 28), Plugin.UsingSteam ? "Steam Relay" : "Online co-op", 18);
            DuoTheme.Status(new Rect(x + 190, y + 9, 130, 28), status, tone);
            string detail = connected ? (NetManager.IsHost ? "Host" : "Client") + " / 2 players / " + Math.Max(0, NetManager.LastRttMs) + " ms"
                : NetManager.State == ConnectionState.Hosting ? "Your lobby is open." : NetManager.State == ConnectionState.Connecting ? "Establishing the connection..." : "The session has ended.";
            DuoTheme.Label(new Rect(x + 16, y + 40, 235, 27), detail, 14, DuoTheme.Muted);
            if (DuoTheme.Button(new Rect(x + 262, y + 44, 54, 28), "F7")) Expanded = !Expanded;
            Actions.Clear();
            if (Expanded)
            {
                DuoTheme.Fill(new Rect(x + 16, y + 86, 300, 1), DuoTheme.Line);
                string code = SteamTransport.LobbyId;
                DuoTheme.Label(new Rect(x + 16, y + 96, 300, code.Length > 0 ? 28 : 70), code.Length > 0 ? "Lobby " + code : SteamTransport.Status, 14, DuoTheme.Muted, true);
                float bx = x + 16;
                if (NetManager.IsHost && code.Length > 0) { ActionButton(new Rect(bx, y + 134, 144, 36), "Invite", () => NetManager.InviteSteamFriend(), true); bx += 156; }
                if (code.Length > 0) ActionButton(new Rect(bx, y + 134, NetManager.IsHost ? 144 : 300, 36), "Copy ID", () => GUIUtility.systemCopyBuffer = code);
                ActionButton(new Rect(x + 16, y + 178, 300, 28), NetManager.State == ConnectionState.Idle ? "Dismiss" : "Leave session", () =>
                {
                    Expanded = false;
                    if (NetManager.State == ConnectionState.Idle) { SteamTransport.Status = ""; return; }
                    NetManager.OrderlyExit(); NetManager.Disconnect(); GameController.LoadLevel("TitleScreen");
                });
            }
            GUI.matrix = old;
        }
        private static void ActionButton(Rect rect, string label, Action action, bool primary = false)
        {
            int index = Actions.Count; Actions.Add(action);
            if (DuoTheme.Button(rect, label, _selected == index, true, primary)) { _selected = index; action(); }
        }
    }
}
