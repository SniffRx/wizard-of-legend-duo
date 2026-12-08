using System;
using HarmonyLib;
using UnityEngine;

namespace WolMultiplayer.Network
{
    internal static class SessionProgress
    {
        private static GameData? _personal;
        private static GameVars? _personalVars;
        private static byte[]? _pending;
        private static float _nextSend;
        internal static bool GuestActive => _personal != null;
        internal static bool Ready { get; private set; }
        internal static void BeginGuest()
        {
            if (GuestActive || GameDataManager.gameData == null) return;
            var personal = GameDataManager.gameData;
            var session = ProgressCodec.Decode(ProgressCodec.Encode(personal));
            _personal = personal; Ready = false;
            _personalVars = GameDataManager.gameVars;
            GameDataManager.gameData = session;
            GameDataManager.gameVars = new GameVars();
            RefreshUnlocks(session);
            Plugin.Log.LogInfo("[Progress] Guest memory isolated; personal save writes blocked");
        }
        internal static void Receive(byte[] data) { _pending = data; }
        internal static void SendTo(int connection)
        {
            if (!NetManager.IsHost || GameDataManager.gameData == null) return;
            NetManager.SendTo(connection, MsgType.SessionProgress, CaptureHost(), DeliveryMode.ReliableOrdered);
        }
        internal static bool SendHostNow()
        {
            if (!NetManager.IsHost || !NetManager.IsConnected) return false;
            try { NetManager.SendMsg(MsgType.SessionProgress, CaptureHost()); _nextSend = Time.unscaledTime + 1; return true; }
            catch (Exception e) { Plugin.Log.LogError("[Progress] Host snapshot failed: " + e.Message); return false; }
        }
        private static byte[] CaptureHost()
        {
            var data = GameDataManager.gameData;
            bool initialized = true;
            var players = GameController.playerScripts;
            if (players != null) foreach (var player in players)
                if (player != null && (player.skillsDict == null || player.assignedSkills == null || player.inventory == null)) initialized = false;
            if (initialized)
            {
                data.UpdateData();
                if (GameController.activePlayers != null && GameController.activePlayers.Length > 0) data.SavePlayerData();
            }
            return ProgressCodec.Encode(data);
        }
        internal static void Tick()
        {
            if (GuestActive && NetManager.State == ConnectionState.Idle)
            {
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if (!LoadingScreen.loading && (scene == "TitleScreen" || scene == "InitialLoad"))
                {
                    GameDataManager.gameData = _personal;
                    GameDataManager.gameVars = _personalVars!;
                    _personalVars = null;
                    _personal = null; Ready = false; _pending = null;
                    RefreshUnlocks(GameDataManager.gameData!);
                    Plugin.Log.LogInfo("[Progress] Personal guest progress restored without saving session data");
                }
                return;
            }
            if (!NetManager.IsConnected) return;
            if (NetManager.IsHost)
            { if (Time.unscaledTime >= _nextSend) SendHostNow(); return; }
            var pending = _pending; _pending = null;
            if (pending == null) return;
            try
            {
                var incoming = ProgressCodec.Decode(pending);
                if (!GuestActive) BeginGuest();
                var current = GameDataManager.gameData;
                current.tutorialCleared = incoming.tutorialCleared;
                current.chaosSpellsAvailable = incoming.chaosSpellsAvailable;
                current.gameStats = incoming.gameStats;
                current.elementUsage = incoming.elementUsage;
                current.skillDataDictionary = incoming.skillDataDictionary;
                current.npcDataDictionary = incoming.npcDataDictionary;
                current.outfitDataDictionary = incoming.outfitDataDictionary;
                current.platinumWallet = incoming.platinumWallet;
                current.ItemDataDict.Clear(); foreach (var pair in incoming.ItemDataDict) current.ItemDataDict.Add(pair.Key, pair.Value);
                for (int i = 0; i < current.playerData.Length && i < incoming.playerData.Length; i++)
                {
                    var target = current.playerData[i]; var source = incoming.playerData[i];
                    target.name = source.name; target.skills = source.skills; target.signatureSkillIndex = source.signatureSkillIndex;
                    target.outfitName = source.outfitName; target.designatedItemName = source.designatedItemName;
                }
                RefreshUnlocks(current);
                if (!Ready) Plugin.Log.LogInfo("[Progress] Host progression ready; guest loadout uses host unlocks");
                Ready = true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("[Progress] Invalid host progression: " + e.Message);
                NetManager.Disconnect();
            }
        }
        private static void RefreshUnlocks(GameData data)
        {
            data.PullOutfitData();
            var players = GameController.playerScripts;
            if (players == null) return;
            foreach (var player in players)
            {
                if (player == null || player.skillsDict == null) continue;
                foreach (var pair in player.skillsDict)
                {
                    GameData.StoredSkillData skill;
                    bool found = data.skillDataDictionary.TryGetValue(pair.Key, out skill);
                    pair.Value.isUnlocked = found && skill.isUnlocked;
                    pair.Value.signatureUnlocked = found && skill.signatureUnlocked;
                }
            }
        }
        internal static void Disconnected() { _pending = null; Ready = false; _nextSend = 0; }
    }

    [HarmonyPatch(typeof(GameDataManager))]
    internal static class GuestSaveGuard
    {
        [HarmonyPatch("Save")][HarmonyPrefix]
        private static bool SavePrefix() { return !SessionProgress.GuestActive; }
        [HarmonyPatch("Load")][HarmonyPrefix]
        private static bool LoadPrefix() { return !SessionProgress.GuestActive; }
        [HarmonyPatch("LoadChaosData")][HarmonyPrefix]
        private static bool ChaosPrefix() { return !SessionProgress.GuestActive; }
        [HarmonyPatch("ResetAllData")][HarmonyPrefix]
        private static bool ResetPrefix() { return !SessionProgress.GuestActive; }
        [HarmonyPatch("SaveGameVars")][HarmonyPrefix]
        private static bool VarsPrefix() { return !SessionProgress.GuestActive; }
        [HarmonyPatch("LoadGameVars")][HarmonyPrefix]
        private static bool LoadVarsPrefix() { return !SessionProgress.GuestActive; }
    }
}
