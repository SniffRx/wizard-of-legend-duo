using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using WolMultiplayer.Network;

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
        static int         _netIndex;
        static List<NetMenuItem> _items = null!;
        static Text[]      _itemTexts = null!;
        static GameObject  _netPanel = null!;
        static TitleScreen _ts       = null!;
        static int         _enabledFontSize;
        static int         _disabledFontSize;

        // IP edit mode
        static bool   _editingIp;
        static string _ipBuffer = "";
        const  int    MaxIpLen = 40;

        static string HostIP => Plugin.HostIP?.Value ?? "127.0.0.1";
        static bool   Idle   => NetManager.State == ConnectionState.Idle;

        // ── Awake postfix: inject menu item + build sub-panel ────────────────

        [HarmonyPatch("Awake")]
        [HarmonyPostfix]
        static void AwakePostfix(TitleScreen __instance)
        {
            _ts             = __instance;
            _netPanelActive = false;
            _editingIp      = false;
            _enabledFontSize  = __instance.enabledFontSize;
            _disabledFontSize = __instance.disabledFontSize;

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
                    () => Idle ? "Host Game"
                        : NetManager.State == ConnectionState.Hosting
                            ? $"Hosting on port {NetManager.Port}…" : "",
                    () => { if (Idle) NetManager.StartHost(); },
                    () => Idle),

                new NetMenuItem(
                    () => NetManager.State == ConnectionState.Connecting ? $"Connecting to {HostIP}…"
                        : !Idle ? ""
                        : _editingIp ? $"Join: {_ipBuffer}_"   // prompt for IP after clicking
                        : "Join Game",
                    () => { if (Idle) BeginIpEdit(); },          // click Join → enter IP → connect
                    () => Idle),

                new NetMenuItem(
                    () => Idle ? "Back" : "Cancel",
                    () => { if (Idle) CloseNetPanel(_ts); else NetManager.Disconnect(); },
                    () => true),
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
            RectTransform panelRT = panel.GetComponent<RectTransform>();
            panelRT.anchorMin = Vector2.zero;
            panelRT.anchorMax = Vector2.one;
            panelRT.sizeDelta = Vector2.zero;
            panelRT.anchoredPosition = Vector2.zero;

            Transform styleRef = titleMenu.Find("SinglePlayer"); // style + first position
            Transform stepRef  = titleMenu.Find("TwoPlayers");   // second position → row step
            Vector3 basePos = styleRef.position;
            Vector3 step    = stepRef.position - styleRef.position;

            _itemTexts = new Text[_items.Count];
            for (int i = 0; i < _items.Count; i++)
            {
                GameObject go = UnityEngine.Object.Instantiate(styleRef.gameObject, panel.transform, worldPositionStays: true);
                go.name = "NetItem" + i;
                go.transform.position = basePos + step * i;

                EventTrigger existing = go.GetComponent<EventTrigger>();
                if (existing != null) UnityEngine.Object.DestroyImmediate(existing);

                Text t = go.GetComponent<Text>();
                t.text = "";
                t.raycastTarget = true;
                AddMouseEvents(go, i);
                _itemTexts[i] = t;
            }
            return panel;
        }

        static void AddMouseEvents(GameObject go, int itemIndex)
        {
            EventTrigger trigger = go.AddComponent<EventTrigger>();

            var hoverEntry = new EventTrigger.Entry { eventID = EventTriggerType.PointerEnter };
            hoverEntry.callback.AddListener((_) =>
            {
                if (_editingIp || !_items[itemIndex].Selectable() || _netIndex == itemIndex) return;
                _netIndex = itemIndex;
                SoundManager.PlayAudio("MenuMove");
                RefreshNetPanel();
            });
            trigger.triggers.Add(hoverEntry);

            var clickEntry = new EventTrigger.Entry { eventID = EventTriggerType.PointerClick };
            clickEntry.callback.AddListener((_) =>
            {
                if (_editingIp || !_items[itemIndex].Selectable()) return;
                _netIndex = itemIndex;
                Confirm();
            });
            trigger.triggers.Add(clickEntry);
        }

        // ── ConfirmMenuOption prefix: handle index 5 (Online) and 6 (Exit) ──

        [HarmonyPatch("AllowMultiplayer")]
        [HarmonyPostfix]
        static void AllowMultiplayerPostfix(ref bool __result)
        {
            if (!__result && NetManager.IsConnected) __result = true;
        }

        [HarmonyPatch("ConfirmMenuOption")]
        [HarmonyPrefix]
        static bool ConfirmMenuOptionPrefix(TitleScreen __instance)
        {
            if (__instance.currentState != TitleScreen.TitleScreenState.Menu) return true;
            int idx = __instance.currentMenuIndex;
            if (idx == 5) { SoundManager.PlayConfirmAudio(); OpenNetPanel(__instance); return false; }
            if (idx == 6) { SoundManager.PlayConfirmAudio(); GameController.Quit(); return false; }
            return true;
        }

        // ── HandleNavigation prefix: drive the panel while open ──────────────

        [HarmonyPatch("HandleNavigation")]
        [HarmonyPrefix]
        static bool HandleNavigationPrefix(TitleScreen __instance)
        {
            if (!_netPanelActive) return true;

            if (_editingIp) { HandleIpEditing(); RefreshNetPanel(); return false; }

            if (NetManager.State == ConnectionState.Connected)
            {
                CloseNetPanel(__instance, disconnect: false);
                GameUI.BroadcastNoticeMessage("Connected! Select Two Players to start.");
                return false;
            }

            RefreshNetPanel();

            if (InputController.GetAnyDeviceDirection(InputDirection.Down)) MoveSelection(+1);
            else if (InputController.GetAnyDeviceDirection(InputDirection.Up)) MoveSelection(-1);

            if (InputController.GetAnyDeviceButtonDown("Confirm") != null) Confirm();
            else if (InputController.GetAnyDeviceButtonDown("Cancel") != null)
            {
                if (Idle) CloseNetPanel(__instance);
                else      NetManager.Disconnect();
            }
            return false;
        }

        // ── IP edit mode ─────────────────────────────────────────────────────

        static void BeginIpEdit()
        {
            if (!Idle) return;
            _editingIp = true;
            _ipBuffer  = HostIP;
            SoundManager.PlayConfirmAudio();
        }

        static void HandleIpEditing()
        {
            foreach (char c in Input.inputString)
            {
                if (c == '\b') { if (_ipBuffer.Length > 0) _ipBuffer = _ipBuffer.Substring(0, _ipBuffer.Length - 1); }
                else if (c == '\n' || c == '\r') { CommitIp(); return; }
                else if (IsIpChar(c) && _ipBuffer.Length < MaxIpLen) _ipBuffer += c;
            }

            if (InputController.GetAnyDeviceButtonDown("Confirm") != null) CommitIp();
            else if (InputController.GetAnyDeviceButtonDown("Cancel") != null)
            {
                _editingIp = false; // discard
                SoundManager.PlayAudio("MenuMove");
            }
        }

        // IPv4 address characters only.
        static bool IsIpChar(char c) => (c >= '0' && c <= '9') || c == '.';

        static void CommitIp()
        {
            _editingIp = false;
            string v = _ipBuffer.Trim();
            if (v.Length == 0) return; // empty → treat as cancel, stay in menu
            if (Plugin.HostIP != null) Plugin.HostIP.Value = v; // persisted to config
            SoundManager.PlayConfirmAudio();
            NetManager.StartClient(v);          // connect to the entered host
            _netIndex = _items.Count - 1;       // focus Cancel while connecting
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
            if (!Idle) _netIndex = _items.Count - 1;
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

            for (int i = 0; i < _items.Count; i++)
            {
                _itemTexts[i].text = _items[i].Label();
                bool selected = i == _netIndex && _items[i].Selectable();
                _itemTexts[i].color = selected ? Globals.uiSelectedColor : Globals.uiNotSelectedColor;
                _itemTexts[i].fontSize = TextManager.GetAdjustedFontSize(
                    selected ? _enabledFontSize : _disabledFontSize);
            }
        }
    }
}
