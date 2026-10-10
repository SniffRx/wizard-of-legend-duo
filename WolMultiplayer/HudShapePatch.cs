using HarmonyLib;

namespace WolMultiplayer
{
    // ── F3/F8: duo-shaped HUD leaves slots 2+ without lowerHUD/hud parts ────
    //
    // Vanilla Player.Hide()/Show() dereference lowerHUD as their FIRST line;
    // slots 2+ wizards legitimately have it null (duo-shaped UI, see the
    // hub-4 camera-soundness clause which deliberately does not require it).
    // Any scene transition calls these through LoadLevel ->
    // DisplayLoadingScreen(Hide) and Update-consume(ResetPlayer -> Show):
    // each NREs on slot 2+ and aborts mid-load, so queuedLevelName is
    // consumed while Application.LoadLevel never runs — scene stuck forever
    // (run 2026-08-25_23-35-03 stack traces).
    //
    // Fix at the right abstraction level: for HUD-less wizards run the
    // null-safe subset and SKIP the original; every other wizard takes the
    // untouched vanilla path. Patched DEFERRED (Player static-ctor rule).
    internal static class HudShapePatch
    {
        internal static bool HidePrefix(Player __instance)
        {
            if (__instance.lowerHUD != null) return true;
            var sr = __instance.spriteRenderer; if (sr != null) sr.enabled = false;
            var shadow = __instance.shadowSprite; if (shadow != null) shadow.enabled = false;
            var hud = __instance.hud;
            if (hud != null)
            {
                hud.gameObject.SetActive(value: false);
                hud.ToggleBars(enable: false);
            }
            var light = __instance.playerLight; if (light != null) light.enabled = false;
            if (__instance.playerMarker != null) __instance.playerMarker.Disable();
            if (__instance.overdriveEffects != null) __instance.overdriveEffects.ToggleAura(enable: false);
            var trail = AccessTools.Field(typeof(Player), "spriteTrail").GetValue(__instance) as SpriteTrail;
            if (trail != null) trail.Toggle(enableTrails: false);
            Plugin.Log.LogInfo($"[HudShape] safe Hide for slot {__instance.playerID} (no lowerHUD)");
            return false;
        }

        internal static bool ShowPrefix(Player __instance)
        {
            if (__instance.lowerHUD != null) return true;
            var sr = __instance.spriteRenderer; if (sr != null) sr.enabled = true;
            var shadow = __instance.shadowSprite; if (shadow != null) shadow.enabled = true;
            var hud = __instance.hud;
            if (hud != null)
            {
                hud.gameObject.SetActive(value: true);
                hud.ToggleBars();
            }
            var light = __instance.playerLight; if (light != null) light.enabled = true;
            if (__instance.playerMarker != null) __instance.playerMarker.Activate();
            if (__instance.OverdriveProgress >= 100f && __instance.overdriveEffects != null)
            {
                __instance.overdriveEffects.ToggleAura();
                var trail2 = AccessTools.Field(typeof(Player), "spriteTrail").GetValue(__instance) as SpriteTrail;
                if (trail2 != null) trail2.Toggle();
            }
            Plugin.Log.LogInfo($"[HudShape] safe Show for slot {__instance.playerID} (no lowerHUD)");
            return false;
        }
    }
}

