using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using Rewired;
using UnityEngine;
using WolMultiplayer.Network;
using WolMultiplayer.UI;

namespace WolMultiplayer.Devices
{
    internal static class AssignedInput
    {
        private sealed class Profile
        {
            internal ConfigEntry<string> Keyboard = null!, Gamepad = null!, Bindings = null!;
            internal Dictionary<string, int> Keys = null!;
            internal readonly Dictionary<string, ButtonValue> Buttons = new Dictionary<string, ButtonValue>();
            internal Vector2 Move, Aim = Vector2.right, PreviousMove;
            internal bool UsePad, PreviousPadActive, LastPad;
            internal string PadLabel = "Not connected";
        }
        private static readonly Profile[] Profiles = { new Profile(), new Profile() };
        private static readonly Dictionary<string, KeyboardKeys> Keyboards = new Dictionary<string, KeyboardKeys>();
        private static readonly string[] Actions = { "Skill0", "Skill1", "Skill2", "Skill3", "Skill4", "Skill5", "Interact", "Confirm", "Cancel", "Menu", "LeftTrigger", "Map", "MoveHorizontal", "MoveVertical" };
        private static RawKeyboards? _raw;
        private static ConfigEntry<bool> _enabled = null!;
        private static ConfigEntry<int> _onlineProfile = null!;
        private static int _frame = -1, _claimKeyboard = -1;
        private static bool _focused = true;
        internal static bool PanelOpen;
        private static string _error = "";
        private static readonly List<Action> SetupActions = new List<Action>();
        private static int _selection;
        private static int _padPicker = -1;
        private static int _claimPad = -1, _claimPadFrame;
        private static bool _drawingPicker;
        private static Vector2 _pickerScroll;
        internal static bool Enabled => _enabled != null && _enabled.Value;
        private static bool Online => NetManager.State != ConnectionState.Idle;
        internal static bool NativeOnline => Enabled && Online;
        private static int OnlineProfile => Math.Max(0, Math.Min(1, _onlineProfile.Value - 1));

        internal static void Initialize(ConfigFile config)
        {
            _enabled = config.Bind("DuoInput", "Enabled", true, "Assign each keyboard and gamepad to one player. F6 opens setup.");
            _onlineProfile = config.Bind("DuoInput", "OnlineProfile", 1, new ConfigDescription("Local device profile used when hosting or joining online.", new AcceptableValueRange<int>(1, 2)));
            for (int i = 0; i < Profiles.Length; i++)
            {
                var p = Profiles[i]; string section = "Player" + (i + 1);
                p.Keyboard = config.Bind(section, "Keyboard", "", "Physical keyboard path, assigned in F6 device setup.");
                p.Gamepad = config.Bind(section, "Gamepad", "auto:" + i, "Gamepad instance GUID, or auto:0 / auto:1 for device order.");
                p.Bindings = config.Bind(section, "Keys", DuoBindings.Defaults, "Action=Key bindings; physical keyboard letters, arrows, Space, Enter, Escape, Tab, Backspace.");
                try { p.Keys = DuoBindings.Parse(p.Bindings.Value); }
                catch (Exception e) { p.Keys = DuoBindings.Parse(DuoBindings.Defaults); _error = section + ": " + e.Message; }
            }
            if (!_enabled.Value) return;
            try { _raw = new RawKeyboards(); PanelOpen = Profiles[OnlineProfile].Keyboard.Value.Length == 0; }
            catch (Exception e) { PanelOpen = true; _error = e.Message; Plugin.Log.LogError("[Input] " + e.Message); }
        }

        private static Profile? ForSlot(int slot)
        {
            if (!Enabled || slot < 0 || slot > 1) return null;
            if (Online)
            {
                int own = NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : NetManager.IsHost ? 0 : 1;
                return slot == own ? Profiles[OnlineProfile] : null;
            }
            return Profiles[slot];
        }
        internal static bool Handles(int slot) { return ForSlot(slot) != null; }
        internal static int SystemSlot => Online ? (NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : NetManager.IsHost ? 0 : 1) : 0;

        internal static void Focus(bool focused)
        {
#if DEBUG
            if (DebugHardware && !focused) return;
#endif
            _focused = focused;
            if (!focused) ResetKeys();
        }
        private static void ResetKeys()
        {
            foreach (var keyboard in Keyboards.Values) keyboard.Clear();
            foreach (var p in Profiles) { p.Buttons.Clear(); p.Move = Vector2.zero; p.PreviousMove = Vector2.zero; }
            _frame = -1;
        }

        internal static void Tick()
        {
            if (UnityEngine.Input.GetKeyDown(KeyCode.F6)) { PanelOpen = !PanelOpen; _claimKeyboard = -1; _claimPad = -1; _padPicker = -1; ResetKeys(); }
            if (PanelOpen && _claimPad >= 0)
            {
                if (UnityEngine.Input.GetKeyDown(KeyCode.Escape)) { _claimPad = -1; return; }
                if (Time.frameCount > _claimPadFrame && ReInput.isReady) foreach (var pad in ReInput.controllers.Joysticks)
                {
                    if (!pad.GetAnyButtonDown()) continue;
                    int profile = _claimPad;
                    if (FindPad(Profiles[1 - profile].Gamepad.Value) == pad) Profiles[1 - profile].Gamepad.Value = "";
                    Profiles[profile].Gamepad.Value = BindingFor(pad);
                    _claimPad = -1; ResetKeys(); break;
                }
                return;
            }
            bool claiming = _claimKeyboard >= 0;
            EnsureFrame();
            if (!PanelOpen || claiming || SetupActions.Count == 0) return;
            bool down = UnityEngine.Input.GetKeyDown(KeyCode.DownArrow) || UnityEngine.Input.GetKeyDown(KeyCode.Tab);
            bool up = UnityEngine.Input.GetKeyDown(KeyCode.UpArrow);
            bool confirm = UnityEngine.Input.GetKeyDown(KeyCode.Return) || UnityEngine.Input.GetKeyDown(KeyCode.Space);
            bool cancel = UnityEngine.Input.GetKeyDown(KeyCode.Escape);
            if (ReInput.isReady) foreach (var rp in InputController.Players)
            {
                down |= rp.GetNegativeButtonDown("MoveVertical"); up |= rp.GetButtonDown("MoveVertical");
                confirm |= rp.GetButtonDown("Confirm"); cancel |= rp.GetButtonDown("Cancel");
            }
            if (down) MoveFocus(1);
            else if (up) MoveFocus(-1);
            if (cancel) { if (_padPicker >= 0) { _padPicker = -1; _selection = 0; } else PanelOpen = false; ResetKeys(); }
            else if (confirm) SetupActions[Math.Min(_selection, SetupActions.Count - 1)]();
        }
        private static void EnsureFrame()
        {
            if (_frame == Time.frameCount) return;
            _frame = Time.frameCount;
            if (_raw == null || !ReInput.isReady) return;
            foreach (var keyboard in Keyboards.Values) keyboard.Pressed.Clear();
            bool reset;
            var events = _raw.Drain(out reset);
            if (reset) ResetKeys();
            _frame = Time.frameCount;
            foreach (var e in events)
            {
                if (e.Key == 0)
                {
                    KeyboardKeys device;
                    if (!Keyboards.TryGetValue(e.Device, out device)) { device = new KeyboardKeys(); Keyboards.Add(e.Device, device); }
                    device.Clear(); device.Connected = e.Down; continue;
                }
                if (!_focused) continue;
                if (_claimKeyboard >= 0 && e.Down && e.Key != 0 && e.Key != 117)
                {
                    if (e.Key == 27) { _claimKeyboard = -1; continue; }
                    int other = 1 - _claimKeyboard;
                    if (Profiles[other].Keyboard.Value == e.Device) _error = "This keyboard is already assigned to player " + (other + 1);
                    else { Profiles[_claimKeyboard].Keyboard.Value = e.Device; _error = ""; }
                    _claimKeyboard = -1; ResetKeys(); _frame = Time.frameCount;
                    continue;
                }
                KeyboardKeys keys;
                if (!Keyboards.TryGetValue(e.Device, out keys)) { keys = new KeyboardKeys(); Keyboards.Add(e.Device, keys); }
                keys.Key(e.Key, e.Down);
            }
            if (_raw.Error != null) { PanelOpen = true; _error = _raw.Error; ResetKeys(); return; }
            var chosen = new HashSet<int>();
            for (int i = 0; i < Profiles.Length; i++)
            {
                var p = Profiles[i];
                if (Online && i != OnlineProfile) { p.Buttons.Clear(); p.Move = Vector2.zero; continue; }
                var rp = ReInput.players.GetPlayer(i);
                Joystick? pad = FindPad(p.Gamepad.Value);
                if (pad != null && !chosen.Add(pad.id)) pad = null;
                p.PadLabel = pad != null ? pad.name : "Not connected";
                // Vanilla claim/hotplug logic moves controllers. Reassert only this profile's selected pad.
                for (int n = rp.controllers.Joysticks.Count - 1; n >= 0; n--)
                {
                    var assigned = rp.controllers.Joysticks[n];
                    if (pad == null || assigned.id != pad.id) rp.controllers.RemoveController(ControllerType.Joystick, assigned.id);
                }
                if (pad != null && !rp.controllers.ContainsController(pad)) rp.controllers.AddController(pad, true);
                rp.controllers.hasKeyboard = false;
                rp.controllers.hasMouse = false;
                KeyboardKeys? keyboard = null;
                if (p.Keyboard.Value.Length > 0) Keyboards.TryGetValue(p.Keyboard.Value, out keyboard);
                bool neutral = !_focused || PanelOpen || SessionPanel.Expanded || !Enabled;
                foreach (string action in Actions)
                {
                    int key; p.Keys.TryGetValue(action == "LeftTrigger" ? "EquipMenu" : action, out key);
                    bool kh = !neutral && (Online ? NativeKey(keyboard, NativeBinding(action), false) : keyboard != null && key != 0 && keyboard.Held.Contains(key));
                    bool kp = !neutral && (Online ? NativeKey(keyboard, NativeBinding(action), true) : keyboard != null && key != 0 && keyboard.Pressed.Contains(key));
                    if (Online && action == "Confirm" && !neutral) { kh |= NativeKey(keyboard, KeyCode.Return, false); kp |= NativeKey(keyboard, KeyCode.Return, true); }
                    if (action == "Cancel" && !neutral)
                    {
                        kh |= Online ? NativeKey(keyboard, KeyCode.Escape, false) : keyboard != null && keyboard.Held.Contains(27);
                        kp |= Online ? NativeKey(keyboard, KeyCode.Escape, true) : keyboard != null && keyboard.Pressed.Contains(27);
                    }
                    bool ph = !neutral && pad != null && rp.GetButton(action);
                    bool pp = !neutral && pad != null && rp.GetButtonDown(action);
                    if (kp) p.LastPad = false;
                    else if (pp) p.LastPad = true;
                    ButtonValue previous; p.Buttons.TryGetValue(action, out previous);
                    p.Buttons[action] = ButtonValue.Merge(previous.Held, kh, ph, kp || pp);
                }
                Vector2 km = Vector2.zero;
                if (!neutral && Online)
                    km = new Vector2((NativeKey(keyboard, NativeBinding("MoveRight"), false) ? 1 : 0) - (NativeKey(keyboard, NativeBinding("MoveLeft"), false) ? 1 : 0),
                        (NativeKey(keyboard, NativeBinding("MoveUp"), false) ? 1 : 0) - (NativeKey(keyboard, NativeBinding("MoveDown"), false) ? 1 : 0)).normalized;
                else if (!neutral && keyboard != null)
                    km = new Vector2((keyboard.Held.Contains(p.Keys["Right"]) ? 1 : 0) - (keyboard.Held.Contains(p.Keys["Left"]) ? 1 : 0),
                        (keyboard.Held.Contains(p.Keys["Up"]) ? 1 : 0) - (keyboard.Held.Contains(p.Keys["Down"]) ? 1 : 0)).normalized;
                Vector2 pm = !neutral && pad != null ? rp.GetAxis2D("MoveHorizontal", "MoveVertical") : Vector2.zero;
                if (pm.sqrMagnitude < 0.04f) pm = Vector2.zero;
                bool padActive = pm != Vector2.zero;
                if (km != Vector2.zero && (keyboard != null && keyboard.Pressed.Count > 0)) { p.UsePad = false; p.LastPad = false; }
                else if (padActive && !p.PreviousPadActive) { p.UsePad = true; p.LastPad = true; }
                p.PreviousPadActive = padActive;
                p.Move = p.UsePad ? (pm != Vector2.zero ? pm.normalized : km) : (km != Vector2.zero ? km : pm.normalized);
                if (p.Move != Vector2.zero) p.Aim = p.Move;
                if (Online && !neutral && !p.LastPad && GameDataManager.gameSettings.inputSettings.useMouseAim && Camera.main != null)
                {
                    int own = SystemSlot;
                    var players = GameController.playerScripts;
                    var player = players != null && own >= 0 && own < players.Length ? players[own] : null;
                    if (player != null && player.attackOriginTrans != null)
                        p.Aim = ((Vector2)(Camera.main.ScreenToWorldPoint(UnityEngine.Input.mousePosition) - player.attackOriginTrans.position)).normalized;
                }
            }
        }

        private static KeyCode NativeBinding(string action)
        {
            var settings = GameDataManager.gameSettings?.inputSettings;
            KeyCode key;
            if (settings != null && settings.inputKeyDict.TryGetValue(action, out key)) return key;
            return action == "Confirm" ? KeyCode.Space : action == "Cancel" ? KeyCode.Backspace : action == "Menu" ? KeyCode.Escape : KeyCode.None;
        }
        private static bool NativeKey(KeyboardKeys? keyboard, KeyCode key, bool down)
        {
            if (key == KeyCode.None) return false;
            bool pressed = down ? UnityEngine.Input.GetKeyDown(key) : UnityEngine.Input.GetKey(key);
#if DEBUG
            if (DebugHardware) pressed = false; // Scripted physical devices must not also read desktop typing/clicks.
#endif
            int vk = (int)key;
            if (key >= KeyCode.A && key <= KeyCode.Z) vk -= 32;
            if (key >= KeyCode.Mouse0 || vk <= 0) return pressed;
            return pressed || (keyboard != null && (down ? keyboard.Pressed.Contains(vk) : keyboard.Held.Contains(vk)));
        }

        private static Joystick? FindPad(string binding)
        {
            int index;
            if (binding.StartsWith("auto:") && int.TryParse(binding.Substring(5), out index))
                return index >= 0 && index < ReInput.controllers.Joysticks.Count ? ReInput.controllers.Joysticks[index] : null;
            foreach (var pad in ReInput.controllers.Joysticks)
                if (BindingFor(pad) == binding) return pad;
            return null;
        }
        private static string BindingFor(Joystick pad) { return pad.deviceInstanceGuid != Guid.Empty ? pad.deviceInstanceGuid.ToString() : "session:" + pad.id; }

        internal static ButtonValue Button(int slot, string action)
        {
            // ChaosInputDevice exposes the keyboard's LeftTrigger as EquipMenu.
            if (action == "EquipMenu") action = "LeftTrigger";
            EnsureFrame(); var p = ForSlot(slot); ButtonValue value;
            return p != null && p.Buttons.TryGetValue(action, out value) ? value : new ButtonValue();
        }
        internal static Vector2 Move(int slot) { EnsureFrame(); return ForSlot(slot)?.Move ?? Vector2.zero; }
        internal static Vector2 Aim(int slot) { EnsureFrame(); return ForSlot(slot)?.Aim ?? Vector2.right; }
        internal static bool LastWasPad(int slot) { EnsureFrame(); return ForSlot(slot)?.LastPad ?? false; }
        internal static int DeviceCount(int slot)
        {
            EnsureFrame(); var p = ForSlot(slot); if (p == null) return 0;
            KeyboardKeys keys;
            return (NativeOnline || (Keyboards.TryGetValue(p.Keyboard.Value, out keys) && keys.Connected) ? 1 : 0) + (ReInput.isReady && FindPad(p.Gamepad.Value) != null ? 1 : 0);
        }
        internal static bool Direction(int slot, InputDirection direction)
        {
            EnsureFrame(); var p = ForSlot(slot); if (p == null) return false;
            Vector2 previous = p.PreviousMove, next = p.Move;
            // PreviousMove is advanced at EndFrame, so repeated queries see the same edge.
            switch (direction)
            {
                case InputDirection.Up: return next.y > 0.5f && previous.y <= 0.5f;
                case InputDirection.Down: return next.y < -0.5f && previous.y >= -0.5f;
                case InputDirection.Left: return next.x < -0.5f && previous.x >= -0.5f;
                default: return next.x > 0.5f && previous.x <= 0.5f;
            }
        }
        internal static void EndFrame() { foreach (var p in Profiles) p.PreviousMove = p.Move; }

        internal static void Draw()
        {
            if (!PanelOpen) return;
            SetupActions.Clear();
            if (Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.Space
                || Event.current.keyCode == KeyCode.Tab || Event.current.keyCode == KeyCode.UpArrow || Event.current.keyCode == KeyCode.DownArrow)) Event.current.Use();
            DuoTheme.Begin(Online ? "Your controls" : "Choose your controls", Online ? "Your devices on this PC. Your friend uses their own PC." : "Two players. A keyboard and a gamepad for each wizard.", 640);
            float w = DuoTheme.Width, h = DuoTheme.Height, column = Online ? Mathf.Min(600, w - 72) : (w - 112) / 2;
            DuoTheme.Label(new Rect(w - 160, 33, 124, 30), "F6  CLOSE", 14, DuoTheme.Muted);
            if (!Online) DuoTheme.Fill(new Rect(w / 2, 147, 1, h - 283), DuoTheme.Line);
            for (int i = 0; i < 2; i++)
            {
                int profile = i; var p = Profiles[i];
                if (Online && i != OnlineProfile) continue;
                float x = Online ? (w - column) / 2 : 36 + i * (column + 40);
                Color accent = i == 0 ? DuoTheme.Amber : DuoTheme.Mint;
                DuoTheme.Frame(new Rect(x, 148, 34, 34), DuoTheme.Raised, accent);
                DuoTheme.Label(new Rect(x + 11, 148, 20, 34), (i + 1).ToString(), 22, accent);
                DuoTheme.Label(new Rect(x + 48, 144, column - 48, 34), Online ? "You - this PC" : "Player " + (i + 1), 22);
                string role = Online ? (NetManager.IsHost ? "Host wizard" : "Guest wizard - controls are local") : "Local player";
                DuoTheme.Label(new Rect(x + 48, 178, column - 48, 24), role, 14, DuoTheme.Muted);
                KeyboardKeys keyboard;
                bool keyboardReady = Online || (Keyboards.TryGetValue(p.Keyboard.Value, out keyboard) && keyboard.Connected);
                string keyboardState = Online ? "Automatic - game bindings" : p.Keyboard.Value.Length == 0 ? "Not assigned" : keyboardReady ? "Keyboard connected" : "Keyboard disconnected";
                bool listening = _claimKeyboard == i;
                var keyboardRow = new Rect(x, 223, column, 90);
                DuoTheme.Frame(keyboardRow, DuoTheme.Panel, listening ? accent : DuoTheme.Line, listening ? 2 : 1);
                DuoTheme.Label(new Rect(x + 16, 233, column - 32, 22), Online ? "KEYBOARD + MOUSE" : "KEYBOARD", 14, DuoTheme.Muted);
                DuoTheme.Label(new Rect(x + 16, 258, column - (Online ? 32 : 128), 42), listening ? "Press any key..." : keyboardState, 18, listening ? accent : DuoTheme.Ink, true);
                if (!Online) SetupButton(new Rect(x + column - 108, 249, 92, 40), listening ? "Cancel" : "Assign", () =>
                {
                    _claimKeyboard = _claimKeyboard == profile ? -1 : profile;
                    _claimPad = -1;
                    _error = "";
                });
                DuoTheme.Frame(new Rect(x, 327, column, 104), DuoTheme.Panel, DuoTheme.Line);
                DuoTheme.Label(new Rect(x + 16, 337, column - 128, 22), "GAMEPAD", 14, DuoTheme.Muted);
                DuoTheme.Label(new Rect(x + 16, 362, column - 128, 58), p.PadLabel, 18, DuoTheme.Ink, true);
                SetupButton(new Rect(x + column - 108, 338, 92, 34), _claimPad == profile ? "Cancel" : "Detect", () =>
                { _claimKeyboard = -1; _claimPad = _claimPad == profile ? -1 : profile; _claimPadFrame = Time.frameCount; });
                SetupButton(new Rect(x + column - 108, 385, 92, 34), "List", () => { _claimPad = -1; _padPicker = profile; _selection = 0; _pickerScroll = Vector2.zero; });
                bool ready = keyboardReady || (ReInput.isReady && FindPad(p.Gamepad.Value) != null);
                DuoTheme.Status(new Rect(x, 444, column, 26), ready ? "Ready to join" : "Assign a device to join", ready ? accent : DuoTheme.Muted);
            }
            float foot = h - 130;
            DuoTheme.Fill(new Rect(34, foot, w - 68, 1), DuoTheme.Line);
            string note = _claimKeyboard >= 0 ? "Press a key on the keyboard you want to use. Escape cancels."
                : _claimPad >= 0 ? "Press a button on YOUR gamepad to assign it. Escape cancels."
                : _error.Length > 0 ? _error : Online ? "Keyboard + mouse ready. Gamepad: Detect, then press a button."
                : "Assign each keyboard by pressing a key. Detect each gamepad by pressing a button.";
            DuoTheme.Label(new Rect(36, foot + 12, w - 72, 44), note, 14, _error.Length > 0 ? DuoTheme.Error : DuoTheme.Muted, true);
            DuoTheme.Hint(new Rect(36, h - 62, 240, 34), "Up / Down", "Navigate");
            DuoTheme.Hint(new Rect(292, h - 62, 180, 34), "Enter", "Select");
            SetupButton(new Rect(w - 216, h - 70, 180, 46), "Done", CloseSetup, true);
            if (_padPicker >= 0) DrawPadPicker(column);
            DuoTheme.End();
        }
        private static void CloseSetup() { PanelOpen = false; _claimKeyboard = -1; _claimPad = -1; _padPicker = -1; ResetKeys(); }
        private static void MoveFocus(int delta)
        {
            if (SetupActions.Count > 0) _selection = (_selection + delta + SetupActions.Count) % SetupActions.Count;
        }
        private static void SetupButton(Rect rect, string label, Action action, bool primary = false)
        {
            bool enabled = _padPicker < 0 || _drawingPicker;
            int index = enabled ? SetupActions.Count : -1;
            if (enabled) SetupActions.Add(action);
            if (DuoTheme.Button(rect, label, _selection == index, enabled, primary)) { _selection = index; action(); }
        }
        private static void DrawPadPicker(float column)
        {
            int profile = _padPicker;
            int count = ReInput.isReady ? ReInput.controllers.Joysticks.Count : 0;
            float height = Mathf.Min(300, 96 + count * 44);
            var popup = new Rect(36 + profile * (column + 40), Mathf.Min(420, DuoTheme.Height - height - 90), column, height);
            DuoTheme.Fill(new Rect(0, 130, DuoTheme.Width, DuoTheme.Height - 130), new Color(0.06f, 0.035f, 0.09f, 0.65f));
            DuoTheme.Frame(popup, DuoTheme.Panel, DuoTheme.Gold, 2);
            DuoTheme.Label(new Rect(popup.x + 16, popup.y + 8, popup.width - 32, 30), "Choose a gamepad", 18);
            _drawingPicker = true;
            GUI.BeginGroup(new Rect(popup.x + 12, popup.y + 44, popup.width - 24, popup.height - 54));
            var viewport = new Rect(0, 0, popup.width - 24, popup.height - 54);
            _pickerScroll = GUI.BeginScrollView(viewport, _pickerScroll, new Rect(0, 0, viewport.width, (count + 1) * 44), GUIStyle.none, GUIStyle.none);
            SetupButton(new Rect(0, 0, viewport.width, 38), "No gamepad", () => { Profiles[profile].Gamepad.Value = ""; _padPicker = -1; _selection = 0; ResetKeys(); });
            if (ReInput.isReady) for (int n = 0; n < count; n++)
            {
                var pad = ReInput.controllers.Joysticks[n];
                SetupButton(new Rect(0, (n + 1) * 44, viewport.width, 38), pad.name + " (" + (n + 1) + ")", () =>
                {
                    string binding = BindingFor(pad);
                    if (FindPad(Profiles[1 - profile].Gamepad.Value) == pad) Profiles[1 - profile].Gamepad.Value = "";
                    Profiles[profile].Gamepad.Value = binding; _padPicker = -1; _selection = 0; ResetKeys();
                });
            }
            GUI.EndScrollView(); GUI.EndGroup(); _drawingPicker = false;
            if (Event.current.type == EventType.MouseDown && !popup.Contains(Event.current.mousePosition))
            { _padPicker = -1; _selection = 0; Event.current.Use(); }
        }
        internal static void Shutdown() { _raw?.Dispose(); _raw = null; }
#if DEBUG
        internal static bool DebugHardware;
        internal static void DebugKeyboard(int profile, string device, int key, bool down)
        {
            Profiles[profile].Keyboard.Value = device;
            _raw?.DebugEvent(new RawKeyboards.KeyEvent { Device = device, Key = key, Down = down });
        }
        internal static void DebugClosePanel() { PanelOpen = false; _claimKeyboard = -1; }
        internal static string DebugDescribe() { return "enabled=" + Enabled + " panel=" + PanelOpen + " raw=" + (_raw?.Error ?? "OK") + " p1=" + Button(0,"Confirm").Down + " p2=" + Button(1,"Confirm").Down; }
        internal static int DebugActionCount => SetupActions.Count;
        internal static int DebugPicker => _padPicker;
        internal static int DebugPadClaim => _claimPad;
        internal static void DebugFocus(int delta) { MoveFocus(delta); }
        internal static void DebugActivate() { SetupActions[Math.Min(_selection, SetupActions.Count - 1)](); }
#endif
    }
}
