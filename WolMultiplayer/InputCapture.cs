using System.Reflection;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;
#if DEBUG
using WolMultiplayer.AutoTest;
#endif

namespace WolMultiplayer
{
    /// <summary>
    /// Captures the LOCAL player's input each frame and relays it to the peer.
    /// Host captures P1, client captures P2 — by the SAME explicit per-frame poll.
    /// No longer a Harmony patch class: capture is an explicit poll from LateUpdate,
    /// not postfixes on the game's queries (the postfix path dropped edges the FSM
    /// didn't poll — P1-only rapid-attack drops, found 2026-08-03).
    /// </summary>
    internal static class InputCapture
    {
        // Accumulated within a frame, flushed in Plugin.LateUpdate.
        private static readonly InputState frameState = new InputState();
        private static float _nextSend;
        private static uint _sequence, _lastEdge;
        internal static void ResetNetwork() { _nextSend = 0; _sequence = _lastEdge = 0; }

        // ── SCRIPTED INPUT (AutoTest only) ────────────────────────────────────
        // When a test scenario sets this provider, capture reads FROM IT instead
        // of hardware. The returned state still flows through FlushAndSend ->
        // SendInput -> remote injection -> simulation -> authoritative correction:
        // the IDENTICAL pipeline human input travels. This is what makes gameplay-
        // tier scenarios "real players": same bytes, same paths, no shortcuts.
        // Compiled out of Release entirely (#if DEBUG) — never set outside
        // DEBUG AutoTest code.
#if DEBUG
        internal static System.Func<InputState>? ScriptedInputProvider;

        // Latest provider output; consumed by BOTH legs each frame — the relay
        // (FlushAndSend -> SendInput) and the local simulation (InputInjector's
        // scripted-owning branches read the same cache via the helpers below),
        // so a wizard never diverges between what THIS instance simulates and
        // what the peer is told (repair R1: capture-only wiring provably moved
        // nothing — FlushAndSend is send-only and slot 0 bypasses every prefix).
        private static InputState _scripted = new InputState();
        private static bool _scriptedActive;
        private static bool _scriptedFaulted;

        // AutoTestRunner subscribes at construction; a provider throw must FAIL
        // "scripted-input" and quit cleanly, never wedge the process.
        internal static System.Action<string>? ScriptedFaultListener;

        // Called once per frame from FlushAndSend (before any early return, so
        // menus/pre-spawn frames still poll). A null provider deactivates.
        private static void PollScriptedProvider()
        {
            if (ScriptedInputProvider == null)
            {
                _scriptedActive = false;
                return;
            }
            if (_scriptedFaulted) { _scriptedActive = false; return; }
            try
            {
                InputState? s = ScriptedInputProvider();
                if (s == null) throw new System.InvalidOperationException("provider returned null state");
                _scripted = s;
                _scriptedActive = true;
                CoverageProbe.Hit("F1.capture.provider-poll");
            }
            catch (System.Exception e)
            {
                _scriptedActive = false;
                CoverageProbe.Hit("F1.capture.provider-fault");
                if (!_scriptedFaulted)
                {
                    _scriptedFaulted = true;
                    Plugin.Log.LogError($"[AUTOTEST] scripted input provider threw: {e}");
                    ScriptedFaultListener?.Invoke($"provider threw: {e.Message}");
                }
            }
        }

        // True when this instance's OWN device(s) must answer from the script:
        // host slot 0 or (client) the slot granted by the Welcome handshake.
        internal static bool ScriptedActive => _scriptedActive;

        internal static bool ScriptedOwns(int slot) =>
            _scriptedActive &&
            (NetManager.IsHost ? slot == 0 : slot == NetManager.OwnSlot && NetManager.OwnSlot >= 0);

        internal static bool ScriptedButtonDown(string action) => _scripted.PressedButtons.Contains(action);
        internal static bool ScriptedButtonUp(string action) => _scripted.ReleasedButtons.Contains(action);
        internal static bool ScriptedHeld(string action) => _scripted.HeldButtons.Contains(action);
        internal static Vector2 ScriptedMoveVector => _scripted.MoveVector;
        internal static Vector2 ScriptedAimVector => _scripted.AimVector;

        // Test/diagnostic seam for scenarios (CoopMoveSmoke sets it via runner).
        internal static void SetScriptedProvider(System.Func<InputState>? provider)
        {
            ScriptedInputProvider = provider;
            if (provider == null) _scriptedActive = false;
        }
#endif

        private static readonly FieldInfo InputDeviceField =
            AccessTools.Field(typeof(Player), "inputDevice");

        // Gameplay actions relayed to the host (they drive the authoritative sim).
        // assignedSkills is a 6-slot array → actions Skill0..Skill5 (basic, dash,
        // arcana, signature all live here). Everything else (Menu, Cancel, EquipMenu)
        // is UI: answered locally, never relayed.
        internal static readonly string[] GameplayActions = Network.GameplayActions.Names;

        internal static bool IsGameplayAction(string name)
        {
            return Network.GameplayActions.Contains(name);
        }

        // ── Any-device reads over all three Rewired players (Player0/Player1/Sys) ──
        // Same pattern as InputController.GetAnyDeviceButton. This is the LOCAL
        // player's real input on both sides: on the host P1's controller is on
        // Player0; on the client the human's input is on SysPlayer. The remote
        // player (P2 on host) is injected into a ChaosInputDevice, NOT a Rewired
        // player, so it is never seen here. Works regardless of claim state and,
        // crucially, regardless of whether the game's FSM polled the button this
        // frame — which is why this replaced the postfix capture (the postfix only
        // fired when the game queried, dropping edges mid-combo; P1-only drops,
        // found 2026-08-03).
        internal static bool AnyPlayerButtonDown(string action)
        {
#if DEBUG
            // Scripted-active instances read the script cache instead of
            // hardware — deterministic runs with no stray-key interference.
            if (_scriptedActive)
            {
                CoverageProbe.Hit("F1.capture.any-down-scripted");
                return ScriptedButtonDown(action);
            }
#endif
            if (WolMultiplayer.Devices.AssignedInput.Handles(LocalSlot)) return WolMultiplayer.Devices.AssignedInput.Button(LocalSlot, action).Down;
            if (!Rewired.ReInput.isReady) return false;
            foreach (var rp in InputController.Players)
                if (rp != null && rp.GetButtonDown(action)) return true;
            return false;
        }

        internal static bool AnyPlayerButtonUp(string action)
        {
#if DEBUG
            if (_scriptedActive)
            {
                CoverageProbe.Hit("F1.capture.any-up-scripted");
                return ScriptedButtonUp(action);
            }
#endif
            if (WolMultiplayer.Devices.AssignedInput.Handles(LocalSlot)) return WolMultiplayer.Devices.AssignedInput.Button(LocalSlot, action).Up;
            if (!Rewired.ReInput.isReady) return false;
            foreach (var rp in InputController.Players)
                if (rp != null && rp.GetButtonUp(action)) return true;
            return false;
        }

        internal static bool AnyPlayerButton(string action)
        {
#if DEBUG
            if (_scriptedActive)
            {
                CoverageProbe.Hit("F1.capture.any-held-scripted");
                return ScriptedHeld(action);
            }
#endif
            if (WolMultiplayer.Devices.AssignedInput.Handles(LocalSlot)) return WolMultiplayer.Devices.AssignedInput.Button(LocalSlot, action).Held;
            if (!Rewired.ReInput.isReady) return false;
            foreach (var rp in InputController.Players)
                if (rp != null && rp.GetButton(action)) return true;
            return false;
        }

        internal static Vector2 AnyPlayerMoveVector()
        {
#if DEBUG
            if (_scriptedActive)
            {
                CoverageProbe.Hit("F1.capture.any-move-scripted");
                return ScriptedMoveVector;
            }
#endif
            if (WolMultiplayer.Devices.AssignedInput.Handles(LocalSlot)) return WolMultiplayer.Devices.AssignedInput.Move(LocalSlot);
            if (!Rewired.ReInput.isReady) return Vector2.zero;
            Vector2 move = Vector2.zero;
            foreach (var rp in InputController.Players)
            {
                if (rp == null) continue;
                var v = rp.GetAxis2D("MoveHorizontal", "MoveVertical");
                if (v.sqrMagnitude > move.sqrMagnitude) move = v;
            }
            return move.normalized;
        }

        // Poll the local player's input once per frame into frameState. Unconditional
        // (not gated on the game querying), so every edge is captured — the fix for
        // rapid-attack drops.
        private static void CaptureLocalPlayerInput()
        {
            if (!Rewired.ReInput.isReady) return;

            foreach (var action in GameplayActions)
            {
                if (AnyPlayerButtonDown(action)) frameState.PressedButtons.Add(action);
                if (AnyPlayerButtonUp(action))   frameState.ReleasedButtons.Add(action);
                if (AnyPlayerButton(action))     frameState.HeldButtons.Add(action);
            }

            frameState.MoveVector = AnyPlayerMoveVector();

            // Real mouse-aware aim from the local player's own device. Host slot-0
            // device and the client's OWN device both run the original GetAimVector.
            int localId = LocalSlot;
            var scripts = GameController.playerScripts;
            var own = (scripts != null && localId >= 0 && localId < scripts.Length) ? scripts[localId] : null;
            var dev = own != null ? InputDeviceField?.GetValue(own) as ChaosInputDevice : null;
            frameState.AimVector = dev != null ? dev.GetAimVector() : frameState.MoveVector;
        }

        // Menus/dialogues put the local player in a Paused FSM state; while paused,
        // raw keys are menu navigation, not gameplay — relaying them made the remote
        // copy of the player walk out of the interaction region. Also the signal the
        // injector uses to answer world-actions (Interact) locally while in UI focus.
        internal static bool OwnPlayerInMenu()
        {
            if (Devices.AssignedInput.PanelOpen || UI.SessionPanel.Expanded) return true;
            // Pause menu open on THIS instance -> treat as in-menu (local-only pause;
            // navigation input must not drive the remote copy of the player).
            if (GameUI.pauseMenu != null && GameUI.pauseMenu.paused) return true;

            var players = GameController.playerScripts;
            int id = LocalSlot;
            if (players == null || id < 0 || id >= players.Length) return false;
            var p = players[id];
            return p != null && p.fsm != null
                && p.fsm.currentStateName != null
                && p.fsm.currentStateName.Contains("Paused");
        }

        // This instance's local human's network slot. OwnSlot is set once the join
        // handshake completes; before that fall back to the legacy duo assumption
        // (host=0, client=1) so title-screen flows keep working.
        internal static int LocalSlot =>
            NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : (NetManager.IsHost ? 0 : 1);

        // Called from Plugin.LateUpdate — always fires once per frame.
        public static void FlushAndSend()
        {
#if DEBUG
            PollScriptedProvider(); // first — before any early return, so menus poll too
#endif
            if (!NetManager.IsConnected) return;

            // Only relay while a local player exists (in-game). Capturing + doing a
            // synchronous send every frame on the title screen/menus added per-frame
            // main-thread cost -> title-screen cursor stutter (user report 2026-08-03).
            var scripts = GameController.playerScripts;
            int localId = LocalSlot;
            if (scripts == null || localId < 0 || localId >= scripts.Length || scripts[localId] == null)
                return;

            CaptureLocalPlayerInput();

            if (OwnPlayerInMenu())
            {
                // Keys pressed inside a menu are navigation — send neutral input.
                frameState.PressedButtons.Clear();
                frameState.ReleasedButtons.Clear();
                frameState.HeldButtons.Clear();
                frameState.MoveVector = Vector2.zero;
                frameState.AimVector = Vector2.zero;
            }
            else if (NetManager.IsHost)
            {
                // Slot 0 (the host human)'s world interactions and menu/dialogue/
                // self-revive run on the HOST; remote copies must not re-execute
                // them. Skills and movement ARE relayed so puppets fight in sync.
                frameState.PressedButtons.Remove("Interact");
                frameState.PressedButtons.Remove("Confirm");
                frameState.ReleasedButtons.Remove("Interact");
                frameState.ReleasedButtons.Remove("Confirm");
                frameState.HeldButtons.Remove("Interact");
                frameState.HeldButtons.Remove("Confirm");
            }

            // FIX (caught live by coop-move-smoke's RED run): frameState.Slot
            // was never stamped, so since protocol v2 EVERY relayed input
            // claimed slot 0 — the host wrote RemoteInputs[0], which its own
            // Original-classified slot-0 device never reads, making client->host
            // movement a dead letter (and colliding all clients in 4P).
            frameState.Slot = (byte)LocalSlot;
#if DEBUG
            CoverageProbe.Hit("F1.relay.slot-stamped");
#endif
            bool edge = frameState.PressedButtons.Count != 0 || frameState.ReleasedButtons.Count != 0;
            if (edge || Time.unscaledTime >= _nextSend)
            {
                _nextSend = Time.unscaledTime + 1f / 60f;
                frameState.Sequence = ++_sequence;
                if (edge) _lastEdge = frameState.Sequence;
                frameState.LastEdge = _lastEdge;
                PlayerStateSync.RecordPrediction(frameState.Sequence, scripts[localId]);
                NetManager.SendInput(frameState);
            }
            frameState.PressedButtons.Clear();
            frameState.ReleasedButtons.Clear();
            frameState.HeldButtons.Clear();
            frameState.MoveVector = Vector2.zero;
            frameState.AimVector = Vector2.zero;
        }
    }
}
