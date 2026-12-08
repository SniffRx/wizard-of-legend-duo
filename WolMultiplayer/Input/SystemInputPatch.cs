using HarmonyLib;
using Rewired;
using UnityEngine;

namespace WolMultiplayer.Devices
{
    [HarmonyPatch(typeof(InputController))]
    internal static class SystemInputPatch
    {
        [HarmonyPatch(nameof(InputController.GetAnyDeviceButton))]
        [HarmonyPrefix]
        private static bool ButtonPrefix(string buttonType, string buttonName, ref Controller __result)
        {
            if (!AssignedInput.Enabled) return true;
            if (AssignedInput.PanelOpen || UI.SessionPanel.Expanded) { __result = null!; return false; }
            var value = AssignedInput.Button(AssignedInput.SystemSlot, buttonName);
            bool pressed = buttonType == "Down" ? value.Down : buttonType == "Up" ? value.Up : value.Held;
            __result = pressed && ReInput.isReady ? ReInput.controllers.Keyboard : null!;
#if DEBUG
            if (AssignedInput.DebugHardware) return false;
#endif
            // Global menus retain the game's native maps as well as Duo bindings.
            // Per-wizard input is isolated separately by InputInjector.
            return !pressed;
        }
        [HarmonyPatch(nameof(InputController.GetAnyDeviceDirection))]
        [HarmonyPrefix]
        private static bool DirectionPrefix(InputDirection givenDir, bool downPressOnly, ref bool __result)
        {
            if (!AssignedInput.Enabled) return true;
            __result = false;
            if (AssignedInput.PanelOpen || UI.SessionPanel.Expanded) return false;
            int slot = AssignedInput.SystemSlot;
            if (downPressOnly) __result = AssignedInput.Direction(slot, givenDir);
            else
            {
                Vector2 move = AssignedInput.Move(slot);
                __result = givenDir == InputDirection.Up ? move.y > 0.5f : givenDir == InputDirection.Down ? move.y < -0.5f
                    : givenDir == InputDirection.Left ? move.x < -0.5f : move.x > 0.5f;
            }
#if DEBUG
            if (AssignedInput.DebugHardware) return false;
#endif
            return !__result;
        }
    }
}
