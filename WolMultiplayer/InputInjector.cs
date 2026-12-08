using HarmonyLib;
using UnityEngine;
#if DEBUG
using WolMultiplayer.AutoTest;
#endif
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    [HarmonyPatch(typeof(ChaosInputDevice))]
    internal static class InputInjector
    {
        private static readonly System.Collections.Generic.HashSet<int> loggedIds = new();

        // Client mode: INPUT-DRIVEN local simulation with authoritative correction.
        // The client's OWN slot's player simulates fully from live local input;
        // every OTHER slot's device is driven by that slot's relayed input stream.
        // Animations, dashes, skill casts and their VFX emerge from the game's own
        // code; the host's 60Hz PlayerState stream corrects position/HP/death on top.
        //   - Interact is the only WORLD action (host-exclusive): relayed to the host
        //     to execute exactly once, and answered locally on the client only when
        //     its OWN player owns the interaction context (NPC flow or UI focus).
        //   - Confirm is a PER-PLAYER action (verified: only menu-select,
        //     dialogue-advance and self-revive read it), answered locally for the
        //     own slot like any other per-player action.
        private static bool IsClientPuppet() =>
            NetManager.IsConnected && !NetManager.IsHost;

        // Where a device's queries come from. Routing key = device.playerID (the
        // game/network slot), NOT rewiredPlayer.id — puppet devices may share a
        // backing Rewired player, so rewired ids cannot distinguish slots 2/3.
        private enum Source { Original, Remote, Local }
        private static Source SourceOf(ChaosInputDevice dev, out int slot)
        {
            slot = dev.playerID;
            if (Devices.AssignedInput.Handles(slot))
                dev.inputScheme = Devices.AssignedInput.LastWasPad(slot) ? ChaosInputDevice.InputScheme.Gamepad : ChaosInputDevice.InputScheme.Keyboard;
#if DEBUG
            // Scripted-input routing (repair R1): while a test scenario feeds
            // scripted bytes, the OWNING instance's device answers from the
            // script timeline instead of hardware/vanilla — host slot 0
            // (classified Original below, whose prefixes all `return true`) and
            // the client's own Welcome-granted slot. Without this extension no
            // wizard ever moves under script: FlushAndSend is send-only, so
            // capture-side wiring alone provably reaches nothing local
            // (coop-move-smoke RED run, autotest-runs/2026-08-25_06-14-21).
            if (InputCapture.ScriptedOwns(slot))
            {
                CoverageProbe.Hit("F1.inject.sourceof-scripted");
                return Source.Local;
            }
#endif
            if (!NetManager.IsConnected) return Source.Original;
            if (!NetManager.IsHost)
            {
                if (slot < 0 || slot >= NetManager.MaxSlots) return Source.Original;
                return slot == NetManager.OwnSlot ? Source.Local : Source.Remote;
            }
            if (slot > 0 && slot < NetManager.MaxSlots) return Source.Remote;
            return Source.Original;
        }

        private static bool IsRemotePlayer(ChaosInputDevice device)
        {
            int slot;
            var src = SourceOf(device, out slot);
            if (src != Source.Remote) return false;
            if (loggedIds.Add(slot))
                Plugin.Log.LogInfo($"[Inject] Routing device slot={slot} from remote input stream.");
            return true;
        }

        // Interact is the sole host-exclusive world action.
        private static bool IsWorldAction(string buttonName) =>
            buttonName == "Interact";

        // Client answers a world action locally only for ITS OWN slot's device,
        // and only while it owns the interaction context: inside its NPC flow
        // (LocalNpcScope) or while it holds UI focus (own player Paused = menu open).
        private static bool AnswerWorldActionLocally(int slot) =>
            slot == NetManager.OwnSlot && !NetManager.IsHost
                && (NpcOwnershipPatch.LocalNpcScope || InputCapture.OwnPlayerInMenu());

        [HarmonyPatch(nameof(ChaosInputDevice.GetButtonDown))]
        [HarmonyPrefix]
        static bool PrefixGetButtonDown(ChaosInputDevice __instance, string buttonName, ref bool __result)
        {
            int slot;
            var src = SourceOf(__instance, out slot);
            if (src == Source.Original)
            {
                if (!Devices.AssignedInput.Handles(slot)) return true;
                __result = Devices.AssignedInput.Button(slot, buttonName).Down; return false;
            }

#if DEBUG
            if (src == Source.Local && InputCapture.ScriptedActive)
            {
                // Scripted owner: fully synthetic device. A human host's slot-0
                // device would run Original — ALL actions execute locally from
                // its input — so the scripted host must NOT fall through to the
                // generic Local path, whose world-action gating (below) exists
                // for RELAYED clients and would eat Interact/Confirm edges.
                __result = InputCapture.ScriptedButtonDown(buttonName);
                CoverageProbe.Hit("F1.inject.scripted-btn-down");
                return false;
            }
#endif

            if (IsWorldAction(buttonName))
            {
                // F7: a REMOTE slot querying a world action is that player's
                // owner-of-interaction INTENT arriving by relay — answer from
                // its edge stream so host-exclusive interactables (requireInteract
                // relics, chests, doors) react to the client's press. Execution
                // still happens exactly once, here on the hosting instance;
                // owner-gated flows (stores via NpcOwnershipPatch.StoreBuyPrefix,
                // NPC dialogs via UpdatePrefix) suppress foreign execution.
                if (src == Source.Remote)
                {
                    if ((NpcOwnershipPatch.NpcScope || NpcOwnershipPatch.SkillStoreScope) && NetManager.IsHost) { __result = false; return false; }
#if DEBUG
                    WolMultiplayer.AutoTest.CoverageProbe.Hit("F7.inject.remote-world-action");
#endif
                    __result = slot >= 0 && slot < NetManager.MaxSlots
                        && NetManager.RemoteInputs[slot].PressedButtons.Contains(buttonName);
                }
                else
                    __result = src == Source.Local
                        && AnswerWorldActionLocally(slot)
                        && InputCapture.AnyPlayerButtonDown(buttonName);
            }
            else if (src == Source.Remote)
                __result = NetManager.RemoteInputs[slot].PressedButtons.Contains(buttonName);
            else // Local
                __result = InputCapture.AnyPlayerButtonDown(buttonName);
            return false;
        }

        [HarmonyPatch(nameof(ChaosInputDevice.GetButtonUp))]
        [HarmonyPrefix]
        static bool PrefixGetButtonUp(ChaosInputDevice __instance, string buttonName, ref bool __result)
        {
            int slot;
            var src = SourceOf(__instance, out slot);
            if (src == Source.Original)
            {
                if (!Devices.AssignedInput.Handles(slot)) return true;
                __result = Devices.AssignedInput.Button(slot, buttonName).Up; return false;
            }

#if DEBUG
            if (src == Source.Local && InputCapture.ScriptedActive)
            {
                __result = InputCapture.ScriptedButtonUp(buttonName);
                CoverageProbe.Hit("F1.inject.scripted-btn-up");
                return false;
            }
#endif

            if (IsWorldAction(buttonName))
            {
                if (src == Source.Remote) // F7: relayed intent — see GetButtonDown
                    __result = slot >= 0 && slot < NetManager.MaxSlots
                        && NetManager.RemoteInputs[slot].ReleasedButtons.Contains(buttonName);
                else
                    __result = src == Source.Local
                        && AnswerWorldActionLocally(slot)
                        && InputCapture.AnyPlayerButtonUp(buttonName);
            }
            else if (src == Source.Remote)
                __result = NetManager.RemoteInputs[slot].ReleasedButtons.Contains(buttonName);
            else
                __result = InputCapture.AnyPlayerButtonUp(buttonName);
            return false;
        }

        [HarmonyPatch(nameof(ChaosInputDevice.GetButton))]
        [HarmonyPrefix]
        static bool PrefixGetButton(ChaosInputDevice __instance, string buttonName, ref bool __result)
        {
            int slot;
            var src = SourceOf(__instance, out slot);
            if (src == Source.Original)
            {
                if (!Devices.AssignedInput.Handles(slot)) return true;
                __result = Devices.AssignedInput.Button(slot, buttonName).Held; return false;
            }

#if DEBUG
            if (src == Source.Local && InputCapture.ScriptedActive)
            {
                __result = InputCapture.ScriptedHeld(buttonName);
                CoverageProbe.Hit("F1.inject.scripted-btn-held");
                return false;
            }
#endif

            if (IsWorldAction(buttonName))
            {
                if (src == Source.Remote) // F7: relayed intent — see GetButtonDown
                    __result = slot >= 0 && slot < NetManager.MaxSlots
                        && NetManager.RemoteInputs[slot].HeldButtons.Contains(buttonName);
                else
                    __result = src == Source.Local
                        && AnswerWorldActionLocally(slot)
                        && InputCapture.AnyPlayerButton(buttonName);
            }
            else if (src == Source.Remote)
                __result = NetManager.RemoteInputs[slot].HeldButtons.Contains(buttonName);
            else
                __result = InputCapture.AnyPlayerButton(buttonName);
            return false;
        }

        [HarmonyPatch(nameof(ChaosInputDevice.GetMoveVector))]
        [HarmonyPrefix]
        static bool PrefixGetMoveVector(ChaosInputDevice __instance, ref Vector2 __result)
        {
            int slot;
            var src = SourceOf(__instance, out slot);
            if (src == Source.Original)
            {
                if (!Devices.AssignedInput.Handles(slot)) return true;
                __result = Devices.AssignedInput.Move(slot); return false;
            }

#if DEBUG
            if (src == Source.Local && InputCapture.ScriptedActive)
            {
                __result = InputCapture.ScriptedMoveVector;
                CoverageProbe.Hit("F1.inject.scripted-move");
                return false;
            }
#endif

            __result = src == Source.Remote
                ? NetManager.RemoteInputs[slot].MoveVector
                : InputCapture.AnyPlayerMoveVector();
            return false;
        }

        [HarmonyPatch(nameof(ChaosInputDevice.GetAimVector))]
        [HarmonyPrefix]
        static bool PrefixGetAimVector(ChaosInputDevice __instance, ref Vector2 __result)
        {
            int slot;
            var src = SourceOf(__instance, out slot);
            if (src == Source.Original && Devices.AssignedInput.Handles(slot))
            { __result = Devices.AssignedInput.Aim(slot); return false; }
            if (src == Source.Original) return true;
#if DEBUG
            if (src == Source.Local && InputCapture.ScriptedActive)
            {
                // Scripted owner: script-fed aim (deterministic). The vanilla
                // body would also deref device.player.attackOriginTrans, which
                // synthetic devices may not have bound — interception keeps the
                // whole scripted run off hardware paths.
                __result = InputCapture.ScriptedAimVector;
                CoverageProbe.Hit("F1.inject.scripted-aim");
                return false;
            }
#endif
            if (src == Source.Local && Devices.AssignedInput.Handles(slot))
            { __result = Devices.AssignedInput.Aim(slot); return false; }
            if (src == Source.Local) return true;

            __result = NetManager.RemoteInputs[slot].AimVector;
            return false;
        }

        [HarmonyPatch(nameof(ChaosInputDevice.DirectionWasPressed))]
        [HarmonyPrefix]
        static bool DirectionPrefix(ChaosInputDevice __instance, InputDirection givenDir, ref bool __result)
        {
            if (!Devices.AssignedInput.Handles(__instance.playerID)) return true;
            __result = Devices.AssignedInput.Direction(__instance.playerID, givenDir); return false;
        }

        [HarmonyPatch("get_IsMouseAim")]
        [HarmonyPrefix]
        static bool MouseAimPrefix(ChaosInputDevice __instance, ref bool __result)
        {
            if (!Devices.AssignedInput.Handles(__instance.playerID) && !NetManager.IsConnected) return true;
            __result = Devices.AssignedInput.NativeOnline && Devices.AssignedInput.Handles(__instance.playerID)
                && !Devices.AssignedInput.LastWasPad(__instance.playerID) && GameDataManager.gameSettings.inputSettings.useMouseAim;
            return false;
        }

        [HarmonyPatch("get_IsMouseDash")]
        [HarmonyPrefix]
        static bool MouseDashPrefix(ChaosInputDevice __instance, ref bool __result)
        {
            if (!Devices.AssignedInput.Handles(__instance.playerID) && !NetManager.IsConnected) return true;
            __result = false; return false;
        }

        [HarmonyPatch("get_controllerCount")]
        [HarmonyPrefix]
        static bool CountPrefix(ChaosInputDevice __instance, ref int __result)
        {
            if (Devices.AssignedInput.Handles(__instance.playerID))
            { __result = Devices.AssignedInput.DeviceCount(__instance.playerID); return false; }
            if (!NetManager.IsConnected || __instance.playerID < 0) return true;
            __result = 1; return false;
        }
    }
}
