using System;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using WolMultiplayer.Network;

namespace WolMultiplayer
{
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        public static ManualLogSource Log = null!;
        internal static ConfigEntry<string> HostIP = null!;
        internal static ConfigEntry<bool> UseUdp = null!;
        internal static ConfigEntry<string> Transport = null!;
        internal static ConfigEntry<string> SteamLobby = null!;
        internal static ConfigEntry<int> MaxPlayers = null!;
        internal static ConfigEntry<float> InputSnapThresholdCfg = null!;
        internal static ConfigEntry<bool> FairnessInputDelay = null!
;
        // Clamped accessor so a hand-edited config can't wedge the session.
        internal static int MaxPlayersValue => UsingSteam ? 2 : Mathf.Clamp(MaxPlayers?.Value ?? 2, 2, 4);
        internal static bool UsingSteam => string.Equals(Transport?.Value, "Steam", StringComparison.OrdinalIgnoreCase);
#if DEBUG
        // Agentic test driver (DEBUG-only — see AutoTest/AutoTestRunner.cs).
        internal static ConfigEntry<string> AutoTestScenario = null!;
        internal static ConfigEntry<string> AutoTestRole = null!;
        internal static ConfigEntry<int> AutoTestExpectedClients = null!;
        internal static ConfigEntry<int> SteamLabPort = null!;
        internal static ConfigEntry<int> SteamLabLag = null!, SteamLabLoss = null!;
        internal static ConfigEntry<int> DebugProxyPort = null!;
        private WolMultiplayer.AutoTest.AutoTestRunner? _autoTest;
#endif
        private Harmony harmony = null!;
        private bool _wasGenerating = false;
        private bool _dropSkillPatched = false;
        private float _lastPingTime;
        private float _lastEnemySend;
        private readonly System.Collections.Generic.List<int> _enemyDeaths = new System.Collections.Generic.List<int>();


        private void Awake()
        {
            Log = Logger;

            // Belt-and-suspenders: resolve the bundled LiteNetLib.dll from our own
            // plugin folder if the runtime can't find it (BepInEx usually does, but
            // this removes any doubt). Then force an early load so the log says
            // unambiguously whether the UDP transport's dependency is available.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveBundledDependency;
            try
            {
                var t = Type.GetType("LiteNetLib.NetManager, LiteNetLib");
                if (t != null) Log.LogInfo($"[Net] LiteNetLib loaded: v{t.Assembly.GetName().Version}");
                else Log.LogWarning("[Net] LiteNetLib type not found (UDP transport will be unavailable)");
            }
            catch (Exception e) { Log.LogError($"[Net] LiteNetLib load FAILED: {e.Message}"); }

            HostIP = Config.Bind("Network", "HostIP", "127.0.0.1",
                "Host IP address to connect to when joining an online game.");
            Transport = Config.Bind("Network", "Transport", "Steam", "Steam = Steam Relay; Direct = existing UDP/TCP diagnostic transport.");
            SteamLobby = Config.Bind("Network", "SteamLobby", "", "Steam lobby ID to join, supplied by your friend or invite.");
            // UDP validated live 2026-08-25 via AutoTest udp-validate (connect ~5.5s,
            // RTT ~25ms loopback, 30s clean soak) -> it is the DEFAULT transport now.
            // TCP remains selectable for fallback/diagnostics; both peers must match.
            UseUdp = Config.Bind("Network", "UseUDP", true,
                "Use the UDP transport (LiteNetLib) instead of TCP. Both peers must " +
                "match. UDP avoids TCP head-of-line blocking and detects dead peers " +
                "(recommended). Set false only for debugging the TCP path.");
            InputSnapThresholdCfg = Config.Bind("Fairness", "OwnSnapThreshold", 1.5f,
                "How far your own wizard may predict (units) before snapping to the host position. Higher = smoother, less authoritative.");
            FairnessInputDelay = Config.Bind("Fairness", "InputDelayEqualization", false,
                "EXPERIMENTAL: buffer remote inputs by the average RTT to equalize latency between players.");
            MaxPlayers = Config.Bind("Network", "MaxPlayers", 2,
                new BepInEx.Configuration.ConfigDescription(
                    "Maximum number of players (host included). 2 = classic duo.",
                    new BepInEx.Configuration.AcceptableValueRange<int>(2, 4)));

            // FOUR-PLAYER ENABLER: widen the game's player array before anything
            // touches it. maxPlayerCount is `static readonly int` (a field, not a
            // const — no JIT folding) and playerScripts is allocated once behind a
            // null guard from this value; setting it here (plugin Awake runs long
            // before any GameController use on the title screen) makes every
            // playerScripts.Length consumer see 4 slots.
            try
            {
                var f = AccessTools.Field(typeof(GameController), "maxPlayerCount");
                f.SetValue(null, MaxPlayersValue);
                Log.LogInfo($"[Net] GameController.maxPlayerCount forced to {MaxPlayersValue}.");
            }
            catch (Exception e)
            {
                Log.LogError($"[Net] Could not raise maxPlayerCount (>2 play will be limited): {e.Message}");
            }
#if DEBUG
            // Inert unless a scenario name is configured; run-autotest.ps1 sets these
            // per instance before launching. Never ship Debug builds to players.
            AutoTestScenario = Config.Bind("AutoTest", "Scenario", "",
                "DEBUG BUILDS ONLY. Name of the built-in agentic test scenario to run " +
                "at boot (e.g. udp-validate). Leave empty for normal play.");
            AutoTestRole = Config.Bind("AutoTest", "Role", "host",
                "DEBUG BUILDS ONLY. This instance's role in the test scenario: host or client.");
            AutoTestExpectedClients = Config.Bind("AutoTest", "ExpectedClients", 2,
                "DEBUG BUILDS ONLY. For connect-N scenarios: how many CLIENTS the host expects.");
            SteamLabPort = Config.Bind("AutoTest", "SteamLabPort", 0, "DEBUG ONLY: native Steam loopback port, not relay. Zero disables.");
            SteamLabLag = Config.Bind("AutoTest", "SteamLabLag", 0, "DEBUG ONLY: simulated one-way send latency in milliseconds.");
            SteamLabLoss = Config.Bind("AutoTest", "SteamLabLoss", 0, "DEBUG ONLY: simulated send packet loss percent.");
            DebugProxyPort = Config.Bind("AutoTest", "UdpProxyPort", 0, "DEBUG ONLY: external packet-chaos relay port.");
            if (!string.IsNullOrEmpty(AutoTestScenario.Value))
            {
                Application.runInBackground = true;
                string saves = Path.Combine(Paths.GameRootPath, "autotest-saves");
                Directory.CreateDirectory(saves);
                AccessTools.Field(typeof(GameDataManager), "basePathStr").SetValue(null, saves + Path.DirectorySeparatorChar);
                Log.LogInfo("[AUTOTEST] Saves isolated in " + saves);
            }
#endif
            harmony = new Harmony(PluginInfo.GUID);
            harmony.PatchAll();
            WolMultiplayer.Devices.AssignedInput.Initialize(Config);
            LevelGenerator.levelGeneratedEventHandlers += OnLevelGenerated;



            Log.LogInfo("WolMultiplayer loaded.");

#if DEBUG
            if (!string.IsNullOrEmpty(AutoTestScenario.Value) && AutoTestScenario.Value.Trim().Length > 0)
            {
                string role = AutoTestRole.Value != null ? AutoTestRole.Value.Trim().ToLowerInvariant() : "host";
                _autoTest = new WolMultiplayer.AutoTest.AutoTestRunner(AutoTestScenario.Value.Trim(), role);
            }
#endif
        }

        // Resolve bundled dependency DLLs (LiteNetLib, our System.Runtime.Serialization
        // net35 stub) from the plugin folder when runtime probing misses them.
        private static Assembly? ResolveBundledDependency(object sender, ResolveEventArgs args)
        {
            string simpleName = new AssemblyName(args.Name).Name;
            if (simpleName != "LiteNetLib" && simpleName != "System.Runtime.Serialization") return null;
            try
            {
                string dir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                string path = Path.Combine(dir, simpleName + ".dll");
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            catch (Exception e) { Log.LogWarning($"[Net] Dependency resolve for {simpleName} failed: {e.Message}"); }
            return null;
        }

        // Fires at the very end of LevelGenerator.Generate — layout, decorations
        // and enemy placement are all final at this point.
        private static void OnLevelGenerated()
        {
            if (!NetManager.IsConnected)
            {
                SpawnSync.Reset();
                return;
            }
            if (NetManager.IsHost)
            {
                SpawnSync.HostGenActive = false;
                var rec = SpawnSync.Recording;
                if (rec != null)
                {
                    rec.TotalEnemyCount = Level.totalEnemyCount;
                    byte[] data = rec.Serialize();
                    // F4 step 3 (WorldReplay): retain the exact bytes being
                    // broadcast so a later mid-level join/rejoin can replay
                    // THIS floor byte-identically.
                    WorldReplay.RetainSpawn(data);
                    NetManager.SendMsg(MsgType.SpawnData, data);
                    Log.LogInfo($"[SpawnSync] SpawnData sent: {rec.Enemies.Count} enemies, " +
                        $"{rec.Props.Count} props, {rec.SurvivalRooms.Count} survival rooms, {data.Length} bytes");
                    SpawnSync.Recording = null;
                }
            }
            else
            {
                SpawnSync.ClientGenActive = false;
                SpawnSync.ClientLevelReady = true;
            }
        }

        // Patches on types whose static initializers need game data (LootManager,
        // Player, SkillDrop — PROGRESS.md rule 3) cannot be applied at Awake: the
        // initializer would throw and kill PatchAll. They are applied here on first
        // connection, when the game is fully loaded.
        private void EnsureDeferredPatches()
        {
            if (_dropSkillPatched || !NetManager.IsConnected) return;
            _dropSkillPatched = true;
            ApplyDeferredPatch("PvP SkillDrop relay/suppress",
                () => harmony.Patch(
                    AccessTools.Method(typeof(ItemSpawner), "SpawnItem"),
                    prefix: new HarmonyMethod(typeof(PvpSkillDropRelayPatch), "SpawnItemPrefix"),
                    postfix: new HarmonyMethod(typeof(PvpSkillDropRelayPatch), "SpawnItemPostfix")));
            ApplyDeferredPatch("PickUpSkill relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Player), "PickUpSkill"),
                    postfix: new HarmonyMethod(typeof(PickupSyncPatch), "PickUpSkillPostfix")));
            ApplyDeferredPatch("SkillDrop.OnInteract client suppress",
                () => harmony.Patch(
                    AccessTools.Method(typeof(SkillDrop), "OnInteract"),
                    prefix: new HarmonyMethod(typeof(PickupSyncPatch), "SkillDropOnInteractPrefix")));
            // ── F3/F8: duo-HUD guard — Player.Hide/Show NRE on slots 2+ and
            // abort scene loads mid-flight (queued consumed, scene never
            // loads). See HudShapePatch header.
            ApplyDeferredPatch("Player.Hide/Show duo-HUD guard",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(Player), "Hide"),
                        prefix: new HarmonyMethod(typeof(HudShapePatch), "HidePrefix"));
                    harmony.Patch(AccessTools.Method(typeof(Player), "Show"),
                        prefix: new HarmonyMethod(typeof(HudShapePatch), "ShowPrefix"));
                });
            ApplyDeferredPatch("Npc ownership routing",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Npc), "Update"),
                    prefix: new HarmonyMethod(typeof(NpcOwnershipPatch), "UpdatePrefix"),
                    postfix: new HarmonyMethod(typeof(NpcOwnershipPatch), "UpdatePostfix")));
            // ── F7 loot/economy result relays (LootEvent 0x18) ─────────────────
            ApplyDeferredPatch("Gold pickup relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Gold), "OnTriggerStay2D"),
                    prefix: new HarmonyMethod(typeof(PickupSyncPatch), "GoldPrefix"),
                    postfix: new HarmonyMethod(typeof(PickupSyncPatch), "GoldPostfix")));
            ApplyDeferredPatch("Platinum pickup relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Platinum), "OnTriggerStay2D"),
                    prefix: new HarmonyMethod(typeof(PickupSyncPatch), "PlatinumPrefix"),
                    postfix: new HarmonyMethod(typeof(PickupSyncPatch), "PlatinumPostfix")));
            ApplyDeferredPatch("Health orb relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(HealthPowerup), "OnTriggerEnter2D"),
                    prefix: new HarmonyMethod(typeof(PickupSyncPatch), "HealthOrbPrefix"),
                    postfix: new HarmonyMethod(typeof(PickupSyncPatch), "HealthOrbPostfix")));
            ApplyDeferredPatch("Item/relic ground-pickup relay",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(ItemDrop), "OnTriggerStay2D"),
                        prefix: new HarmonyMethod(typeof(PickupSyncPatch), "ItemDropActivePrefix"),
                        postfix: new HarmonyMethod(typeof(PickupSyncPatch), "ItemDropStayPostfix"));
                    harmony.Patch(AccessTools.Method(typeof(ItemDrop), "OnInteract"),
                        prefix: new HarmonyMethod(typeof(PickupSyncPatch), "ItemDropActivePrefix"),
                        postfix: new HarmonyMethod(typeof(PickupSyncPatch), "ItemDropInteractPostfix"));
                });
            ApplyDeferredPatch("Store ownership routing",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(SkillStoreItem), "Update"), prefix: new HarmonyMethod(typeof(ShopSync), "UpdatePrefix"));
                    harmony.CreateReversePatcher(AccessTools.Method(typeof(StoreItem), "Start"), new HarmonyMethod(typeof(ShopSync), "RelicBaseStart")).Patch();
                    harmony.Patch(AccessTools.Method(typeof(ItemStoreItem), "Start"), prefix: new HarmonyMethod(typeof(ShopSync), "RelicStartPrefix"));
                    harmony.Patch(AccessTools.PropertyGetter(typeof(StoreItem), "Cost"), prefix: new HarmonyMethod(typeof(ShopSync), "CostPrefix"));
                    harmony.Patch(AccessTools.Method(typeof(StoreItem), "Update"),
                        prefix: new HarmonyMethod(typeof(NpcOwnershipPatch), "StoreUpdatePrefix"),
                        postfix: new HarmonyMethod(typeof(NpcOwnershipPatch), "StoreUpdatePostfix"));
                    var buyPrefix = new HarmonyMethod(typeof(NpcOwnershipPatch), "StoreBuyPrefix");
                    var buyPostfix = new HarmonyMethod(typeof(NpcOwnershipPatch), "StoreBuyPostfix");
                    // Base + every override that does not route through the base
                    // gold path — __0 positional binding keeps one pair reusable.
                    foreach (var t in new System.Type[] {
                        typeof(StoreItem), typeof(ItemStoreItem), typeof(SkillStoreItem),
                        typeof(HealStoreItem), typeof(OutfitStoreItem) })
                    {
                        var m = AccessTools.Method(t, "Buy");
                        if (m == null) { Log.LogWarning($"[Patch] Store Buy missing on {t.Name}"); continue; }
                        harmony.Patch(m, prefix: buyPrefix, postfix: buyPostfix);
                    }
                });
            ApplyDeferredPatch("Banker trade relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(BankerNpc), "TradeGold"),
                    prefix: new HarmonyMethod(typeof(NpcOwnershipPatch), "BankerTradePrefix"),
                    postfix: new HarmonyMethod(typeof(NpcOwnershipPatch), "BankerTradePostfix")));
            ApplyDeferredPatch("Doctor prescription relay",
                () => harmony.Patch(
                    AccessTools.Method(typeof(DoctorNpc), "WritePrescription"),
                    prefix: new HarmonyMethod(typeof(NpcOwnershipPatch), "DoctorPrescriptionPrefix"),
                    postfix: new HarmonyMethod(typeof(NpcOwnershipPatch), "DoctorPrescriptionPostfix")));
            // ── Enemy sync (Enemy/Health touch game-data statics → deferred) ──
            ApplyDeferredPatch("Enemy client damage suppress",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Health), "TakeDamage"),
                    prefix: new HarmonyMethod(typeof(EnemySyncPatch), "TakeDamagePrefix")));
            ApplyDeferredPatch("Enemy client loot suppress",
                () => harmony.Patch(
                    AccessTools.Method(AccessTools.TypeByName("Enemy+EnemyDeadState"), "EnemyDropLoot"),
                    prefix: new HarmonyMethod(typeof(EnemySyncPatch), "DropLootPrefix")));
            ApplyDeferredPatch("Enemy client AI suppress",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Entity), "Update"),
                    prefix: new HarmonyMethod(typeof(EnemySyncPatch), "EntityUpdatePrefix")));
            ApplyDeferredPatch("Client factory spawn suppress",
                () => harmony.Patch(
                    AccessTools.Method(typeof(EnemyFactory), "Update"),
                    prefix: new HarmonyMethod(typeof(EnemySyncPatch), "FactoryUpdatePrefix")));
            ApplyDeferredPatch("Survival room host-authoritative clear",
                () => harmony.Patch(
                    AccessTools.Method(typeof(SurvivalRoom), "CheckSpawners"),
                    postfix: new HarmonyMethod(typeof(SurvivalRoomSync), "CheckSpawnersPostfix")));
            ApplyDeferredPatch("Authoritative player life and room barriers", () => {
                harmony.Patch(AccessTools.Method(typeof(Health), "TakeDamage"), prefix: new HarmonyMethod(typeof(CombatSync), "DamagePrefix"));
                harmony.Patch(AccessTools.Method(typeof(FSM), "ChangeState"), prefix: new HarmonyMethod(typeof(CombatSync), "StatePrefix"));
                harmony.Patch(AccessTools.Method(typeof(Attack), "CheckCollision"), prefix: new HarmonyMethod(typeof(CombatSync), "SpikeCollisionPrefix"));
                harmony.Patch(AccessTools.Method(typeof(Ghost.MoveOnState), "OnEnter"), prefix: new HarmonyMethod(typeof(CombatSync), "GhostMoveOnPrefix"));
                harmony.Patch(AccessTools.Method(typeof(SoulPowerup), "OnTriggerStay2D"), prefix: new HarmonyMethod(typeof(CombatSync), "SoulPickupPrefix"));
                harmony.Patch(AccessTools.Method(typeof(TreasureChest), "Start"), prefix: new HarmonyMethod(typeof(WorldRewardSync), "ChestStartPrefix"));
                harmony.Patch(AccessTools.Method(typeof(Health), "TakeDamage"), prefix: new HarmonyMethod(typeof(WorldRewardSync), "ChestDamagePrefix"));
                harmony.Patch(AccessTools.Method(typeof(LootManager), "DropLoot"), prefix: new HarmonyMethod(typeof(WorldRewardSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(ItemDrop), "OnInteract"), prefix: new HarmonyMethod(typeof(WorldRewardSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(ItemDrop), "OnTriggerStay2D"), prefix: new HarmonyMethod(typeof(WorldRewardSync), "ItemStayPrefix"));
                harmony.Patch(AccessTools.Method(typeof(BossRoomEventHandler), "OnTriggerEnter2D"), prefix: new HarmonyMethod(typeof(BossStageSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(BossRoomEventHandler), "Update"), prefix: new HarmonyMethod(typeof(BossStageSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(SurvivalRoom), "Update"), prefix: new HarmonyMethod(typeof(RoomStateSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(SurvivalRoom), "OnTriggerEnter2D"), prefix: new HarmonyMethod(typeof(RoomStateSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(SurvivalRoom), "Activate"), prefix: new HarmonyMethod(typeof(RoomStateSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(SurvivalRoom), "Disable"), prefix: new HarmonyMethod(typeof(RoomStateSync), "DisablePrefix"));
                harmony.Patch(AccessTools.Method(typeof(FloorSpike), "Update"), prefix: new HarmonyMethod(typeof(RoomStateSync), "HostOnlyPrefix"));
                harmony.Patch(AccessTools.Method(typeof(FloorSpike), "OnTriggerEnter2D"), prefix: new HarmonyMethod(typeof(RoomStateSync), "HostOnlyPrefix"));
            });
            // ── F2: root duo-cap replacement (Player touches game-data statics
            //    → deferred like every patch above) ──
            ApplyDeferredPatch("UpdateActivePlayers generalization (root duo cap)",
                () => harmony.Patch(
                    AccessTools.Method(typeof(Player), "UpdateActivePlayers"),
                    prefix: new HarmonyMethod(typeof(PlayerActiveSetPatch), "UpdateActivePlayersPrefix")));
            ApplyDeferredPatch("Preserve shared wallets across player spawning",
                () => harmony.Patch(AccessTools.Method(typeof(Player), "Start"),
                    prefix: new HarmonyMethod(typeof(SessionEconomy), "PlayerStartPrefix"),
                    postfix: new HarmonyMethod(typeof(SessionEconomy), "PlayerStartPostfix")));
            // ── F4: relay-load phase-2 NRE wedge guards (root-caused 2026-08-25;
            //    GameController touches game-data statics → deferred like every
            //    patch above). Full chain documented in LoadLevelSafetyPatch header.
            //    Third site (F2 wave-R3): GetPlayerPositionAverage — the
            //    CameraController.Update storm's remaining unguarded iteration.
            ApplyDeferredPatch("Load-level phase-2 NRE guards",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(GameController), "PauseAllPlayers"),
                        prefix: new HarmonyMethod(typeof(LoadLevelSafetyPatch), "PauseAllPlayersPrefix"));
                    harmony.Patch(AccessTools.Method(typeof(GameController), "GetAlivePlayerCount"),
                        prefix: new HarmonyMethod(typeof(LoadLevelSafetyPatch), "GetAlivePlayerCountPrefix"));
                    harmony.Patch(AccessTools.Method(typeof(GameController), "GetPlayerPositionAverage"),
                        prefix: new HarmonyMethod(typeof(LoadLevelSafetyPatch), "GetPlayerPositionAveragePrefix"));
                    harmony.Patch(AccessTools.Method(typeof(GameController), "PlayerIsDead"),
                        prefix: new HarmonyMethod(typeof(LoadLevelSafetyPatch), "PlayerIsDeadPrefix"));
                });
            // ── F2 wave-R3 (HOP-2): duo-sized save data zombies. gameData is
            //    deserialized from GameData.gd at the FILE's playerData length
            //    (2); any slot>=2 wizard then IOoEs inside Player.Start
            //    (GetPlayerData / OutfitIsInUse) and spawns as a half-init
            //    zombie. Resize to MaxSlots on every load path AND before
            //    every Player.Start (belt+braces; both types deferred).
            ApplyDeferredPatch("Four-player save-data capacity guard",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(Player), "Start"),
                        prefix: new HarmonyMethod(typeof(GameDataSlotPatch), "PlayerStartPrefix"));
                    var load = AccessTools.Method(typeof(GameDataManager), "Load");
                    if (load != null)
                        harmony.Patch(load,
                            postfix: new HarmonyMethod(typeof(GameDataSlotPatch), "GameDataLoadPostfix"));
                    var loadChaos = AccessTools.Method(typeof(GameDataManager), "LoadChaosData");
                    if (loadChaos != null)
                        harmony.Patch(loadChaos,
                            postfix: new HarmonyMethod(typeof(GameDataSlotPatch), "GameDataLoadPostfix"));
                    harmony.Patch(AccessTools.Method(typeof(GameDataManager), "LoadSettings"),
                        finalizer: new HarmonyMethod(typeof(GameDataSlotPatch), "LoadSettingsFinalizer"));
                });
            // ── F2-HOTFIX (wave 3): vanilla duo-array UI structures vs networked
            //    ids. PlayerRoomUI.playerCount=2 sizes spellBooks/wardrobes/
            //    relicChests/loadouts; slots>=2 overlap frames threw IOoE storms
            //    through SpellBookNpc/WardrobeNpc/LoadoutNpc/MimicNpc and aborted
            //    the Interact prompt (G6 CLAIM-FAIL). Heal = widen playerCount
            //    BEFORE vanilla allocation (GameDataSlotPatch resize law); the
            //    four IsUsing* finalizers are observe-only class tripwires.
            //    Gameplay type -> deferred like every patch above.
            ApplyDeferredPatch("PlayerRoomUI duo-array participant heal",
                () => {
                    harmony.Patch(AccessTools.Method(typeof(PlayerRoomUI), "Initialize"),
                        prefix: new HarmonyMethod(typeof(PlayerRoomUIPatch), "InitializePrefix"));
                    harmony.Patch(AccessTools.Method(typeof(PlayerRoomUI), "IsUsingSpellBook"),
                        finalizer: new HarmonyMethod(typeof(PlayerRoomUIPatch), "IsUsingSpellBookFinalizer"));
                    harmony.Patch(AccessTools.Method(typeof(PlayerRoomUI), "IsUsingWardrobe"),
                        finalizer: new HarmonyMethod(typeof(PlayerRoomUIPatch), "IsUsingWardrobeFinalizer"));
                    harmony.Patch(AccessTools.Method(typeof(PlayerRoomUI), "IsUsingRelicChest"),
                        finalizer: new HarmonyMethod(typeof(PlayerRoomUIPatch), "IsUsingRelicChestFinalizer"));
                    harmony.Patch(AccessTools.Method(typeof(PlayerRoomUI), "IsUsingLoadout"),
                        finalizer: new HarmonyMethod(typeof(PlayerRoomUIPatch), "IsUsingLoadoutFinalizer"));
                });
        }

        private static void ApplyDeferredPatch(string name, System.Action apply)
        {
            try
            {
                apply();
                Log.LogInfo($"[Patch] Deferred patch applied: {name}");
            }
            catch (System.Exception e)
            {
                Log.LogError($"[Patch] Deferred patch FAILED: {name}: {e.Message}");
            }
        }

        private void LateUpdate()
        {
            NetManager.PollTransport();
            SessionProgress.Tick();
            SteamInvites.Tick();
            WolMultiplayer.Devices.AssignedInput.Tick();
            WolMultiplayer.UI.SessionPanel.Tick();
            TitleScreenPatch.Tick();
            WolMultiplayer.UI.DuoCursor.Tick();
#if DEBUG
            if (_autoTest != null) _autoTest.Tick();
#endif
            PlayerStateSync.HostSend(); // Ack only input simulated during the preceding frame.
            InputCapture.FlushAndSend();
            NetManager.FlushRemoteInput();
            // Host: retry direct spawns for connected slots >= 2 (F2). Lives on
            // this pump — the panel-Update hook dies once slot 1's panel
            // deactivates itself (P2JoinPatch.TickDirectSpawns doc).
            P2JoinPatch.TickDirectSpawns();
            EnsureDeferredPatches();

            // ── Liveness: total inbound silence = dead link (TCP can't detect
            // cable-pull/power-loss on its own). Runs before the ping so a dead
            // session tears down instead of probing it further. ────────────────
            NetManager.CheckLiveness();
            WolMultiplayer.Devices.AssignedInput.EndFrame();

            // Latency probe: ping the peer twice a second (RTT shown in the HUD).
            if (NetManager.IsConnected && Time.unscaledTime - _lastPingTime >= 0.5f)
            {
                _lastPingTime = Time.unscaledTime;
                NetManager.SendPing();
            }

            // ── Host: stream authoritative player state every frame ───────────
            BossStageSync.Tick();
            WorldRewardSync.Tick();
            RoomStateSync.Tick();

            // ── Host: stream enemy snapshots + death events at ~20Hz ──────────
            if (NetManager.IsHost && Time.unscaledTime - _lastEnemySend >= 0.05f)
            {
                _lastEnemySend = Time.unscaledTime;
                // Deaths first (reliable), so the client kills before it stops
                // getting snapshots for that id.
                EnemyStateSync.HostCollectDeaths(_enemyDeaths);
                foreach (int id in _enemyDeaths)
                    NetManager.SendMsg(MsgType.EnemyDied, System.BitConverter.GetBytes(id));
                var enemyData = EnemyStateSync.HostSerialize();
                if (enemyData != null) NetManager.SendMsg(MsgType.EnemyState, enemyData);
            }

            // ── Both sides: loadout ownership sync (send own, reconcile remote) ─

            // ── Both roles: loot/economy RESULT events (F7). World pickups are
            // relayed h→c, owner-executed store/NPC flows flow back c→h, so the
            // pump is deliberately symmetric (unlike the client-only streams
            // below). Retries first so a just-materialized receiver applies a
            // held event before newer traffic. ────────────────────────────────
            if (NetManager.IsConnected)
            {
                PickupSyncPatch.PumpRetries();
                byte[]? lootEvent;
                while ((lootEvent = NetManager.DequeueLootEvent()) != null)
                    PickupSyncPatch.ClientApply(lootEvent);
                if (NetManager.DroppedUnexpectedly) PickupSyncPatch.Reset();
            }
            PlayerConfigSync.Update();
            ShopSync.Tick();
            SessionEconomy.Tick();

            // ── Client: apply latest player state / pvp mode from host ────────
            if (NetManager.IsConnected && !NetManager.IsHost)
            {
                if (NetManager.PendingPvpMode != null)
                    PvpModePatch.ClientApply(NetManager.ConsumePendingPvpMode());
                if (NetManager.PendingPlayerState != null && NetManager.PendingSceneName == null
                    && !LoadingScreen.loading)
                    PlayerStateSync.ClientApply(NetManager.ConsumePendingPlayerState());
                PlayerStateSync.ClientTick();

                byte[]? drop;
                while ((drop = NetManager.DequeuePvpSkillDrop()) != null)
                    PvpSkillDropRelayPatch.ClientApply(drop);

                byte[]? pickup;
                while ((pickup = NetManager.DequeueSkillPickup()) != null)
                    PickupSyncPatch.ApplySkillPickup(pickup);

                // ── Enemy sync: spawns first (so ids exist), then deaths, then
                // snapshots, then interpolate/extrapolate. ──────────────────────
                byte[]? enemySpawn;
                while ((enemySpawn = NetManager.DequeueEnemySpawn()) != null)
                    EnemyStateSync.ClientApplySpawn(enemySpawn);
                while (NetManager.TryDequeueSurvivalCleared(out int clearedOrder))
                    SurvivalRoomSync.ClientMarkCleared(clearedOrder);
                while (NetManager.TryDequeueEnemyDied(out int deadId))
                    EnemyStateSync.ClientKill(deadId);
                byte[]? enemyData;
                while ((enemyData = NetManager.DequeueEnemyState()) != null)
                    EnemyStateSync.ClientReceive(enemyData);
                EnemyStateSync.ClientInterpolate();

                // Host relayed its authoritative match-end ResetStage(full) — run it
                // on the client (relay-driven, so PvpResetPatch lets it through). The
                // client's OWN MatchOver ResetStage/LoadLevel were suppressed; this +
                // the RoomTransition relay (for exit) are how the client mirrors.
                // Host relayed its authoritative match-end ResetStage(full) — run it
                // on the client (relay-driven, so PvpResetPatch lets it through). The
                // client's OWN MatchOver ResetStage/LoadLevel were suppressed; this +
                // the RoomTransition relay (for exit) are how the client mirrors.
                if (NetManager.PendingPvpReset)
                {
                    NetManager.ConsumePvpReset();
                    var ctrl = UnityEngine.Object.FindObjectOfType<PvpController>();
                    if (ctrl != null)
                    {
                        PvpMatchEnd.RelayDrivenReset = true;
                        try { AccessTools.Method(typeof(PvpController), "ResetStage")
                                  .Invoke(ctrl, new object[] { true }); }
                        catch (System.Exception e) { Log.LogError($"[Pvp] client ResetStage failed: {e.Message}"); }
                        finally { PvpMatchEnd.RelayDrivenReset = false; }
                        Log.LogInfo("[Pvp] client ResetStage(full) applied from relay");
                    }
                }
            }

            // Clear the once-per-prompt relay guard when no prompt is showing
            // (either instance can be the decider).
            if (NetManager.IsConnected && !PvpMatchEnd.PromptActive())
                PvpMatchEnd.ResetPromptGuards();

            if (NetManager.DroppedUnexpectedly)
            {
                NetManager.ClearDropFlag();
                _wasGenerating = false;
                Log.LogWarning("[Net] Connection dropped — returning to title screen.");
                GameUI.BroadcastNoticeMessage("Connection lost.");
                GameController.LoadLevel("TitleScreen");
            }

            // ── Host: serve join-time world replay to newly-slotted peers ─────
            // (F4 steps 2+3, WorldReplay) — supersedes the old biome-only queue:
            // every granted slot gets its biome order immediately; peers who
            // missed the current floor's generation broadcasts (mid-level joins
            // + reconnects) additionally get the retained layout/spawn/terrain
            // snapshots and the scene relay so they land as full participants.
            if (NetManager.IsHost)
            {
                WorldReplay.HostPump();
            }

            // ── Client: apply received BiomeOrder ─────────────────────────────
            if (!NetManager.IsHost && NetManager.PendingBiomeOrder != null)
            {
                string order = NetManager.PendingBiomeOrder;
                NetManager.ConsumePendingBiomeOrder();
                string[] biomes = order.Split(',');
                GameController.levelNameList.Clear();
                foreach (string b in biomes) GameController.levelNameList.Add(b);
                Log.LogInfo($"[Sync] BiomeOrder applied: {order}");
                // The suppressed NextLevelName setter would normally refresh the
                // loading-screen progress board — do it here instead.
                try
                {
                    var ls = GameController.loadingScreen;
                    var board = ls != null
                        ? Traverse.Create(ls).Field("gameProgressBoard").GetValue()
                        : null;
                    if (board != null)
                        Traverse.Create(board).Method("InitializeTierOrders").GetValue();
                }
                catch (System.Exception e)
                {
                    Log.LogWarning($"[Sync] Progress board refresh failed: {e.Message}");
                }
            }

            // ── Host: detect generation complete → send LayoutData ────────────
            if (NetManager.IsConnected && NetManager.IsHost)
            {
                bool nowGenerating = LayoutGenerator.isGenerating;
                if (_wasGenerating && !nowGenerating)
                {
                    var recordings = LayoutReplay.GetRecordings();
                    if (recordings.Count > 0)
                    {
                        byte[] data = LayoutSerializer.Serialize(recordings);
                        // F4 step 3 (WorldReplay): retain the exact bytes being
                        // broadcast so a later mid-level join/rejoin can replay
                        // THIS floor byte-identically.
                        WorldReplay.RetainLayout(data);
                        NetManager.SendMsg(MsgType.LayoutData, data);
                        Log.LogInfo($"[LayoutSync] LayoutData sent: {recordings.Count} records, {data.Length} bytes");
                        LayoutReplay.ClearRecordings();
                    }
                }
                _wasGenerating = nowGenerating;
            }
            else
            {
                _wasGenerating = false;
            }

            // ── Client: apply enemy/prop spawn data once the level is ready ───
            if (!NetManager.IsHost && NetManager.PendingSpawnData != null && SpawnSync.ClientLevelReady)
            {
                SpawnSync.ClientLevelReady = false;
                byte[] raw = NetManager.ConsumePendingSpawnData();
                try
                {
                    SpawnApplier.Apply(SpawnData.Deserialize(raw));
                }
                catch (System.Exception e)
                {
                    Log.LogError($"[SpawnSync] Apply failed: {e}");
                }
            }

            // ── Client: load scene relayed from host ──────────────────────────
            // Gated by ClientRelayLoad so ClientLoadGatePatch lets this (and only
            // this) client scene load through — client-initiated loads are suppressed.
            if (!NetManager.IsHost && NetManager.PendingSceneName != null && SessionProgress.Ready)
            {
                string scene = NetManager.PendingSceneName;
                NetManager.ConsumePendingScene();
                Log.LogInfo($"[Sync] Loading scene from host: {scene}");
                PvpMatchEnd.ClientRelayLoad = true;
                try { GameController.LoadLevel(scene); }
                finally { PvpMatchEnd.ClientRelayLoad = false; }
            }
        }

        // In-game connection HUD: WoL-styled panel with the game's pixel font, a
        // signal-strength icon (or colored dot fallback) and role + latency.
        // Top-right corner, only while a session is active.
        private void OnGUI()
        {
            WolMultiplayer.Devices.AssignedInput.Draw();
            if (WolMultiplayer.Devices.AssignedInput.PanelOpen) return;
            if (TitleScreenPatch.Draw()) return;
            WolMultiplayer.UI.SessionPanel.Draw();
        }

        private void OnDestroy()
        {
            WolMultiplayer.Devices.AssignedInput.Shutdown();
            SteamInvites.Shutdown();
            NetManager.OrderlyExit(); // announce deliberate quit BEFORE teardown (teardown grace)
            NetManager.Disconnect();
            harmony.UnpatchSelf();
        }
        private void OnApplicationFocus(bool focused) { WolMultiplayer.Devices.AssignedInput.Focus(focused); }
    }

    internal static class PluginInfo
    {
        public const string GUID = "dev.wol.multiplayer";
        public const string Name = "Wol Multiplayer";
        public const string Version = "1.3.6";
    }
}



