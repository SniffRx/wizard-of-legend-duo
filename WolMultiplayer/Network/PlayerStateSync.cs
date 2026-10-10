using System.IO;
using Rewired;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Host → client, every frame: authoritative position/facing/HP for both players.
    // The client's player objects are puppets — local simulation runs but these values
    // overwrite it each LateUpdate.
    public static class PlayerStateSync
    {
        // The local player predicts from its own input; we only snap it to the host's
        // authoritative position when it diverges by more than this (units) — catches
        // gross mismatch (knockback/dash) without per-frame jitter on normal movement.
        // Fairness config: own-wizard prediction budget (see README Fairness section).
        private static float LocalSnapThreshold => Plugin.InputSnapThresholdCfg?.Value ?? 1.5f;

        public static void HostSend()
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            var players = GameController.playerScripts;
            if (players == null) return;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                byte count = 0;
                long countPos = ms.Position;
                w.Write(count); // placeholder

                for (int i = 0; i < players.Length; i++)
                {
                    var p = players[i];
                    if (p == null) continue;
                    w.Write((byte)i);
                    var pos = p.transform.position;
                    w.Write(pos.x);
                    w.Write(pos.y);
                    w.Write((byte)p.facingDirection);
                    w.Write(p.health != null ? p.health.CurrentHealthValue : 0);
                    // Exact match: the dead FSM state is registered as "Dead" for
                    // players too. Contains("Dead") false-positived on other states.
                    bool dead = p.fsm != null && p.fsm.currentStateName == "Dead";
                    w.Write(dead);
                    // Walk-anim relay: the FSM transitions Idle<->Run purely from
                    // inputDevice.GetMoveVector(). Without streaming the vector,
                    // remote puppets on clients sit in Idle while their bodies are
                    // drag-corrected (slide/jitter, owner report 2026-08-26).
                    var mv = p.inputDevice != null ? p.inputDevice.GetMoveVector()
                                                   : Vector2.zero;
                    w.Write(mv.x);
                    w.Write(mv.y);
                    count++;
                }
                if (count == 0) return;

                w.Flush();
                var buf = ms.ToArray();
                buf[countPos] = count;
                NetManager.SendMsg(MsgType.PlayerState, buf);
            }
        }

        // Per-player retry throttle — a shared timestamp would delay the second
        // missing puppet by up to a full interval behind the first.
        // F2: sized to ALL network slots — the old length-2 array silently
        // early-returned ids >= 2, so clients could NEVER spawn slot-2/3
        // puppets from the host stream.
        private static readonly float[] _lastSpawnAttempt = BuildRetryWindow();

        // F2 wave-R3: one-shot INITIAL alignment for own-slot players. A
        // host-side placement teleport right after spawn (TeleportToPartner,
        // typically ~1u) never crosses LocalSnapThreshold, so without this the
        // client's own wizard would sit at the spawn origin indefinitely while
        // the host's copy stands elsewhere (observed run 2026-08-25_16-03-00).
        // This is spawn INITIALIZATION, not per-frame correction — the
        // predict-locally / snap-only-on-gross-divergence law is untouched
        // afterwards.
        private static readonly bool[] _ownAligned = new bool[NetManager.MaxSlots];

        private static float[] BuildRetryWindow()
        {
            var arr = new float[NetManager.MaxSlots];
            for (int i = 0; i < arr.Length; i++) arr[i] = -10f;
            return arr;
        }

#if DEBUG
        // Last host-authoritative stream position per slot — the AutoTest
        // stream-consistency oracle reads this; plain diagnostics otherwise.
        internal static readonly Vector2[] LastStreamPos = new Vector2[NetManager.MaxSlots];
        internal static readonly bool[] HasStreamPos = new bool[NetManager.MaxSlots];
#endif

        private static void TrySpawnPuppet(int id)
        {
            if (LoadingScreen.loading) return;
            // F4-S2: never materialize puppets outside a game floor. A rejoined
            // peer receives PlayerState frames while still at the title menu
            // (the host streams continuously once a slot is granted) — observed
            // live in 18-45-27 client2 L108/L110 spawning puppets INTO the menu.
            string sceneName = Application.loadedLevelName;
            if (sceneName == "TitleScreen" || sceneName == "InitialLoad") return;
            if (id < 0 || id >= _lastSpawnAttempt.Length) return;
#if DEBUG
            AutoTest.CoverageProbe.Hit("F2.puppet.attempt");
            if (id >= 2) AutoTest.CoverageProbe.Hit("F2.puppet.slot2plus");
#endif
            if (Time.unscaledTime - _lastSpawnAttempt[id] < 1f) return; // throttle retries
            _lastSpawnAttempt[id] = Time.unscaledTime;
            _ownAligned[id] = false; // fresh spawn -> first stream sample aligns (see field doc)
                try
                {
                    var rewired = ReInput.players.GetPlayer(0); // backing only — queries are intercepted
                    if (rewired == null) return;
                    var dev = new ChaosInputDevice(rewired);
                    // ROUTING: injector keys off device.playerID == this slot.
                    dev.playerID = id;
                    // Without a primary controller, inputScheme defaults to Gamepad and
                    // every UI prompt renders controller glyphs. This machine plays on
                    // keyboard, so mark the scheme accordingly.
                    if (ReInput.controllers.Keyboard != null)
                        dev.SetPrimaryController(ReInput.controllers.Keyboard);
                    var player = Player.Spawn(dev);
                    player.AssignPlayerID(id);
                Player.UpdateActivePlayers();
                if (id == 0) GameController.p1Joined = true;
                else GameController.p2Joined = true;

                // Disable any active select panel for this slot so a local Confirm
                // press cannot spawn a duplicate.
                foreach (var ui in Object.FindObjectsOfType<PlayerCharacterSelectUI>())
                    if (ui.playerID == id && ui.activated)
                        ui.Disable(false);

                Plugin.Log.LogInfo($"[Sync] Puppet player {id} spawned from host stream");
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"[Sync] Puppet spawn {id} failed: {e.Message}");
            }
        }

        public static void ClientApply(byte[] data)
        {
            var players = GameController.playerScripts;
            if (players == null) return;

            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                byte count = r.ReadByte();
                for (int i = 0; i < count; i++)
                {
                    byte id     = r.ReadByte();
                    float x     = r.ReadSingle();
                    float y     = r.ReadSingle();
                    byte facing = r.ReadByte();
                    int hp      = r.ReadInt32();
                    bool dead   = r.ReadBoolean();
                    float mvx   = r.ReadSingle();
                    float mvy   = r.ReadSingle();

                    // Feed the authoritative vector into the slot's RemoteInputs so
                    // InputInjector's GetMoveVector prefix serves it to the puppet's
                    // FSM (own slot ignores this - its Local branch wins).
                    if (id < NetManager.MaxSlots)
                        NetManager.RemoteInputs[id].MoveVector = new Vector2(mvx, mvy);

#if DEBUG
                    if (id < LastStreamPos.Length)
                    {
                        LastStreamPos[id] = new Vector2(x, y);
                        HasStreamPos[id] = true;
                    }
#endif
                    if (id >= players.Length) continue;
                    var p = players[id];
                    if (p == null)
                    {
                        // The host has a player we don't — spawn the puppet directly.
                        // This replaces char-select mirroring entirely: the client's
                        // select panels are never activated (no local mode selection),
                        // and PvP ResetStage destroys players between rounds, so
                        // puppets must materialize from the stream every time.
                        TrySpawnPuppet(id);
                        continue; // state applies next frame
                    }

                    // Position correction is per ROLE. Players are Rigidbody2D-driven,
                    // so we correct the BODY (transform writes are ignored by physics
                    // interpolation — that caused the earlier permanent drift).
                    //   - REMOTE player (P1 on the client): not locally controlled, so
                    //     hard-correct the body to the host stream every frame — smooth
                    //     at 60Hz and keeps it authoritative.
                    //   - LOCAL player (P2 on the client): controlled by the local human.
                    //     Hard-correcting it every frame fights local input — the host's
                    //     position is just this input echoed ~1-2 frames later, so the
                    //     correction yanked it back each frame → vibration/jitter (found
                    //     2026-08-03). Predict locally instead; SNAP only on gross
                    //     divergence (knockback/dash mismatch) to stay bounded.
                    var rb = p.GetComponent<Rigidbody2D>();
                    var hostPos = new Vector2(x, y);
                    // The locally-controlled player is THIS instance's own slot; all
                    // others are remote puppets (hard-corrected every frame).
                    bool isLocal = id == NetManager.OwnSlot;
                    if (!isLocal)
                    {
                        if (rb != null) { rb.position = hostPos; rb.velocity = Vector2.zero; }
                        p.transform.position = new Vector3(x, y, p.transform.position.z);
                    }
                    else
                    {
                        Vector2 cur = rb != null ? rb.position : (Vector2)p.transform.position;
                        if (!_ownAligned[id] || Vector2.Distance(cur, hostPos) > LocalSnapThreshold)
                        {
                            if (rb != null) { rb.position = hostPos; rb.velocity = Vector2.zero; }
                            p.transform.position = new Vector3(x, y, p.transform.position.z);
                            _ownAligned[id] = true;
                        }
                        // else: keep local prediction (responsive, no per-frame snap)
                    }
                    // facingDirection is intentionally NOT applied (byte still read
                    // for wire compatibility): the game switches directional anims on
                    // the facing CHANGE edge — overwriting the field every frame eats
                    // that edge and leaves the old clip playing after rapid flips.
                    // Facing emerges from the input-driven local sim instead.
                    _ = facing;
                    if (p.health != null && p.health.CurrentHealthValue != hp)
                        p.health.CurrentHealthValue = hp;

                    // Alive/dead is a FULLY authoritative correction from the host,
                    // both directions — the same principle as position and HP above.
                    // Earlier this only forced INTO Dead and left revival to the
                    // client's own PvpController, which raced the TCP-ordered dead-flag
                    // stream: trailing dead=true frames (sent through the whole death
                    // anim) re-killed a player the client had already reset, with
                    // nothing to revive it → stuck-dead on P2's instance only
                    // (host never applies the flag). Correcting both directions
                    // removes the client's dependence on its own round timing.
                    if (p.fsm != null)
                    {
                        bool clientDead = p.fsm.currentStateName == "Dead";
                        if (dead && !clientDead && p.fsm.HasState("Dead"))
                        {
                            p.fsm.ChangeState("Dead");
                            Plugin.Log.LogInfo($"[Sync] Player {id} death mirrored from host");
                        }
                        else if (!dead && clientDead)
                        {
                            // Host is alive but our puppet is stuck Dead — revive via
                            // the game's own path (Dead calls Hide(), so a bare
                            // ChangeState wouldn't restore the sprite/hurtbox).
                            // originPosition:false — the stream owns position; HP is
                            // corrected above/next frame.
                            p.ResetPlayer(false, true, true, true);
                            Plugin.Log.LogInfo($"[Sync] Player {id} revival mirrored from host");
                        }
                    }
                }
            }
        }
    }
}

