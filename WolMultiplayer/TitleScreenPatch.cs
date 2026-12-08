using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using WolMultiplayer.Network;
using WolMultiplayer.UI;

namespace WolMultiplayer
{
    /// <summary>
    /// Injects an "Online Multiplayer" item into the TitleScreen menu and drives a
    /// native sub-panel. The panel is MODULAR: it renders a declarative list of
    /// <see cref="NetMenuItem"/>s (label / confirm-action / selectable), so adding
    /// future options is just appending to <c>_items</c>. Matches the game's menu
    /// style by cloning real menu Text objects and reusing its colors/fonts/sounds.
    /// </summary>
    [HarmonyPatch(typeof(TitleScreen))]
    internal static class TitleScreenPatch
    {
        // ── Modular menu item ────────────────────────────────────────────────
        internal sealed class NetMenuItem
        {
            public readonly Func<string> Label;      // text to display (state-dependent)
            public readonly Action OnConfirm;        // invoked on confirm/click
            public readonly Func<bool> Selectable;   // can be focused/confirmed right now
            public NetMenuItem(Func<string> label, Action onConfirm, Func<bool> selectable)
            {
                Label = label; OnConfirm = onConfirm; Selectable = selectable;
            }
        }

        static bool        _netPanelActive;
        private static bool _couldStart;
        internal static bool PanelActive => _netPanelActive;
        static int         _netIndex;
        static List<NetMenuItem> _items = null!;
        static GameObject  _netPanel = null!;
        static TitleScreen _ts       = null!;

        // IP edit mode
        static bool   _editingIp;
        static string _ipBuffer = "";
        const  int    MaxIpLen = 40;

        static string HostIP => Plugin.UsingSteam ? Plugin.SteamLobby?.Value ?? "" : Plugin.HostIP?.Value ?? "127.0.0.1";
        static bool   Idle   => NetManager.State == ConnectionState.Idle;
        private static bool CanStart => NetManager.IsHost && NetManager.IsConnected;
        private static string HostAction => Idle ? (Plugin.UsingSteam ? "Create lobby" : "Host game")
            : CanStart ? "Start run" : NetManager.IsHost ? "Waiting for a friend" : "Waiting for host";

        // ── Awake postfix: inject menu item + build sub-panel ────────────────

        [HarmonyPatch("Awake")]
        [HarmonyPostfix]
        static void AwakePostfix(TitleScreen __instance)
        {
            _ts             = __instance;
            _netPanelActive = false;
            _editingIp      = false;

            Transform titleMenu = __instance.transform.Find("TitleMenu");
            Transform creditsT  = titleMenu.Find("Credits");
            Transform exitT     = titleMenu.Find("Exit");

            float stepY = exitT.localPosition.y - creditsT.localPosition.y;

            // Clone Exit → "Online Multiplayer" and insert it before Exit.
            GameObject onlineGO = UnityEngine.Object.Instantiate(exitT.gameObject, titleMenu);
            onlineGO.name = "OnlineMultiplayer";
            onlineGO.GetComponent<Text>().text = "Online Multiplayer";
            onlineGO.transform.SetSiblingIndex(exitT.GetSiblingIndex());
            onlineGO.transform.localPosition = exitT.localPosition;

            exitT.localPosition += new Vector3(0f, stepY, 0f);
            FixExitEventTrigger(exitT.gameObject, __instance);

            var field   = AccessTools.Field(typeof(TitleScreen), "menuTextOpts");
            Text[] old  = (Text[])field.GetValue(__instance);
            Text[] next = new Text[7];
            for (int i = 0; i < 5; i++) next[i] = old[i];
            next[5] = onlineGO.GetComponent<Text>();
            next[6] = old[5];
            field.SetValue(__instance, next);

            BuildItems();
            _netPanel = BuildNetPanel(__instance.transform, titleMenu);
            _netPanel.SetActive(false);
        }

        // ── Declarative menu definition (append here to add options) ─────────

        static void BuildItems()
        {
            _items = new List<NetMenuItem>
            {
                new NetMenuItem(
                    () => Idle ? (Plugin.UsingSteam ? "Host via Steam Relay" : "Host Game")
                        : NetManager.State == ConnectionState.Hosting
                            ? (Plugin.UsingSteam ? "Steam lobby: " + SteamTransport.LobbyId : $"Hosting on port {NetManager.Port}…") : "",
                    () => { if (Idle) NetManager.StartHost(); else TryStartRun(); },
                    () => Idle || CanStart),

                new NetMenuItem(
                    () => NetManager.State == ConnectionState.Connecting ? $"Connecting to {HostIP}…"
                        : !Idle ? ""
                        : _editingIp ? "Connect" : "Join a friend",
                    () => { if (Idle) { if (_editingIp) CommitIp(); else BeginIpEdit(); } },
                    () => Idle),

                new NetMenuItem(() => "Device setup", () => Devices.AssignedInput.PanelOpen = true, () => true),
                new NetMenuItem(() => "Invite friend", () => NetManager.InviteSteamFriend(), () => NetManager.IsHost && SteamTransport.LobbyId.Length > 0),
                new NetMenuItem(() => "Copy lobby ID", () => GUIUtility.systemCopyBuffer = SteamTransport.LobbyId, () => SteamTransport.LobbyId.Length > 0),

                new NetMenuItem(
                    () => "Back",
                    () => CloseNetPanel(_ts, disconnect: false),
                    () => true),
                new NetMenuItem(() => "Leave lobby", () => NetManager.Disconnect(), () => !Idle),
            };
        }

        static void FixExitEventTrigger(GameObject exitGO, TitleScreen ts)
        {
            EventTrigger et = exitGO.GetComponent<EventTrigger>();
            if (et == null) return;
            et.triggers.Clear();

            var hoverEntry = new EventTrigger.Entry { eventID = EventTriggerType.PointerEnter };
            hoverEntry.callback.AddListener((_) => ts.SelectMenuIndex(6));
            et.triggers.Add(hoverEntry);

            var clickEntry = new EventTrigger.Entry { eventID = EventTriggerType.PointerClick };
            clickEntry.callback.AddListener((_) => { ts.currentMenuIndex = 6; ts.ConfirmMenuOption(); });
            et.triggers.Add(clickEntry);
        }

        // Build one Text row per item, cloning a real menu item for exact style and
        // laying them out vertically using the menu's own item spacing.
        static GameObject BuildNetPanel(Transform root, Transform titleMenu)
        {
            GameObject panel = new GameObject("NetPanel", typeof(RectTransform));
            panel.transform.SetParent(root, worldPositionStays: false);
            // The redesigned panel uses the shared IMGUI theme; no invisible native click targets remain.
            return panel;
        }

        internal static bool Draw()
        {
            if (!_netPanelActive || _ts == null) return false;
            DuoTheme.Begin("Play together", Plugin.UsingSteam ? "A shared run, connected through Steam Relay." : "Connect directly to your friend's game.", 600);
            float w = DuoTheme.Width, h = DuoTheme.Height, left = (w - 112) * 0.51f, rightX = left + 76;
            DuoTheme.Label(new Rect(w - 170, 33, 134, 30), "ESC  BACK", 14, DuoTheme.Muted);
            DuoTheme.Label(new Rect(36, 148, left, 30), "Start your session", 22);
            DrawAction(0, new Rect(36, 196, left, 56), HostAction, !_editingIp);
            string next = Idle ? "Create a lobby, then invite your friend." : CanStart ? "Both connected. Start the run here."
                : NetManager.IsHost ? "Share the lobby ID. Start when your friend joins." : "Your host starts the run. You will follow automatically.";
            DuoTheme.Label(new Rect(38, 258, left - 4, 46), next, 14, DuoTheme.Muted, true);
            if (_editingIp)
            {
                var input = new Rect(36, 306, left, 50);
                DuoTheme.Frame(input, DuoTheme.Panel, DuoTheme.Gold, 2);
                string text = _ipBuffer.Length == 0 ? (Plugin.UsingSteam ? "Paste lobby ID" : "Enter host IP") : _ipBuffer;
                if (_ipBuffer.Length > 0 && (int)(Time.realtimeSinceStartup * 2) % 2 == 0) text += "|";
                DuoTheme.Label(new Rect(input.x + 14, input.y, input.width - 28, input.height), text, 18, _ipBuffer.Length == 0 ? DuoTheme.Muted : DuoTheme.Ink);
                DrawAction(1, new Rect(36, 367, left * 0.53f, 48), "Connect", true);
                if (DuoTheme.Button(new Rect(48 + left * 0.53f, 367, left * 0.47f - 12, 48), "Paste ID")) PasteCode();
                DuoTheme.Label(new Rect(38, 423, left, 30), "Ctrl+V to paste. Enter to connect.", 14, DuoTheme.Muted);
            }
            else
            {
                if (Idle) DrawAction(1, new Rect(36, 320, left, 56), "Join a friend");
                DuoTheme.Label(new Rect(38, Idle ? 382 : 324, left - 4, 76), Idle
                    ? (Plugin.UsingSteam ? "Accept a Steam invite or enter a lobby ID." : "Enter the host's IP address.")
                    : "Device setup: choose only your keyboard and gamepad on this PC. Your friend sets up their own PC.", 14, DuoTheme.Muted, true);
            }
            DuoTheme.Fill(new Rect(rightX - 20, 148, 1, h - 262), DuoTheme.Line);
            bool connected = NetManager.IsConnected;
            bool failed = Idle && SteamTransport.Status.Length > 0 && SteamTransport.Status != "Steam session ended";
            string status = connected ? "Connected" : failed ? "Connection unavailable" : NetManager.State == ConnectionState.Hosting ? "Waiting for a friend"
                : NetManager.State == ConnectionState.Connecting ? "Connecting..." : "Not connected";
            Color tone = connected ? DuoTheme.Mint : failed ? DuoTheme.Error : Idle ? DuoTheme.Muted : DuoTheme.Gold;
            DuoTheme.Label(new Rect(rightX, 148, w - rightX - 36, 30), "Connection", 22);
            DuoTheme.Fill(new Rect(rightX, 216, 6, 6), tone);
            DuoTheme.Label(new Rect(rightX + 16, 192, w - rightX - 52, 48), status, 18, tone, true);
            if (SteamTransport.LobbyId.Length > 0)
            {
                DuoTheme.Label(new Rect(rightX, 258, w - rightX - 36, 24), "LOBBY ID", 14, DuoTheme.Muted);
                DuoTheme.Code(new Rect(rightX, 288, w - rightX - 36, 40), SteamTransport.LobbyId);
                float buttonW = (w - rightX - 48) / 2;
                DrawAction(3, new Rect(rightX, 350, buttonW, 46), "Invite");
                DrawAction(4, new Rect(rightX + buttonW + 12, 350, buttonW, 46), "Copy ID");
                if (SteamInvites.Message.Length > 0) DuoTheme.Label(new Rect(rightX, 406, w - rightX - 36, 70), SteamInvites.Message, 14, DuoTheme.Muted, true);
            }
            else
            {
                string detail = SteamTransport.Status.Length > 0 ? SteamTransport.Status
                    : "Both players need Steam and this mod. No port forwarding is required.";
                DuoTheme.Label(new Rect(rightX, 254, w - rightX - 36, 140), detail, 18, DuoTheme.Muted, true);
            }
            DuoTheme.Fill(new Rect(34, h - 104, w - 68, 1), DuoTheme.Line);
            DrawAction(2, new Rect(36, h - 74, 190, 44), "Device setup");
            if (!Idle) DrawAction(6, new Rect(244, h - 74, 160, 44), "Leave lobby");
            DrawAction(5, new Rect(w - 176, h - 74, 140, 44), "Back");
            DuoTheme.End();
            return true;
        }
        private static void DrawAction(int index, Rect rect, string label, bool primary = false)
        {
            if (!DuoTheme.Button(rect, label, _netIndex == index, _items[index].Selectable(), primary)) return;
            _netIndex = index; Confirm();
        }
        private static void PasteCode()
        {
            string pasted = GUIUtility.systemCopyBuffer.Trim();
            bool valid = pasted.Length > 0 && pasted.Length <= MaxIpLen;
            foreach (char c in pasted) if (!IsIpChar(c)) valid = false;
            if (valid) _ipBuffer = pasted;
        }

        // ── ConfirmMenuOption prefix: handle index 5 (Online) and 6 (Exit) ──

        [HarmonyPatch("AllowMultiplayer")]
        [HarmonyPostfix]
        static void AllowMultiplayerPostfix(ref bool __result)
        {
            if (!__result && (NetManager.IsConnected || Devices.AssignedInput.Enabled)) __result = true;
        }

        [HarmonyPatch("ConfirmMenuOption")]
        [HarmonyPrefix]
        static bool ConfirmMenuOptionPrefix(TitleScreen __instance)
        {
            if (Devices.AssignedInput.PanelOpen) return false;
            if (__instance.currentState != TitleScreen.TitleScreenState.Menu) return true;
            int idx = __instance.currentMenuIndex;
            if (NetManager.IsConnected && !NetManager.IsHost && idx <= 2)
            { OpenNetPanel(__instance); return false; }
            if (NetManager.IsConnected && NetManager.IsHost && idx <= 2)
            { TryStartRun(); return false; }
            if (idx == 5) { SoundManager.PlayConfirmAudio(); OpenNetPanel(__instance); return false; }
            if (idx == 6) { SoundManager.PlayConfirmAudio(); GameController.Quit(); return false; }
            return true;
        }

        // ── HandleNavigation prefix: drive the panel while open ──────────────

        [HarmonyPatch("HandleNavigation")]
        [HarmonyPrefix]
        static bool HandleNavigationPrefix(TitleScreen __instance)
        {
            if (Devices.AssignedInput.PanelOpen) return false;
            if (!_netPanelActive) return true;

            if (_editingIp) { HandleIpEditing(); RefreshNetPanel(); return false; }

            RefreshNetPanel();

            if (InputController.GetAnyDeviceDirection(InputDirection.Down)) MoveSelection(+1);
            else if (InputController.GetAnyDeviceDirection(InputDirection.Up)) MoveSelection(-1);

            if (InputController.GetAnyDeviceButtonDown("Confirm") != null) Confirm();
            else if (Input.GetKeyDown(KeyCode.Escape) || InputController.GetAnyDeviceButtonDown("Cancel") != null)
            {
                CloseNetPanel(__instance, disconnect: false);
            }
            return false;
        }

        // ── IP edit mode ─────────────────────────────────────────────────────

        static void BeginIpEdit()
        {
            if (!Idle) return;
            _netIndex = 1;
            _editingIp = true;
            _ipBuffer  = HostIP;
            SoundManager.PlayConfirmAudio();
        }

        static void HandleIpEditing()
        {
            if (Input.GetKeyDown(KeyCode.V) && (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)))
            {
                PasteCode();
            }
            foreach (char c in Input.inputString)
            {
                if (c == '\b') { if (_ipBuffer.Length > 0) _ipBuffer = _ipBuffer.Substring(0, _ipBuffer.Length - 1); }
                else if (c == '\n' || c == '\r') { CommitIp(); return; }
                else if (IsIpChar(c) && _ipBuffer.Length < MaxIpLen) _ipBuffer += c;
            }

            if (InputController.GetAnyDeviceButtonDown("Confirm") != null) CommitIp();
            else if (Input.GetKeyDown(KeyCode.Escape) || InputController.GetAnyDeviceButtonDown("Cancel") != null)
            {
                _editingIp = false; // discard
                SoundManager.PlayAudio("MenuMove");
            }
        }

        // IPv4 address characters only.
        static bool IsIpChar(char c) => (c >= '0' && c <= '9') || c == '.';

        static void CommitIp()
        {
            string v = _ipBuffer.Trim();
            if (v.Length == 0) { _editingIp = false; return; }
            ulong lobby;
            if (Plugin.UsingSteam && (!ulong.TryParse(v, out lobby) || lobby == 0))
            { SteamTransport.Status = "Enter a numeric Steam lobby ID"; return; }
            _editingIp = false;
            if (Plugin.UsingSteam) Plugin.SteamLobby.Value = v;
            else if (Plugin.HostIP != null) Plugin.HostIP.Value = v;
            SoundManager.PlayConfirmAudio();
            NetManager.StartClient(v);          // connect to the entered host
            _netIndex = 5;                     // Back preserves the connection while waiting.
        }

        // ── Navigation / confirm over the item list ──────────────────────────

        static void MoveSelection(int dir)
        {
            int n = _items.Count;
            for (int s = 1; s <= n; s++)
            {
                int idx = ((_netIndex + dir * s) % n + n) % n;
                if (_items[idx].Selectable()) { _netIndex = idx; SoundManager.PlayAudio("MenuMove"); return; }
            }
        }

        static void Confirm()
        {
            if (_netIndex < 0 || _netIndex >= _items.Count) return;
            var item = _items[_netIndex];
            if (!item.Selectable()) return;
            item.OnConfirm();
            // Snap focus to the always-available last item (Back/Cancel) after a
            // state-changing action (host/join) so the selection stays valid.
            if (!Idle) _netIndex = CanStart ? 0 : 5;
            RefreshNetPanel();
        }

        // ── Open / close / render ────────────────────────────────────────────

        static void OpenNetPanel(TitleScreen ts)
        {
            _netPanelActive = true;
            _editingIp = false;
            _netIndex = 0;

            var logoImage = (Image)AccessTools.Field(typeof(TitleScreen), "logoImage").GetValue(ts);
            var menuTexts = (Text[])AccessTools.Field(typeof(TitleScreen), "menuTextOpts").GetValue(ts);
            logoImage.CrossFadeAlpha(0f, 0.3f, ignoreTimeScale: false);
            foreach (Text t in menuTexts) t.CrossFadeAlpha(0f, 0.3f, ignoreTimeScale: false);
            SetMenuRaycastable(menuTexts, false);

            _netPanel.SetActive(true);
            RefreshNetPanel();
        }

        internal static void ShowConnectionPanel()
        {
            if (_ts == null || LoadingScreen.loading) return;
            _ts.currentState = TitleScreen.TitleScreenState.Menu;
            if (!_netPanelActive) OpenNetPanel(_ts);
        }

        internal static bool TryStartRun()
        {
            if (!CanStart || _ts == null || LoadingScreen.loading) return false;
            if (!SessionProgress.SendHostNow()) return false;
            if (Devices.AssignedInput.Enabled && Devices.AssignedInput.DeviceCount(Devices.AssignedInput.SystemSlot) == 0)
            { Devices.AssignedInput.PanelOpen = true; return false; }
            CloseNetPanel(_ts, disconnect: false);
            GameController.coopOn = true;
            _ts.StartGame(loadPvP: false);
            Plugin.Log.LogInfo("[Lobby] Host started cooperative run; guest follows scene relay");
            return true;
        }

        internal static void Tick()
        {
            if (_ts == null) { _netPanelActive = false; return; }
            if (_netPanelActive && CanStart && !_couldStart) _netIndex = 0;
            _couldStart = CanStart;
        }

        static void CloseNetPanel(TitleScreen ts, bool disconnect = true)
        {
            if (disconnect) NetManager.Disconnect();
            _netPanelActive = false;
            _editingIp = false;
            _netPanel.SetActive(false);

            var menuTexts = (Text[])AccessTools.Field(typeof(TitleScreen), "menuTextOpts").GetValue(ts);
            SetMenuRaycastable(menuTexts, true);
            ts.Show();
            ts.SelectMenuIndex(5, true);
        }

        static void SetMenuRaycastable(Text[] texts, bool on)
        {
            foreach (Text t in texts) t.raycastTarget = on;
        }

        static void RefreshNetPanel()
        {
            // Keep focus on a selectable item.
            if (_netIndex >= _items.Count || !_items[_netIndex].Selectable())
            {
                for (int i = 0; i < _items.Count; i++)
                    if (_items[i].Selectable()) { _netIndex = i; break; }
            }


        }
    }
}
