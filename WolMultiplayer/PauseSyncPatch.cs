using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Multiplayer pause is LOCAL-ONLY and does NOT stop time — the game keeps
    // running for the other player (the sensible model online). Vanilla TogglePause
    // stops time (TimeScaleController.Pause → Time.timeScale = 0) and disables BOTH
    // players. We let it run, then undo those two effects when connected:
    //   - restore Time.timeScale so the world keeps simulating, and
    //   - re-enable the REMOTE player (it's a puppet driven by the stream / relayed
    //     input and must keep running); only the LOCAL pausing player stays frozen
    //     while its menu is open.
    // The pausing player's menu-navigation input is stopped from driving its remote
    // copy by InputCapture.OwnPlayerInMenu (which also checks pauseMenu.paused).
    [HarmonyPatch(typeof(PauseMenuUI), "TogglePause")]
    internal static class PauseSyncPatch
    {
        [HarmonyPostfix]
        static void Postfix(PauseMenuUI __instance)
        {
            if (!NetManager.IsConnected) return;

            Time.timeScale = 1f; // keep the world running under the local pause menu
            // CRITICAL: also clear TimeScaleController.paused. Vanilla Pause(true) set it,
            // and the hit-stop ease-back loop (TimeScaleDelayOverRealTime) only advances
            // `if (!paused)` — so with the world live, the first hit (e.g. a training dummy)
            // drops timeScale to ~0.01 and NEVER eases back → hard freeze until unpause
            // (user report 2026-08-03). Clearing it lets hit-stops recover normally.
            TimeScaleController.paused = false;

            if (__instance.paused)
            {
                // Just paused: TogglePause disabled both players — re-enable ALL
                // non-local players so they keep following their streams; only the
                // LOCAL pausing player stays frozen (menu focus).
                var scripts = GameController.playerScripts;
                int localId = NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : (NetManager.IsHost ? 0 : 1);
                if (scripts != null)
                {
                    for (int i = 0; i < scripts.Length; i++)
                    {
                        if (i == localId || scripts[i] == null) continue;
                        scripts[i].enabled = true;
                    }
                }

                // Disable the pause blur: vanilla blurs a FROZEN frame, but the world is
                // live here — a full-screen post-process over an animating, VFX-heavy
                // scene (the other player fighting) every frame tanked responsiveness
                // (user report 2026-08-03). It also just looks wrong on a running game.
                // Blur lives in Assembly-CSharp-firstpass (unreferenced) — access it as
                // its Behaviour base via reflection.
                var cam = GameController.cameraController;
                if (cam != null)
                {
                    var blur = AccessTools.Field(typeof(CameraController), "blur")?.GetValue(cam) as Behaviour;
                    if (blur != null) blur.enabled = false;
                }
            }
        }
    }
}
