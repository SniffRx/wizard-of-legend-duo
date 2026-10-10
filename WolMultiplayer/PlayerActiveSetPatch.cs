using HarmonyLib;

namespace WolMultiplayer
{
    /// <summary>
    /// ROOT DUO-CAP REPLACEMENT (ROADMAP F2 step 3): vanilla
    /// <see cref="Player.UpdateActivePlayers"/> hard-counts only playerScripts[0]
    /// and [1], capping <c>GameController.activePlayers</c> at 2 forever — every
    /// active-set consumer (AllPlayersDead / GetAlivePlayerCount / pause gating /
    /// GetPlayerPositionAverage / PvpController alive checks / death→run-end /
    /// DeathSummaryUI.gameWon / partner teleport search) inherits the cap. This
    /// prefix skips the original and loops over the FULL playerScripts array,
    /// exactly as PROGRESS.md's four-player research mandates.
    ///
    /// Applied DEFERRED (Plugin.EnsureDeferredPatches) — Player has game-data
    /// static initializers; attribute-patching it at Awake kills PatchAll
    /// (PROGRESS.md HARD RULE).
    /// </summary>
    internal static class PlayerActiveSetPatch
    {
        // Prefix-replace: returns false so the hardcoded duo counting never runs.
        public static bool UpdateActivePlayersPrefix()
        {
            var scripts = GameController.playerScripts;
            if (scripts == null)
            {
                // Degenerate pre-init state — preserve vanilla behavior (the
                // original throws here too); never mask boot-order bugs.
#if DEBUG
                AutoTest.CoverageProbe.Hit("F2.activeset.null-scripts");
#endif
                return true;
            }
#if DEBUG
            AutoTest.CoverageProbe.Hit("F2.activeset.prefix");
#endif

            int count = 0;
            for (int i = 0; i < scripts.Length; i++)
                if (scripts[i] != null && scripts[i].gameObject != null)
                    count++;

            // Change-only resize log: inherently throttled observability of the
            // active-set size on this instance (host-vs-client counts land in
            // both BepInEx logs per AGENTS.md).
            if (GameController.activePlayers == null || GameController.activePlayers.Length != count)
            {
#if DEBUG
                AutoTest.CoverageProbe.Hit("F2.activeset.resize");
#endif
                Plugin.Log.LogInfo(
                    $"[Sync] activePlayers resized -> {count}/{scripts.Length} " +
                    $"(scene={UnityEngine.Application.loadedLevelName})");
                GameController.activePlayers = new Player[count];
            }

            int n = 0;
            for (int i = 0; i < scripts.Length && n < count; i++)
            {
                if (scripts[i] != null && scripts[i].gameObject != null)
                    GameController.activePlayers[n++] = scripts[i];
            }
            return false;
        }
    }
}
