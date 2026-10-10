using System;
using HarmonyLib;

namespace WolMultiplayer
{
    // F2 wave-R3 ROOT FIX — HOP-2 of the diagnosed RED-FROZEN signature
    // (PROGRESS.md "F2 DIAGNOSIS", rawlogs autotest-runs/2026-08-25_12-*).
    //
    // Mechanism: `GameDataManager.gameData` is normally DESERIALIZED from
    // GameData.gd; deserialization fixes `playerData[]` at the FILE's length.
    // Duo-era saves carry length 2 and the ctor sizing
    // (GameData.cs:192 `playerData = new PlayerData[GameController.maxPlayerCount]`)
    // only runs when a NEW GameData is built — so our Awake maxPlayerCount=4
    // write never retro-fits a loaded save. Any wizard with playerID >= 2 then
    // throws IndexOutOfRangeException inside Player.Start()
    // (`GetPlayerData` GameData.cs:385-387 via Player.cs:26845; and/or
    // Outfit.OutfitIsInUse indexing playerData[player.playerID] via EquipOutfit,
    // Player.cs:26919). The aborted Start leaves fsm/health/lowerHUD null →
    // zombie: perpetual Player.FixedUpdate NREs + CameraController storms via
    // unguarded vanilla iterations. SavePlayerData (GameData.cs:283-296) breaks
    // identically once activePlayers is 4-long.
    //
    // Fix law: correct the OWNING CHANNEL — make the shared data structure
    // N-shaped once, idempotently — instead of guarding each consumer. Fresh
    // entries are exactly what `new GameData()` would have created for slots
    // that never existed in the save; loadout identity still arrives per-slot
    // via PlayerConfigSync ownership sync.
    internal static class GameDataSlotPatch
    {
        public static void EnsurePlayerDataCapacity()
        {
            var data = GameDataManager.gameData;
            if (data == null || data.playerData == null) return;
            int need = Network.NetManager.MaxSlots;
            int was = data.playerData.Length;
            if (was >= need) return;

            var resized = new PlayerData[need];
            for (int i = 0; i < need; i++)
            {
                resized[i] = i < was && data.playerData[i] != null
                    ? data.playerData[i]
                    : new PlayerData();
            }
            data.playerData = resized;
            Plugin.Log.LogInfo($"[Sync] playerData resized -> {need} slots " +
                               $"(save file was duo-shaped at {was}; F2 HOP-2 guard)");
        }

        // Runs before EVERY Player.Start on every spawn path (host direct
        // spawn, stream puppets, vanilla panel) — guarantees GetPlayerData/
        // OutfitIsInUse see a valid index even if no Load ran since boot.
        public static void PlayerStartPrefix()
        {
            EnsurePlayerDataCapacity();
        }

        // Covers both game load paths that assign gameData from disk.
        public static void GameDataLoadPostfix()
        {
            EnsurePlayerDataCapacity();
        }

        // ── Boot file-share heal (hub-4 evidence, run 2026-08-25_16-07-23
        //    rawlogs/LogOutput_client3.log L56-90): all mod instances share ONE
        //    profile directory (Goldberg SteamID folder), so simultaneous boot
        //    races GameSettings.gs — the loser throws IOException out of
        //    LoadSettings <- InitializeScene <- GameController.Awake, leaving
        //    gameSettings null; TitleScreen.Start NREs and every later relayed
        //    LoadLevel NREs at the same offset forever (client wedged on
        //    InitialLoad the whole run). Harmony POSTFIXES do not run when the
        //    original throws, so this is a FINALIZER: on any exception, retry
        //    the settings read a bounded number of times (the competing writer
        //    holds the file for milliseconds) and swallow only if we healed.
        public static void LoadSettingsFinalizer(Exception __exception)
        {
            if (__exception == null) return;
            const int MaxRetries = 4;
            for (int attempt = 1; attempt <= MaxRetries; attempt++)
            {
                try
                {
                    System.Threading.Thread.Sleep(75 * attempt);
                    GameDataManager.LoadSettings();
                    if (GameDataManager.gameSettings != null)
                    {
                        Plugin.Log.LogWarning(
                            $"[Sync] LoadSettings healed after boot file-race ({__exception.Message}); retry #{attempt}");
                        return;
                    }
                }
                catch (System.IO.IOException)
                {
                    // file still contended — next attempt
                }
            }
            Plugin.Log.LogError("[Sync] LoadSettings still failing after retries — letting the exception propagate.");
            throw __exception;
        }
    }
}
