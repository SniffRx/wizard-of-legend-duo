#if DEBUG
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── F4 robustness-suite shared support (DEBUG BUILDS ONLY) ───────────────
    //
    // New-files-only lane (F4-AUTHOR wave): everything here is scenario-side
    // instrumentation. Zero product edits — the seams used are the ones the
    // production code already exposes:
    //
    //   F4Patches       — shared Harmony id + apply/unpatch bookkeeping
    //   F4Notices       — captures GameUI.BroadcastNoticeMessage strings
    //                     (the player-facing feedback channel F4 must prove)
    //   F4RejectSpy     — records host-side SendTo(Reject, reason) emissions
    //   F4HelloCorruptor— replaces the client's Hello with a wrong protocol
    //                     version so the REAL handshake mismatch path runs e2e
    //   F4HardDrop      — kills the local transport as hostilely as the active
    //                     transport allows (TCP: RST via Socket.Abort; UDP:
    //                     silent Stop → remote liveness watchdog)
    //   F4HostBootstrapper — the proven coop-move-smoke host bootstrap (real
    //                     title-menu start + real P1 panel join), factored so
    //                     three families share one implementation
    //   F4Mesh          — the standard join predicate shared by every family
    //
    // net35 discipline: no Span<T>, no tuples, no IReadOnlyList<T>, classic
    // using blocks, single-arg Monitor.Enter pattern, explicit casts only.
    internal static class F4Patches
    {
        internal const string Id = "dev.wol.multiplayer.autotest.f4";

        private static Harmony? _harmony;
        internal static Harmony Harmony => _harmony ?? (_harmony = new Harmony(Id));

        // Remove every patch this lane applied. Called from each scenario's
        // Finish path so a quit never leaks instrumentation into the next run.
        // SCOPED DISPOSAL: this HarmonyX surface has no usable per-id instance
        // UnpatchAll (the legacy overload is [Obsolete(error)] -> CS0619, and
        // the remaining static UnpatchAll() strips EVERY patch in the process).
        // UnpatchSelf() unpatches exactly the patches owned by OUR scenario-
        // local id — the same disposal pattern Plugin.cs uses for its own
        // harmony instance — so production patches are never touched.
        internal static void UnpatchAll()
        {
            if (_harmony == null) return;
            _harmony.UnpatchSelf();
            _harmony = null;
        }
    }

    // Captures every player-facing notice string. The Reject handler fires on
    // the transport's NET thread, and the drop handler on the main thread —
    // so the record is lock-guarded with the single-arg Monitor pattern.
    internal static class F4Notices
    {
        private static readonly object Gate = new object();
        private static readonly List<string> Messages = new List<string>();
        private static bool _applied;

        internal static void Apply()
        {
            if (_applied) return;
            var target = AccessTools.Method(typeof(GameUI), "BroadcastNoticeMessage");
            F4Patches.Harmony.Patch(target,
                postfix: new HarmonyMethod(typeof(F4Notices), "BroadcastPostfix"));
            _applied = true;
        }

        // Postfix binding — parameter names MUST match the compiled game names
        // exactly (decompiled GameUI.cs:329). A name drift throws at patch time,
        // which surfaces loudly instead of silently capturing nothing.
        private static void BroadcastPostfix(string givenMsg, float givenTime)
        {
            MonitorEnter();
            try { Messages.Add(givenMsg ?? ""); }
            finally { MonitorExit(); }
            Plugin.Log.LogInfo($"[AUTOTEST] notice captured: \"{givenMsg}\" (t={givenTime:F1}s)");
        }

        internal static bool ContainsSub(string needle)
        {
            MonitorEnter();
            try
            {
                for (int i = 0; i < Messages.Count; i++)
                    if (Messages[i].IndexOf(needle, System.StringComparison.Ordinal) >= 0) return true;
                return false;
            }
            finally { MonitorExit(); }
        }

        internal static string Describe()
        {
            MonitorEnter();
            try
            {
                if (Messages.Count == 0) return "no notices captured";
                return "notices=[" + string.Join(" | ", Messages.ToArray()) + "]";
            }
            finally { MonitorExit(); }
        }

        private static void MonitorEnter() { System.Threading.Monitor.Enter(Gate); }
        private static void MonitorExit() { System.Threading.Monitor.Exit(Gate); }
    }

    // Host side: records every Reject the session emits via SendTo. This is
    // the authoritative in-process observable for "the handshake rejected
    // cleanly with reason X" (the log line alone is grep-only evidence).
    internal static class F4RejectSpy
    {
        private static readonly object Gate = new object();
        private static readonly List<byte> Reasons = new List<byte>();
        private static bool _applied;

        internal static void Apply()
        {
            if (_applied) return;
            var target = AccessTools.Method(typeof(NetManager), nameof(NetManager.SendTo));
            F4Patches.Harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(F4RejectSpy), "SendToPrefix"));
            _applied = true;
        }

        // Prefix binding — parameter names match NetManager.SendTo exactly
        // (connId/type/data/delivery, NetManager.cs).
        private static void SendToPrefix(int connId, MsgType type, byte[] data, DeliveryMode delivery)
        {
            if (type != MsgType.Reject) return;
            byte reason = data != null && data.Length > 0 ? data[0] : (byte)0xFF;
            lock (Gate) Reasons.Add(reason);
            Plugin.Log.LogInfo($"[AUTOTEST] reject spy: connId={connId} reason={reason} delivery={delivery}");
        }

        internal static bool SawReason(byte reason)
        {
            lock (Gate)
            {
                for (int i = 0; i < Reasons.Count; i++) if (Reasons[i] == reason) return true;
                return false;
            }
        }

        internal static int Count
        {
            get { lock (Gate) return Reasons.Count; }
        }
    }

    // Client side: swaps the outgoing Hello's protocol version for a WRONG one
    // while active. Everything downstream is untouched production behavior:
    // real client transport dial, real host Hello validation, real Reject
    // (reason=version), real client notice + clean disconnect.
    internal static class F4HelloCorruptor
    {
        private static bool _applied;
        private static int _sent;

        /// <summary>Deliberately-wrong version: far from ProtocolVersion both
        /// directions so an accidental equality can never occur.</summary>
        internal static ushort WrongVersion
        {
            get { return (ushort)(NetManager.ProtocolVersion ^ 0x5A5A); }
        }

        internal static int SentCount { get { return System.Threading.Interlocked.CompareExchange(ref _sent, 0, 0); } }

        internal static void Apply()
        {
            if (_applied) return;
            var target = AccessTools.Method(typeof(NetManager), "SendHello");
            F4Patches.Harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(F4HelloCorruptor), "SendHelloPrefix"));
            _applied = true;
            Plugin.Log.LogInfo($"[AUTOTEST] hello corruptor ACTIVE (will claim v{WrongVersion} vs ours v{NetManager.ProtocolVersion})");
        }

        internal static void Remove()
        {
            if (!_applied) return;
            var target = AccessTools.Method(typeof(NetManager), "SendHello");
            F4Patches.Harmony.Unpatch(target, HarmonyPatchType.Prefix, F4Patches.Id);
            _applied = false;
            Plugin.Log.LogInfo("[AUTOTEST] hello corruptor REMOVED — subsequent dials are honest");
        }

        // No parameters to mirror: NetManager.SendHello() takes none. Returning
        // false skips the original; we send the crafted Hello ourselves through
        // the SAME SendMsg gate the original uses (Hello bypasses IsConnected —
        // it IS the join request). Never throws into the patch chain.
        private static bool SendHelloPrefix()
        {
            try
            {
                byte[] payload;
                using (var ms = new System.IO.MemoryStream())
                using (var w = new System.IO.BinaryWriter(ms))
                {
                    w.Write(WrongVersion);
                    w.Write(PluginInfo.Version);
                    w.Flush();
                    payload = ms.ToArray();
                }
                NetManager.SendMsg(MsgType.Hello, payload);
                System.Threading.Interlocked.Increment(ref _sent);
                Plugin.Log.LogInfo($"[AUTOTEST] corrupt hello sent (claimed v{WrongVersion})");
            }
            catch (System.Exception e)
            {
                CoverageProbe.Hit("F4.hs.corrupt-send-fault");
                Plugin.Log.LogError($"[AUTOTEST] hello corruptor failed ({e.Message}) — letting the ORIGINAL hello through");
                return true; // degrade to a valid join rather than fake success
            }
            return false;
        }
    }

    // Kills THIS instance's transport as hostilely as the medium allows, so
    // the peer experiences what production experiences when a client dies:
    //   TCP : SO_LINGER {on, 0} + Close on the underlying connection socket
    //         → abortive release (RST, no FIN, no bye) — the host read loop
    //         errors out as an unexpected drop.
    //   UDP : plain Stop() → silence. LiteNetLib has no RST; the HOST-side
    //         5s application liveness watchdog is the production detector and
    //         is exactly what the recovery scenario then proves.
    // Returns a human-readable mechanism descriptor for the evidence trail.
    internal static class F4HardDrop
    {
        internal static string Execute()
        {
            var field = AccessTools.Field(typeof(NetManager), "_transport");
            var transport = field != null ? field.GetValue(null) as ITransport : null;
            if (transport == null) return "no-transport";

            string mechanism;
            var tcp = transport as TcpTransport;
            if (tcp != null && TryAbortClientSocket(tcp)) mechanism = "tcp-rst(linger0-close)";
            else mechanism = transport is SteamTransport ? "steam-bridge-stop" : tcp != null ? "tcp-graceful-stop(RST failed)" : "udp-silent-stop";
            transport.Stop();
            Plugin.Log.LogInfo($"[AUTOTEST] hard drop executed: {mechanism}");
            return mechanism;
        }

        // Reflection chain into TcpTransport._clientPeer (private field of a
        // private nested class) → TcpPeer.Client (TcpClient) → .Client socket.
        // Any miss degrades gracefully to the graceful-stop path above.
        private static bool TryAbortClientSocket(TcpTransport tcp)
        {
            try
            {
                var peerField = typeof(TcpTransport).GetField("_clientPeer",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (peerField == null) return false;
                var peer = peerField.GetValue(tcp);
                if (peer == null) return false;
                var peerType = peer.GetType(); // private nested TcpPeer
                var clientField = peerType.GetField("Client",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (clientField == null) return false;
                var tcpClient = clientField.GetValue(peer) as System.Net.Sockets.TcpClient;
                if (tcpClient == null || tcpClient.Client == null) return false;
                // net35/Mono surface: Socket.Abort() does not exist there
                // (CS1061). The documented-equivalent hostile teardown on this
                // API set is SO_LINGER {enabled, 0} followed by Close():
                // closesocket then performs an ABORTIVE release — RST instead
                // of FIN, no graceful bye — exactly the signal Abort() exists
                // to send. (Shutdown(Both) would be a graceful FIN dance.)
                tcpClient.Client.LingerState = new System.Net.Sockets.LingerOption(true, 0);
                tcpClient.Client.Close();
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[AUTOTEST] RST drop unavailable ({e.Message}); falling back");
                return false;
            }
        }
    }

    // Shared join predicate: host counts slotted peers; clients need their own
    // Welcome slot plus a validated link (identical to every proven scenario).
    internal static class F4Mesh
    {
        internal static bool Joined(bool isHostRole, int expectedClients)
        {
            return isHostRole
                ? NetManager.PeerSlotCount >= expectedClients
                : NetManager.OwnSlot >= 1 && NetManager.IsConnected;
        }

        internal static void StartOurRole(bool isHostRole)
        {
            if (isHostRole) NetManager.StartHost();
            else NetManager.StartClient(Plugin.HostIP.Value);
        }
    }

    // ── Host finish-grace (F4-REPAIR A5) ────────────────────────────────────
    // A host that prints RESULT and quits while clients are mid-evidence-window
    // rug-pulls the link under them (process exit FINs every socket), so client
    // needles fail from harness sequencing instead of product truth (G6
    // findings: reconnect wizard-stream window + late-join survivor soak both
    // truncated by host exit). Host roles therefore HOLD for a bounded grace
    // after their own phase machine completes, BEFORE reporting/quitting.
    // Uniform on success AND failure paths: every verdict is already recorded
    // before the hold starts, so nothing can be masked — holding only keeps the
    // session alive long enough for surviving evidence to land truthfully.
    internal static class F4FinishGrace
    {
        // Covers the largest client-side window in the suite (45s replay/stream
        // windows) plus role startup skew.
        internal const float ClientEvidenceGraceSec = 48f;

        internal static bool Expired(float holdStart, float now)
        {
            return now - holdStart >= ClientEvidenceGraceSec;
        }
    }

    // ── Host bootstrap shared by drop / reconnect / late-join families ──────
    // Verbatim semantics of the twice-proven coop-move-smoke/CoopHubProof
    // setup: TitleScreen.StartGame(coopOn) → P1SpawnDelaySec clean-load window
    // → real P1 panel SpawnPlayer → relay re-broadcast backstop. Slots 1..N
    // materialize exclusively through the REAL P2JoinPatch paths once remote
    // clients have joined — never spawned by test code.
    internal sealed class F4HostBootstrapper
    {
        public enum Status { Idle, Started, WizardSpawned, Failed }

        private const float P1SpawnDelaySec = 10f; // client clean-load window
        private const float RelayRetrySec = 8f;    // lost-relay backstop
        private const float SpawnRetrySec = 1f;

        private readonly bool _hostRole;
        private readonly string _checkName;
        private readonly IScenarioHost _host;

        private bool _gameStarted;
        private float _setupT0;
        private bool _relayRetried;
        private float _nextSpawnRetry;
        private Status _status = Status.Idle;

        public F4HostBootstrapper(IScenarioHost host, string checkName)
        {
            _host = host;
            _hostRole = host.IsHostRole;
            _checkName = checkName;
        }

        // Drive once per tick from the owning scenario. Non-host roles are a
        // no-op (their wizards arrive via the authoritative PlayerState stream).
        public Status Pump(float now)
        {
            if (!_hostRole || _status == Status.WizardSpawned || _status == Status.Failed)
                return _status;

            if (!_gameStarted)
            {
                var ts = UnityEngine.Object.FindObjectOfType<TitleScreen>();
                if (ts == null) return _status;
                GameController.coopOn = true;           // exactly what "Two Players" does...
                ts.StartGame(loadPvP: false);           // ...minus the local-controller gate
                _gameStarted = true;
                _setupT0 = now;
                _host.Pass(_checkName, "TitleScreen.StartGame + coopOn (real title-menu action)");
                return _status = Status.Started;
            }

            BackstopRelay(now);

            if (now - _setupT0 < P1SpawnDelaySec) return _status; // client clean-load window
            if (GameController.p1Joined || now < _nextSpawnRetry) return _status;
            _nextSpawnRetry = now + SpawnRetrySec;

            var ui = CharacterSelectUI.P1CharacterSelectUI;
            if (ui == null || !ui.activated) return _status;

            try
            {
                SpawnViaP1Panel(ui);
                _status = Status.WizardSpawned;
            }
            catch (System.Exception e)
            {
                _host.Fail(_checkName, $"panel join threw: {e.Message}");
                _status = Status.Failed;
            }
            return _status;
        }

        private void BackstopRelay(float now)
        {
            if (_relayRetried || now - _setupT0 < RelayRetrySec) return;
            _relayRetried = true;
            string scene = UnityEngine.Application.loadedLevelName;
            if (NetManager.IsConnected && scene != "InitialLoad" && scene != "TitleScreen")
            {
                NetManager.SendMsg(MsgType.RoomTransition,
                    System.Text.Encoding.UTF8.GetBytes(scene));
                Plugin.Log.LogInfo($"[AUTOTEST] relay backstop: re-sent RoomTransition({scene})");
            }
        }

        // Same device-binding choreography as the proven scenarios: backing
        // Rewired player → ChaosInputDevice(slot 0) → panel field → SpawnPlayer
        // (vanilla AssignPlayerID/UpdateActivePlayers/TeleportToPartner chain)
        // → bind device to the spawned body (unbound device NREs GetAimVector).
        private void SpawnViaP1Panel(PlayerCharacterSelectUI ui)
        {
            var rewired = Rewired.ReInput.players.GetPlayer(0); // backing only — queries intercepted
            if (rewired == null) return;
            var dev = new ChaosInputDevice(rewired);
            dev.playerID = 0;
            if (Rewired.ReInput.controllers.Keyboard != null)
                dev.SetPrimaryController(Rewired.ReInput.controllers.Keyboard);
            AccessTools.Field(typeof(PlayerCharacterSelectUI), "playerInputDev").SetValue(ui, dev);
            ui.SpawnPlayer();
            ui.Disable(false);
            var spawned = GameController.playerScripts;
            if (spawned != null && spawned.Length > 0 && spawned[0] != null)
                dev.SetPlayer(spawned[0]);
            _host.Pass(_checkName, "P1 panel SpawnPlayer executed (real join path)");
        }
    }
}
#endif
