using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Rewired;
using UnityEngine;
using UnityEngine.UI;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // PvP round flow is keyed off player death FSM states, which PlayerStateSync
    // mirrors — so the client's PvpController follows the host naturally. The three
    // remaining local-random / local-input decisions are relayed here:
    //   1. Skill drops (timing, skill, location, empowered) — host relays DropSkill.
    //   2. The client's HandleSkillSpawn is suppressed (its rolls would diverge).
    //   3. The post-match rematch prompt polls local input — host relays its
    //      ResetStage(fullReset: true); the client fabricates a Confirm press.

    // Client: never roll skill drops locally.
    [HarmonyPatch(typeof(PvpController), "HandleSkillSpawn")]
    internal static class PvpSkillSpawnSuppressPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            return !(NetManager.IsConnected && !NetManager.IsHost);
        }
    }

    // PvP skill drops: the final resting position is RANDOMIZED inside
    // ItemSpawner.SpawnItem (GetRandomSpawnLocation → item.targetVector) with
    // independent UnityEngine.Random on each instance, so relaying only the base
    // spawn location left the arcana at DIFFERENT spots on each screen (found
    // 2026-08-03). Fix: relay the host's ACTUAL final position (targetVector) and
    // spawn the client's item there with NO re-randomization.
    //
    // NOT attribute-patched — applied deferred (see PROGRESS.md static-init rule).
    internal static class PvpSkillDropRelayPatch
    {
        // True while the client spawns a relayed drop — lets that spawn through the
        // client-suppress prefix and stops the host postfix from re-relaying.
        internal static bool Applying;

        // Host postfix on ItemSpawner.SpawnItem: relay every PvP SkillDrop's resolved
        // skill (otherValue carries the Signature/Empowered/New suffixes) + final pos.
        internal static void SpawnItemPostfix(ItemSpawner.PoolType poolType,
            string otherValue, bool useLifeTime, PickupItem __result)
        {
            if (Applying || __result == null) return;
            if (!NetManager.IsConnected || !NetManager.IsHost || !GameController.pvpOn) return;
            if (poolType != ItemSpawner.PoolType.SkillDrop) return;

            Vector2 finalPos = __result.finishedMoving
                ? (Vector2)__result.transform.position
                : __result.targetVector;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(finalPos.x);
                w.Write(finalPos.y);
                w.Write(otherValue ?? string.Empty);
                w.Write(useLifeTime);
                w.Flush();
                NetManager.SendMsg(MsgType.PvpSkillDrop, ms.ToArray());
            }
            Plugin.Log.LogInfo($"[Pvp] SkillDrop relayed: {otherValue} @ {finalPos}");
        }

        // Client prefix on ItemSpawner.SpawnItem: never spawn a PvP skill drop
        // locally — the client's drops come exclusively from the host relay.
        internal static bool SpawnItemPrefix(ItemSpawner.PoolType poolType, ref PickupItem __result)
        {
            if (Applying) return true; // this IS the relayed spawn
            if (NetManager.IsConnected && !NetManager.IsHost && GameController.pvpOn
                && poolType == ItemSpawner.PoolType.SkillDrop)
            {
                __result = null!;
                return false;
            }
            return true;
        }

        public static void ClientApply(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                float x = r.ReadSingle();
                float y = r.ReadSingle();
                string otherValue = r.ReadString();
                bool useLifeTime = r.ReadBoolean();

                var pos = new Vector2(x, y);
                Applying = true;
                try
                {
                    // Exact position, no re-randomization (randomizeSpawnLocation:false,
                    // randomizeMovement:false) so it lands precisely where the host's did.
                    GameController.itemSpawner.SpawnItem(
                        ItemSpawner.PoolType.SkillDrop, pos,
                        randomizeSpawnLocation: false, 1.5f, otherValue,
                        useMinDist: false, useLifeTime,
                        randomizeMovement: false);
                    Player.SpawnAllyPortal(new Vector2(x, y - 0.5f), 0.5f);
                }
                finally { Applying = false; }
                Plugin.Log.LogInfo($"[Pvp] SkillDrop applied: {otherValue} @ {pos}");
            }
        }
    }

    // ── Match-end (rematch/exit) sync ────────────────────────────────────────
    //
    // The vanilla end-of-match prompt is decided by the WINNER, who can be on
    // EITHER instance. The HOST is the sole executor of ResetStage(full)[+LoadLevel]
    // (authoritative for scene transitions); the client must NEVER run them from its
    // own MatchOver (that gave the black-screen when P2 won and chose Exit).
    //
    // Symmetric choice sync (no fragile winner/decider reflection — a WinnerId
    // disagreement between instances could deadlock the host, found 2026-08-03):
    // during the prompt, each instance RELAYS its local human's Confirm/Cancel to the
    // peer AND resolves its own prompt from a relayed choice. Whoever presses (the
    // winner, in practice) drives both. The HOST executes; the client's ResetStage/
    // LoadLevel are suppressed and it mirrors via PvpReset + RoomTransition relays.
    internal static class PvpMatchEnd
    {
        internal static bool RelayDrivenReset;  // set when Plugin applies a relayed PvpReset
        internal static bool ClientRelayLoad;   // set when Plugin applies a relayed scene load
        private static bool _relayedThisPrompt;
        internal static bool Injecting;         // this GetAnyDeviceButton call is an injected choice

        // Cached from PvpController.Awake. We cache the buttonPrompts GameObject directly
        // so PromptActive() is O(1) — NO FindObjectOfType, NO per-call reflection. The
        // prompt patches run PromptActive() on every InputController.GetAnyDeviceButton
        // call (incl. the title-screen menu every frame); the old FindObjectOfType-on-null
        // there made the title cursor choppy when connected (user report 2026-08-03).
        private static GameObject? _buttonPrompts;

        internal static void SetCtrl(PvpController c)
        {
            _buttonPrompts = Traverse.Create(c).Field("buttonPrompts").GetValue() as GameObject;
        }

        internal static bool PromptActive()
        {
            // _buttonPrompts becomes Unity-null when its PvpController is destroyed
            // (scene change) → false with no scan. Only ever true inside a PvP match.
            return _buttonPrompts != null && _buttonPrompts.activeInHierarchy;
        }

        internal static void ResetPromptGuards() => _relayedThisPrompt = false;

        // Relay this instance's local choice to the peer, once per prompt.
        internal static void RelayChoiceOnce(int selection)
        {
            if (_relayedThisPrompt) return;
            _relayedThisPrompt = true;
            NetManager.SendMsg(MsgType.PvpChoice, new byte[] { (byte)selection });
            Plugin.Log.LogInfo($"[Pvp] Match-end choice relayed: {(selection == 0 ? "rematch" : "exit")}");
        }
    }

    // Host: relay the authoritative ResetStage(full) so the client mirrors it.
    [HarmonyPatch(typeof(PvpController), "ResetStage")]
    internal static class PvpResetPatch
    {
        [HarmonyPrefix]
        static bool Prefix(bool fullReset)
        {
            if (!NetManager.IsConnected) return true;

            if (NetManager.IsHost)
            {
                if (fullReset)
                {
                    NetManager.SendMsg(MsgType.PvpReset, new byte[0]);
                    Plugin.Log.LogInfo("[Pvp] ResetStage(full) relayed");
                }
                return true; // host executes
            }

            // Client: between-round ResetStage(false) runs normally (keyed off mirrored
            // deaths). Match-end ResetStage(full) is host-driven — suppress the client's
            // own call; only a relay-applied reset passes. (The LoadLevel that follows in
            // MatchOver's exit branch is blocked deterministically by ClientLoadGatePatch.)
            if (fullReset && !PvpMatchEnd.RelayDrivenReset)
                return false;
            return true;
        }
    }

    // Client scene loads are host-authoritative: suppress any client-initiated
    // GameController.LoadLevel EXCEPT relay-driven ones and TitleScreen (exit/disconnect).
    // Deterministic replacement for the old per-frame guard — this is what stops the
    // client's MatchOver LoadLevel("PvP") from black-screening the client, and it
    // generalizes the existing NextLevelLoader suppression to the root.
    [HarmonyPatch(typeof(GameController), "LoadLevel")]
    internal static class ClientLoadGatePatch
    {
        [HarmonyPrefix]
        static bool Prefix(string givenLevelName)
        {
            if (!NetManager.IsConnected || NetManager.IsHost) return true;
            // LoadLevel is a two-phase deferred load: the first call queues (sets
            // queuedLevelName) and returns; GameController.Update then re-calls
            // LoadLevel(queuedLevelName) to actually load. That deferred re-call MUST
            // be allowed or an approved load never finishes → client hangs on the
            // loading screen (found 2026-08-03). Gate only INITIAL calls.
            if (GameController.queuedLevelName != string.Empty
                && givenLevelName == GameController.queuedLevelName) return true;
            if (PvpMatchEnd.ClientRelayLoad) return true;      // relay-driven initial load
            if (givenLevelName == "TitleScreen") return true;  // exit/disconnect
            Plugin.Log.LogInfo($"[Net] Suppressed client-initiated LoadLevel: {givenLevelName}");
            return false;
        }
    }

    // Cache the PvpController so PromptActive() is reliable.
    [HarmonyPatch(typeof(PvpController), "Awake")]
    internal static class PvpControllerCachePatch
    {
        [HarmonyPostfix]
        static void Postfix(PvpController __instance) => PvpMatchEnd.SetCtrl(__instance);
    }

    // ── F3: versus for N>=3 players ──────────────────────────────────────────
    // Vanilla hardcodes numberOfPlayers=2, which sizes every round array and gates
    // warmup via BothPlayersAlive (activePlayers.Length == numberOfPlayers) — never
    // true at 3-4 players (the warmup deadlock). Setting the real count BEFORE
    // vanilla Start() allocates makes ALL duo loops/widens work unchanged.
    [HarmonyPatch(typeof(PvpController), "Start")]
    internal static class PvpNPlayerStartPatch
    {
        [HarmonyPrefix]
        static void Prefix(PvpController __instance)
        {
            if (!NetManager.IsConnected) return;
            int n = GameController.activePlayers?.Length ?? 0;
            if (n < 2) n = NetManager.PeerSlotCount + 1; // boot-race fallback
            int target = Mathf.Clamp(n, 2, Plugin.MaxPlayersValue);
            AccessTools.Field(typeof(PvpController), "numberOfPlayers")
                       .SetValue(__instance, target);
            Plugin.Log.LogInfo($"[Pvp] numberOfPlayers -> {target} (active={n})");
        }
    }

    // Slots 2+ have no vanilla spawn transform: place them beside P2Spawn after
    // each stage layout so they never stack at origin. (Warmup readiness is
    // generalized in PvpNPlayerReadyPatch — see its header for why cloning
    // "pads" was the wrong mechanism.)
    [HarmonyPatch(typeof(PvpController), "SetStageLayout")]
    internal static class PvpExtraSpawnPlacementPatch
    {
        [HarmonyPostfix]
        static void Postfix(PvpController __instance)
        {
            if (!NetManager.IsConnected) return;
            var scripts = GameController.playerScripts;
            if (scripts == null) return;
            try
            {
                var p2 = (Vector3)AccessTools.Field(typeof(PvpController), "p2StartPos")
                                            .GetValue(__instance);
                for (int s = 2; s < scripts.Length; s++)
                {
                    if (scripts[s] == null) continue;
                    float ring = 1.6f * (s - 1);
                    Vector3 pos = p2 + new Vector3(ring, 0f, (s % 2 == 0) ? 0.8f : -0.8f);
                    var rb = scripts[s].GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.position = pos; rb.velocity = Vector2.zero; }
                    scripts[s].transform.position = new Vector3(pos.x, pos.y,
                        scripts[s].transform.position.z);
                }
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Pvp] extra-slot placement failed: {e.Message}");
            }
        }
    }

    // ── F3 multi-round: FFA round semantics at N>2 ───────────────────────────
    // Vanilla round lifecycle assumes DUO everywhere:
    //   * Update()'s live-match gate `!BothPlayersAlive` ends the round on the
    //     FIRST death (at N=3 two wizards are still standing). The INTENT is
    //     last-man-standing: the round must continue while >= 2 wizards are
    //     alive. Warmup (its other call site) keeps the all-alive meaning.
    //   * AddWinToken() clamps playerID to 0..1 and the UI ships only
    //     P1WinCount/P2WinCount containers - slots 2+ wins land on P2's row.
    //
    // Alive-gate override: ONLY during a live match (playersReady && !matchOver)
    // reinterpret BothPlayersAlive as "more than one wizard standing"; warmup
    // and duo runs keep exact vanilla behavior (at 2 players both formulas are
    // identical, so this is provably duo-neutral).
    [HarmonyPatch(typeof(PvpController), "BothPlayersAlive", MethodType.Getter)]
    internal static class PvpFfaAliveGatePatch
    {
        [HarmonyPostfix]
        static void Postfix(PvpController __instance, ref bool __result)
        {
            // Only RESCUE false results: at N>=2 the roster count never shrinks
            // on death, so vanilla "all alive" stays true forever and the round
            // can NEVER end naturally past duo - the real defect. While two or
            // more wizards stand during a LIVE match, report true (round keeps
            // running); at <=1 alive leave vanilla false -> MatchOver fires.
            // Duo is provably untouched: after the single death alive==1 ->
            // stays false, exactly vanilla.
            if (__result || !NetManager.IsConnected) return;
            bool ready = (bool)AccessTools.Field(typeof(PvpController), "playersReady")
                                       .GetValue(__instance);
            bool over = (bool)AccessTools.Field(typeof(PvpController), "matchOver")
                                        .GetValue(__instance);
            if (!ready || over) return;

            var players = GameController.activePlayers;
            int alive = 0;
            if (players != null)
                foreach (var p in players)
                    if (p != null && (p.fsm == null || p.fsm.currentStateName != "Dead"))
                        alive++;
            if (alive >= 2) __result = true; // keep the round running
        }
    }

    // Win-token widening: clone P2's counter container once per extra slot
    // (stacked below the duo rows) and route slots 2+ tokens into them.
    [HarmonyPatch(typeof(PvpController), "AddWinToken")]
    internal static class PvpWinTokenWidenPatch
    {
        internal static readonly Transform[] ExtraContainers =
            new Transform[NetManager.MaxSlots];

        [HarmonyPostfix]
        static void BuildContainers(PvpController __instance)
        {
            if (!NetManager.IsConnected) return;
            try
            {
                var arr = (Transform[])AccessTools.Field(typeof(PvpController),
                    "winCountTransform").GetValue(__instance);
                if (arr == null || arr.Length < 2 || arr[1] == null) return;
                for (int s = 2; s < NetManager.MaxSlots; s++)
                {
                    if (ExtraContainers[s] != null) continue;
                    var go = Object.Instantiate(arr[1].gameObject, arr[1].parent);
                    go.name = "P" + (s + 1) + "WinCount";
                    var rt = go.GetComponent<RectTransform>();
                    var p2rt = arr[1].GetComponent<RectTransform>();
                    rt.anchoredPosition = p2rt.anchoredPosition
                                          + new Vector2(0f, -60f * (s - 1));
                    ExtraContainers[s] = rt;
                    Plugin.Log.LogInfo($"[Pvp] cloned win-count row for slot {s}");
                }
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Pvp] win-count widening failed: {e.Message}");
            }
        }

        [HarmonyPrefix]
        static bool Prefix(PvpController __instance, int playerID, Color capeColor)
        {
            if (playerID <= 1 || !NetManager.IsConnected ||
                ExtraContainers[playerID] == null) return true;
            try
            {
                var prefab = (GameObject)AccessTools.Field(typeof(PvpController),
                    "winCountTokenPrefab").GetValue(__instance);
                var counts = (int[])AccessTools.Field(typeof(PvpController),
                    "playerWinCounts").GetValue(__instance);
                var go = Object.Instantiate(prefab);
                var rt = go.GetComponent<RectTransform>();
                rt.SetParent(ExtraContainers[playerID], false);
                float num = 0.14f * (counts[playerID] - 1);
                rt.anchorMin = new Vector2(num, 0f);
                rt.anchorMax = new Vector2(num + 0.14f, 1f);
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
                go.transform.Find("CapeColor").GetComponent<Image>().color =
                    capeColor * 1.4f;
                var dim = capeColor * 0.4f; dim.a = 1f;
                go.transform.Find("Circle").GetComponent<Image>().color = dim;
                go.GetComponent<Animator>().Play("Spawn");
                Plugin.Log.LogInfo($"[Pvp] win token routed to extra row slot {playerID}");
                return false; // vanilla duo path skipped for slots 2+
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Pvp] extra win token failed: {e.Message}");
                return true; // fall back to vanilla rather than lose the event
            }
        }
    }

    // Round-reset widening (F3): vanilla ResetPlayers assigns EVERY non-host
    // myOrigin = p2StartPos — slots 1+ stack at one point. Postfix re-rings
    // extra-slot origins and teleports the bodies onto them (Rigidbody2D
    // channel).
    [HarmonyPatch(typeof(PvpController), "ResetPlayers")]
    internal static class PvpNPlayerResetPatch
    {
        [HarmonyPostfix]
        static void Postfix(PvpController __instance)
        {
            if (!NetManager.IsConnected) return;
            var players = GameController.activePlayers;
            if (players == null) return;
            try
            {
                var p2 = (Vector3)AccessTools.Field(typeof(PvpController), "p2StartPos")
                                            .GetValue(__instance);
                foreach (var p in players)
                {
                    if (p == null || p.playerID < 2) continue;
                    int s = p.playerID;
                    Vector3 off = p2 + new Vector3(1.6f * (s - 1), 0f,
                        (s % 2 == 0) ? 0.8f : -0.8f);
                    p.myOrigin = off;
                    p.lastCheckpoint = off;
                    var rb = p.GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.position = off; rb.velocity = Vector2.zero; }
                    p.transform.position = new Vector3(off.x, off.y, p.transform.position.z);
                }
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Pvp] N-player reset widening failed: {e.Message}");
            }
        }
    }

    // ── F3 readiness generalization ──────────────────────────────────────────
    // Vanilla warmup readiness is PHYSICS-TRIGGER positional: each player's
    // own "AllyFloorContact" child collider must overlap one of the TWO
    // trigger zones shipped with each arena (OnTriggerStay2D keyed by
    // col.transform.parent.GetComponent<Player>()). At N>2 there are no
    // zones for extra slots and none ship as world objects to clone — the
    // run _23-54-51 geometry dump proved a wizard parked exactly on a cloned
    // lookalike never latches. Generalize the INTENT instead of the
    // mechanism: everyone is "in position" when every wizard is alive and
    // stationary (warmup has no movement input; during live rounds wizards
    // move, so vanilla behavior is untouched there).
    [HarmonyPatch(typeof(PvpController), "BothPlayersReady", MethodType.Getter)]
    internal static class PvpNPlayerReadyPatch
    {
        private const float StationarySpeed = 0.1f;

        [HarmonyPostfix]
        static void Postfix(PvpController __instance, ref bool __result)
        {
            if (__result || !NetManager.IsConnected) return;
            var players = GameController.activePlayers;
            if (players == null || players.Length < 2) return;
            for (int i = 0; i < players.Length; i++)
            {
                var p = players[i];
                if (p == null) return;
                if (p.fsm != null && p.fsm.currentStateName == "Dead") return;
                var rb = p.GetComponent<Rigidbody2D>();
                float speed = rb != null ? rb.velocity.magnitude : 0f;
                if (speed > StationarySpeed) return;
            }
            __result = true;
        }
    }

    // ── F6: roster-array guard for PvpController.Update ──────────────────────
    // Vanilla sizes playerReadyCheck/playerFallCheck to numberOfPlayers and
    // Update indexes them by EVERY active player's playerID. Stray joins
    // ("Press A/Space" windows - owner observation) create transient players
    // whose IDs exceed the arrays -> IndexOutOfRangeException every tick ->
    // PvpController.Update dies -> bell never rings -> round frozen (observed
    // runs _03-48-47/_03-54-57). Grow the arrays defensively whenever a
    // higher ID appears; vanilla logic otherwise untouched.
    [HarmonyPatch(typeof(PvpController), "Update")]
    internal static class PvpRosterArrayGuardPatch
    {
        [HarmonyPrefix]
        static void Prefix(PvpController __instance)
        {
            var players = GameController.activePlayers;
            if (players == null || players.Length == 0) return;

            // Keep numberOfPlayers coupled to the LIVE roster. Start-time
            // sampling races puppet streaming on clients (frozen at 2 while 3
            // stand -> warmup check unsatisfiable -> bell never rings).
            int expected = Mathf.Clamp(players.Length, 2, Plugin.MaxPlayersValue);
            var npField = AccessTools.Field(typeof(PvpController), "numberOfPlayers");
            int current = (int)npField.GetValue(__instance);
            if (current != expected)
            {
                npField.SetValue(__instance, expected);
                Plugin.Log.LogInfo($"[Pvp] numberOfPlayers {current} -> {expected} (live roster)");
            }

            int needed = 0;
            foreach (var p in players)
                if (p != null && p.playerID + 1 > needed) needed = p.playerID + 1;
            if (needed == 0) return;
            foreach (var fieldName in new[] { "playerReadyCheck", "playerFallCheck" })
            {
                var arr = AccessTools.Field(typeof(PvpController), fieldName)
                                     ?.GetValue(__instance) as bool[];
                if (arr == null || arr.Length >= needed) continue;
                var grown = new bool[needed];
                arr.CopyTo(grown, 0);
                AccessTools.Field(typeof(PvpController), fieldName)
                           .SetValue(__instance, grown);
                Plugin.Log.LogInfo($"[Pvp] grew {fieldName} -> {needed} (stray join guard)");
            }
        }
    }

    // Prompt input: relay the local human's press to the peer AND inject the peer's
    // relayed choice. Symmetric on both instances; the host executes, client suppressed.
    [HarmonyPatch(typeof(InputController), "GetAnyDeviceButtonDown")]
    internal static class PvpPromptConfirmPatch
    {
        [HarmonyPrefix]
        static bool Prefix(string buttonName, ref Controller __result)
        {
            PvpMatchEnd.Injecting = false;
            if (buttonName != "Confirm" || !NetManager.IsConnected) return true;
            if (!PvpMatchEnd.PromptActive()) return true;
            // Receiver path: resolve from the relayed choice (Confirm == rematch == 0).
            if (NetManager.PendingPvpChoice == 0)
            {
                NetManager.ConsumePvpChoice();
                __result = ReInput.controllers.Keyboard;
                PvpMatchEnd.Injecting = true;
                return false;
            }
            return true; // otherwise read the local human's real input
        }

        [HarmonyPostfix]
        static void Postfix(string buttonName, Controller __result)
        {
            if (PvpMatchEnd.Injecting) { PvpMatchEnd.Injecting = false; return; }
            if (buttonName != "Confirm" || !NetManager.IsConnected) return;
            if (!PvpMatchEnd.PromptActive()) return;
            if (__result != null) PvpMatchEnd.RelayChoiceOnce(0); // local rematch → relay
        }
    }

    [HarmonyPatch(typeof(InputController), "GetAnyDeviceButtonUp")]
    internal static class PvpPromptCancelPatch
    {
        [HarmonyPrefix]
        static bool Prefix(string buttonName, ref Controller __result)
        {
            PvpMatchEnd.Injecting = false;
            if (buttonName != "Cancel" || !NetManager.IsConnected) return true;
            if (!PvpMatchEnd.PromptActive()) return true;
            if (NetManager.PendingPvpChoice == 1)
            {
                NetManager.ConsumePvpChoice();
                __result = ReInput.controllers.Keyboard;
                PvpMatchEnd.Injecting = true;
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        static void Postfix(string buttonName, Controller __result)
        {
            if (PvpMatchEnd.Injecting) { PvpMatchEnd.Injecting = false; return; }
            if (buttonName != "Cancel" || !NetManager.IsConnected) return;
            if (!PvpMatchEnd.PromptActive()) return;
            if (__result != null) PvpMatchEnd.RelayChoiceOnce(1); // local exit → relay
        }
    }

    // ── Prompt-window input isolation ────────────────────────────────────────
    //
    // The injected match-end choice rides InputController.GetAnyDeviceButtonDown/
    // Up, which MANY UI systems poll (verified via decompile: PauseMenuUI,
    // MinimapFullscreen, ConfigMenu, OptionsMenu, LevelSummary, …). During the
    // prompt window only one of those is a realistic competitor — PauseMenuUI's
    // HandleConfirmInput polls "Confirm" whenever it has focus (MinimapFullscreen
    // polls only "Map"; GameController only "Debug") — and a stolen injected edge
    // deadlocks the match-end flow (the choice is consumed by the wrong reader).
    // Block the pause menu from opening AND from handling Confirm while the
    // prompt is up; that both removes the steal vector and matches vanilla intent
    // (the winner shouldn't pause through their own prompt either).
    [HarmonyPatch(typeof(PauseMenuUI), "TogglePause")]
    internal static class PvpPromptPauseBlockPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            if (NetManager.IsConnected && PvpMatchEnd.PromptActive())
                return false; // no pausing while the rematch/exit prompt is showing
            return true;
        }
    }

    [HarmonyPatch(typeof(PauseMenuUI), "HandleConfirmInput")]
    internal static class PvpPromptPauseConfirmGuardPatch
    {
        [HarmonyPrefix]
        static bool Prefix()
        {
            if (NetManager.IsConnected && PvpMatchEnd.PromptActive())
                return false; // an already-open menu must not consume prompt edges
            return true;
        }
    }
}


