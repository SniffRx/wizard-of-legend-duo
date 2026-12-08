using System;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    // Reuse the game's existing callback pump. A second SDK in Unity would consume its callbacks.
    internal static class SteamInvites
    {
        private static Callback<GameLobbyJoinRequested_t>? _lobby;
        private static Callback<GameRichPresenceJoinRequested_t>? _presence;
        private static bool _commandLineRead;
        private static string _pending = "";
        private static string _presenceLobby = "";
        internal static string Message = "";
        private static bool Ready()
        {
            var type = AccessTools.TypeByName("SteamManager");
            var instance = type != null ? AccessTools.Field(type, "s_instance")?.GetValue(null) : null;
            return instance != null && (bool)AccessTools.Field(type!, "m_bInitialized").GetValue(instance);
        }
        internal static void Invite()
        {
            ulong lobby;
            if (!Ready() || !ulong.TryParse(SteamTransport.LobbyId, out lobby))
            { Message = "Steam is not ready. Share Copy ID instead."; return; }
            if (!SteamUtils.IsOverlayEnabled())
            { Message = "Enable Steam Overlay for this game, or share Copy ID."; Plugin.Log.LogWarning("[Invite] Game overlay unavailable"); return; }
            // Overlay calls must originate in the rendered game, not its headless helper.
            SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(lobby));
            Message = "Choose your friend in Steam Overlay.";
            Plugin.Log.LogInfo("[Invite] Opened invite dialog in game process");
        }
        internal static void Queue(string lobby)
        {
            ulong id;
            if (ulong.TryParse(lobby, out id) && new CSteamID(id).IsLobby())
            {
                if (lobby == SteamTransport.LobbyId && NetManager.State != ConnectionState.Idle) return;
                _pending = lobby;
                Message = NetManager.State == ConnectionState.Idle ? "Steam invite received. Connecting..." : "Leave this lobby to accept the new invite.";
                Plugin.Log.LogInfo("[Invite] Valid lobby join request queued");
            }
        }
        internal static void Tick()
        {
            if (!Plugin.UsingSteam) return;
            if (!_commandLineRead)
            {
                _commandLineRead = true;
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i + 1 < args.Length; i++) if (args[i] == "+connect_lobby") Queue(args[i + 1]);
            }
            if (_lobby == null)
            {
                if (Ready())
                {
                    _lobby = Callback<GameLobbyJoinRequested_t>.Create(t => Queue(t.m_steamIDLobby.m_SteamID.ToString()));
                    _presence = Callback<GameRichPresenceJoinRequested_t>.Create(t =>
                    {
                        string[] words = t.m_rgchConnect.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (words.Length == 2 && words[0] == "+connect_lobby") Queue(words[1]);
                    });
                    Plugin.Log.LogInfo("[Invite] Game Steam callbacks registered");
                }
            }
            if (_lobby != null && _presenceLobby != SteamTransport.LobbyId)
            {
                _presenceLobby = SteamTransport.LobbyId;
                SteamFriends.SetRichPresence("connect", _presenceLobby.Length > 0 ? "+connect_lobby " + _presenceLobby : null);
                Message = "";
            }
            if (_pending.Length > 0 && NetManager.State == ConnectionState.Idle
                && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "TitleScreen" && !LoadingScreen.loading)
            {
                string lobby = _pending; _pending = "";
                Plugin.SteamLobby.Value = lobby;
                NetManager.StartClient(lobby);
                TitleScreenPatch.ShowConnectionPanel();
            }
        }
        internal static void Shutdown() { _lobby?.Unregister(); _presence?.Unregister(); _lobby = null; _presence = null; }
    }
}
