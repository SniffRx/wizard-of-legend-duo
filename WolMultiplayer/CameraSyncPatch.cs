using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Per-player camera. The game frames the camera at GetPlayerPositionAverage()
    // (the midpoint of both players). We bias that focus toward the LOCAL player
    // (host→P1, client→P2) so each instance centers on its own wizard.
    //
    //  - Versus: keep BOTH players visible (the arena zoom is driven separately by
    //    distanceBetweenPlayers in CameraController.Update, which we leave alone) —
    //    only shift the CENTER partway toward the local player.
    //  - Co-op: fully disjoint — follow the local player only, and disable the
    //    tether/teleport that normally keeps both players on one screen, so each
    //    person can explore independently.
    //  - Boss rooms (bosses present): keep vanilla framing (both players + boss are
    //    together anyway), so we don't fight the boss camera.
    internal static class CameraFocus
    {
        // How far to shift the versus center toward the local player (0 = midpoint,
        // 1 = fully on local). Kept moderate so the remote player stays on screen.
        internal const float VersusLocalBias = 0.65f;

        internal static bool IsVersus() =>
            GameController.pvpOn || SceneManager.GetActiveScene().name.Contains("PvP");
    }

    [HarmonyPatch(typeof(GameController), "GetPlayerPositionAverage")]
    internal static class CameraFocusPatch
    {
        [HarmonyPostfix]
        static void Postfix(ref Vector3 __result)
        {
            if (!NetManager.IsConnected) return;
            var scripts = GameController.playerScripts;
            if (scripts == null) return;

            int localId = NetManager.OwnSlot >= 0 ? NetManager.OwnSlot : (NetManager.IsHost ? 0 : 1);
            var local = localId >= 0 && localId < scripts.Length ? scripts[localId] : null;
            if (local == null) return;
            if (local.IsDead && !CameraFocus.IsVersus())
            {
                var ghost = CombatSync.GhostFor(local);
                if (ghost != null) { var offset = PlayerStateSync.CameraOffset; __result = new Vector3(ghost.transform.position.x + offset.x, ghost.transform.position.y + offset.y, __result.z); return; }
                foreach (var other in scripts)
                    if (other != null && !other.IsDead) { __result = new Vector3(other.transform.position.x, other.transform.position.y, __result.z); return; }
                return; // All dead: retain the native summary camera.
            }
            if (GameController.bosses != null && GameController.bosses.Count > 0) return;
            Vector3 localPos = local.transform.position;
            if (!NetManager.IsHost) { var offset = PlayerStateSync.CameraOffset; localPos.x += offset.x; localPos.y += offset.y; }
            localPos.z = __result.z;

            if (CameraFocus.IsVersus())
            {
                // Bias toward the LOCAL player and away from the average of all
                // OTHER alive players (generalizes the duo lerp to 3-4p).
                Vector3 othersSum = Vector3.zero; int others = 0;
                for (int i = 0; i < scripts.Length; i++)
                {
                    if (i == localId || scripts[i] == null) continue;
                    var o = scripts[i];
                    if (o.fsm != null && o.fsm.currentStateName == "Dead") continue; // EXACT match (hard rule)
                    Vector3 op = o.transform.position; op.z = __result.z;
                    othersSum += op; others++;
                }
                if (others > 0)
                {
                    Vector3 othersAvg = othersSum / others;
                    __result = Vector3.Lerp(othersAvg, localPos, CameraFocus.VersusLocalBias);
                }
                else __result = localPos; // everyone else dead/absent -> center on local
            }
            else
            {
                __result = localPos; // co-op: disjoint, local only
            }
        }
    }

    // Co-op: disable the tether (max-distance movement prevents) and teleport-together
    // so players can explore independently. Versus keeps them (both must stay framed).
    [HarmonyPatch(typeof(CameraController), "Update")]
    internal static class CameraUntetherPatch
    {
        [HarmonyPrefix]
        static void Prefix(CameraController __instance)
        {
            if (!NetManager.IsConnected || CameraFocus.IsVersus()) return;
            __instance.maxHorizontalDistBetweenPlayers = float.MaxValue;
            __instance.maxVerticalDistBetweenPlayers = float.MaxValue;
            __instance.teleportToOtherPlayerRange = float.MaxValue;
        }
    }
}
