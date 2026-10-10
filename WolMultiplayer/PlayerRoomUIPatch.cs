using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace WolMultiplayer
{
    // ── F2-HOTFIX (wave 3): vanilla duo-array UI structures vs networked ids ──
    //
    // Defect CLASS (G6 CLAIM-FAIL evidence, runs autotest-runs/2026-08-25_16-*):
    // PlayerRoomUI hardcodes `playerCount = 2` (decompiled L7) and Initialize
    // (L136-200) sizes ALL FOUR per-player UI families from it — spellBooks,
    // wardrobes, relicChests, loadouts (+ their GameObjects). EIGHT public
    // indexers then address those arrays by [p.playerID] / [givenPlayer.playerID]
    // (OpenSpellBook/Wardrobe/RelicChest/Loadout L202-236,
    // IsUsingSpellBook/Wardrobe/RelicChest/Loadout L238-256). Once F2's HOP-2 fix
    // puts SOUND wizards on slots >= 2 (playerID 2/3), ANY overlap frame throws
    // IndexOutOfRangeException — repeated per physics tick while overlapping:
    //   SpellBookNpc.OnTriggerStay2D L100 -> IsUsingSpellBook(component)
    //   SpellBookNpc.Update            L53  -> IsUsingSpellBook(player)
    // and identically WardrobeNpc (L54/74/85), LoadoutNpc (L40/52/63),
    // MimicNpc (L84/129-131/142). Storms of 9-1138 lines/run were measured, and
    // OnTriggerStay2D aborting before CurrentOverheadPrompt.Initialize means
    // slot>=2 wizards never receive the Interact prompt.
    //
    // FIX LAW (extends the proven GameDataSlotPatch mechanism): correct the
    // OWNING CHANNEL — widen `playerCount` to NetManager.MaxSlots ONCE, before
    // vanilla allocation runs, so vanilla itself allocates and loops N-shaped.
    // Every getter bound by the same field stays self-consistent for free; no
    // consumer guards anywhere. Extra panels reuse the duo anchor layout
    // (i == 0 left half, else right half — L157-177), so simultaneous panels on
    // slots >= 1 overlap cosmetically; mechanically each Activate targets its
    // own index. Idempotent: Awake -> Initialize runs once per instance and
    // CurrentUI caches a single instance; we only ever RAISE the count.
    //
    // OBSERVABILITY: observe-only FINALIZERS on the four IsUsing* methods act
    // as the defect-class tripwire — if ANY member of this class ever throws
    // again (a future fifth UI family, an id beyond MaxSlots, a heal that did
    // not apply), a throttled warning names the array family and the playerID
    // instead of a silent raw-log storm. The exception is rethrown unchanged:
    // zero behavior change, diagnostics only.
    internal static class PlayerRoomUIPatch
    {
        private const float ThrottleSeconds = 5f;
        private static readonly Dictionary<string, float> _nextWarnAt = new Dictionary<string, float>();
        private static bool _healLogged;

        // Runs before PlayerRoomUI.Initialize (private, parameterless — no
        // prefix-parameter name surface; called from Awake, L131-134).
        public static void InitializePrefix(PlayerRoomUI __instance)
        {
            const string FieldName = "playerCount";
            var f = AccessTools.Field(typeof(PlayerRoomUI), FieldName);
            if (f == null)
            {
                Plugin.Log.LogError("[DuoArray] PlayerRoomUI.playerCount field not found — heal not applied.");
                return;
            }
            int was = (int)f.GetValue(__instance);
            int want = Network.NetManager.MaxSlots;
            if (was >= want) return;

            f.SetValue(__instance, want);
            if (_healLogged) return;
            _healLogged = true;
            Plugin.Log.LogInfo(
                $"[DuoArray] PlayerRoomUI extended {was} -> {want} participants " +
                "(spellBooks/wardrobes/relicChests/loadouts; F2-HOTFIX networked-id heal)");
        }

        // ── Observe-only tripwires (exception rethrown; throttled naming warn) ──
        public static void IsUsingSpellBookFinalizer(Player p, Exception __exception)
            => Tripwire("spellBooks", p, __exception);

        public static void IsUsingWardrobeFinalizer(Player p, Exception __exception)
            => Tripwire("wardrobes", p, __exception);

        public static void IsUsingRelicChestFinalizer(Player p, Exception __exception)
            => Tripwire("relicChests", p, __exception);

        public static void IsUsingLoadoutFinalizer(Player p, Exception __exception)
            => Tripwire("loadouts", p, __exception);

        private static void Tripwire(string family, Player p, Exception e)
        {
            if (e == null || !(e is IndexOutOfRangeException)) return;

            float now = Time.unscaledTime;
            float next;
            if (!_nextWarnAt.TryGetValue(family, out next)) next = 0f;
            if (now < next) return;
            _nextWarnAt[family] = now + ThrottleSeconds;

            int id = p != null ? p.playerID : -1;
            Plugin.Log.LogWarning(
                $"[DuoArray] {family}[{id}] threw IndexOutOfRangeException — " +
                "a networked id met an UNEXTENDED vanilla per-player structure " +
                "(PlayerRoomUI heal missing or a new duo-array family appeared); " +
                "storm-throttled every " + ThrottleSeconds + "s");
        }
    }
}
