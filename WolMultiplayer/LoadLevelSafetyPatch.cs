using HarmonyLib;
using UnityEngine;

namespace WolMultiplayer
{
    // F4 KNOWN BUG fix: client relay-load LoadLevel phase-2 NRE wedge.
    //
    // Root cause (pinned from autotest-runs/2026-08-25_08-14-11 rawlogs +
    // decompiled GameController.cs, 2026-08-25):
    //   LoadLevel phase 2 calls PauseAllPlayers() at L373 but clears
    //   queuedLevelName at L375. During a client relay-load the puppet
    //   pipeline can surface an activePlayers entry whose lowerHUD claim
    //   (Player ctor: lowerHUD = GameUI.ClaimLowerHUD(this)) or fsm is still
    //   null - PauseAllPlayers dereferences player.lowerHUD unguarded right
    //   after its player==null check and throws. The throw aborts phase 2
    //   BEFORE queuedLevelName is cleared, so GameController.Update (L615)
    //   re-calls LoadLevel every frame forever: identical NRE storm in the
    //   log, Application.LoadLevel never reached, scene stuck, players gone.
    //   The same unsound entries crashed CameraController.Update via
    //   GetAlivePlayerCount, which iterates activePlayers with NO null check.
    //
    // THIRD SITE (G6 wave-R2 evidence, 2026-08-25): GetPlayerPositionAverage -
    // CameraController.Update calls it every frame and it dereferences BOTH
    // player.fsm AND player.cameraLockTransform per entry with no guards.
    // Storm volumes after the first two fixes: 783..4109 stack frames per run
    // on every instance (autotest-runs/2026-08-25_12-*).
    //
    // Fix law: intervene ONLY where vanilla would throw. Healthy state runs
    // the original untouched; corrupt state degrades gracefully (pausing
    // players before an unload that happens on the next statement is purely
    // cosmetic; counting/averaging only sound entries preserves alive-count
    // and camera-centering semantics everywhere vanilla does not crash). The
    // two-phase deferred re-call gate is deliberately untouched - this fix
    // makes the re-call SUCCEED.
    internal static class LoadLevelSafetyPatch
    {
        private const float WarnIntervalSec = 2f;
        private const string DeadState = "Dead";
        private static float _lastWarnTime = -10f;

        private static void ThrottledWarn(string message)
        {
            if (Time.unscaledTime - _lastWarnTime < WarnIntervalSec) return;
            _lastWarnTime = Time.unscaledTime;
            Plugin.Log.LogWarning(message);
        }

        private static bool HasUnsoundEntry(Player[] players)
        {
            if (players == null) return true;
            for (int i = 0; i < players.Length; i++)
            {
                var p = players[i];
                if (p == null || p.fsm == null || p.lowerHUD == null) return true;
            }
            return false;
        }

        // Skip vanilla exactly when its first post-null-check dereference
        // (player.lowerHUD.SetEquipMenuAllowed / player.fsm.*) would NRE.
        public static bool PauseAllPlayersPrefix()
        {
            if (!HasUnsoundEntry(GameController.activePlayers)) return true;
            ThrottledWarn("[LoadSafety] PauseAllPlayers skipped: unsound activePlayers entry mid-load (vanilla NRE guarded)");
            return false;
        }

        // Fourth site (F2 wave-R3 evidence): PlayerIsDead is called from
        // CameraController.Update every frame and derefs player.fsm per entry
        // with NO null check at all (GameController.cs L1659-1674) — rawlogs
        // 12-* show it as the camera storm's other stack frame. Degrade:
        // answer "not dead" while any entry is unsound (vanilla would throw;
        // not-dead never triggers a premature run-end mid-load).
        public static bool PlayerIsDeadPrefix(ref bool __result)
        {
            if (!HasUnsoundEntry(GameController.activePlayers)) return true;
            __result = false;
            ThrottledWarn("[LoadSafety] PlayerIsDead degraded -> false: unsound activePlayers entry (vanilla NRE guarded)");
            return false;
        }

        // Vanilla body crashes on null/fsmless entries AND on a null array.
        // In those states count only sound entries instead of throwing; any
        // healthy state runs the original untouched.
        public static bool GetAlivePlayerCountPrefix(ref int __result)
        {
            var players = GameController.activePlayers;
            if (!HasUnsoundEntry(players)) return true;
            int alive = 0;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    var p = players[i];
                    if (p == null || p.fsm == null || p.fsm.currentStateName == DeadState) continue;
                    alive++;
                }
            }
            __result = alive;
            ThrottledWarn($"[LoadSafety] GetAlivePlayerCount degraded: {alive} sound of {(players != null ? players.Length : 0)} entries (vanilla NRE guarded)");
            return false;
        }

        // Camera-entry soundness: vanilla GetPlayerPositionAverage derefs
        // p.fsm FIRST and p.cameraLockTransform for every non-dead entry, so
        // either null throws. We treat a null cameraLockTransform as unsound
        // even on dead entries (vanilla would skip them) — deliberate
        // over-guard: the degraded average is still correct, while the
        // alternative (under-guarding) resurrects the storm when an entry is
        // BOTH mid-init AND dead. bosses can be null pre-init, so it is
        // guarded separately in the degrade path.
        private static bool HasUnsoundCameraEntry(Player[] players)
        {
            if (players == null) return true;
            for (int i = 0; i < players.Length; i++)
            {
                var p = players[i];
                if (p == null || p.fsm == null || p.cameraLockTransform == null) return true;
            }
            return false;
        }

        // Third site (CameraController.Update calls this every frame). Degrade:
        // average only entries vanilla could not have thrown on, replicating
        // the vanilla math including the boss double-weighting; exact "Dead"
        // match per repo law (Contains false-positives on anim clip names).
        public static bool GetPlayerPositionAveragePrefix(ref Vector3 __result)
        {
            var players = GameController.activePlayers;
            if (!HasUnsoundCameraEntry(players)) return true;
            Vector3 sum = Vector3.zero;
            int n = 0;
            if (players != null)
            {
                for (int i = 0; i < players.Length; i++)
                {
                    var p = players[i];
                    if (p == null || p.fsm == null || p.fsm.currentStateName == DeadState) continue;
                    if (p.cameraLockTransform == null) continue;
                    n++;
                    sum += p.cameraLockTransform.position;
                }
            }
            var bosses = GameController.bosses;
            if (bosses != null && bosses.Count > 0)
            {
                n *= 2;
                sum *= 2f;
                foreach (var boss in bosses)
                {
                    if (boss == null) continue;
                    n++;
                    sum += boss.transform.position;
                }
            }
            __result = n != 0 ? sum / n : Vector3.zero;
            ThrottledWarn($"[LoadSafety] GetPlayerPositionAverage degraded: {n} sound of {(players != null ? players.Length : 0)} entries (vanilla NRE guarded)");
            return false;
        }
    }
}
