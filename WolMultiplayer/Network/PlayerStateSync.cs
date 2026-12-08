using System.IO;
using Rewired;
using UnityEngine;

namespace WolMultiplayer.Network
{
    // Host snapshots: reconcile the local predicted body and interpolate remote bodies.
    public static class PlayerStateSync
    {
        private sealed class RemoteMotion
        {
            internal Entity? Entity;
            internal Vector2 From, To;
            internal float At, Duration;
            internal void Receive(Entity entity, Vector2 target)
            {
                float now = Time.unscaledTime;
                if (Entity != entity || Vector2.Distance(To, target) >= 8)
                { Entity = entity; From = To = target; SetPosition(entity, target); Duration = 0; }
                else
                { From = entity.transform.position; To = target; Duration = Mathf.Clamp(now - At, 1f / 60f, 0.1f); }
                At = now;
            }
            internal void Tick()
            {
                if (Entity == null) return;
                SetPosition(Entity, Duration <= 0 ? To : Vector2.Lerp(From, To, Mathf.Clamp01((Time.unscaledTime - At) / Duration)));
                var body = Entity.GetComponent<Rigidbody2D>();
                if (body != null) body.velocity = Vector2.zero;
            }
        }
        private static readonly RemoteMotion[] Remote = BuildRemote();
        private static RemoteMotion[] BuildRemote()
        { var result = new RemoteMotion[NetManager.MaxSlots * 2]; for (int i = 0; i < result.Length; i++) result[i] = new RemoteMotion(); return result; }
        private static readonly PredictionHistory History = new PredictionHistory();
        private static readonly ReconciliationSmoother Smooth = new ReconciliationSmoother();
        private static Entity? _predictedEntity;
        internal static Vector2 CameraOffset => new Vector2(Smooth.ViewX, Smooth.ViewY);
        private static int _predictedObject, _scene;
        private static uint _serial, _lastSerial;
        private static float _nextSend, _nextDiagnostic;
        internal static int CorrectionCount;
        internal static void Reset()
        {
            History.Reset(); Smooth.Reset(); _predictedEntity = null; _predictedObject = 0; _scene = 0; _lastSerial = 0; _nextSend = 0;
            System.Array.Clear(_ownAligned, 0, _ownAligned.Length);
            foreach (var motion in Remote) motion.Entity = null;
        }
        private static void CheckScene()
        {
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetHashCode();
            if (scene != _scene) { Reset(); _scene = scene; }
        }
        internal static void RecordPrediction(uint sequence, Player player)
        {
            CheckScene();
            var ghost = player.IsDead ? CombatSync.GhostFor(player) : null;
            var entity = ghost != null ? (Entity)ghost : player;
            if (_predictedObject != entity.GetInstanceID()) { History.Reset(); Smooth.Reset(); _predictedObject = entity.GetInstanceID(); _predictedEntity = entity; }
            var body = entity.GetComponent<Rigidbody2D>();
            Vector2 position = body != null ? body.position : (Vector2)entity.transform.position;
            History.Record(sequence, position.x + Smooth.PendingX, position.y + Smooth.PendingY);
        }

        public static void HostSend()
        {
            if (!NetManager.IsConnected || !NetManager.IsHost) return;
            CheckScene();
            if (LoadingScreen.loading || Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + 1f / 30f;
            var players = GameController.playerScripts;
            if (players == null) return;

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                byte count = 0;
                w.Write(++_serial);
                PacketIO.Text(w, UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
                long countPos = ms.Position;
                w.Write(count); // placeholder

                for (int i = 0; i < players.Length; i++)
                {
                    var p = players[i];
                    if (p == null) continue;
                    w.Write((byte)i);
                    Vector2 pos = p.rigidbody2D != null ? p.rigidbody2D.position : (Vector2)p.transform.position;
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
                    w.Write(NetManager.RemoteInputs[i].Sequence);
                    var ghost = CombatSync.GhostFor(p);
                    w.Write(ghost != null);
                    if (ghost != null)
                    {
                        w.Write(ghost.transform.position.x); w.Write(ghost.transform.position.y);
                        w.Write(ghost.soulCount); w.Write(ghost.soulRequired);
                    }
                    var animation = p.anim.GetCurrentAnimatorStateInfo(0);
                    w.Write(animation.fullPathHash); w.Write(animation.normalizedTime); w.Write(p.anim.speed);
                    w.Write(p.spriteRenderer != null && p.spriteRenderer.enabled);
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
            CheckScene();
            var players = GameController.playerScripts;
            if (players == null) return;

            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms))
            {
                uint serial = r.ReadUInt32();
                string scene = PacketIO.Text(r);
                if (scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene().name || serial <= _lastSerial) return;
                _lastSerial = serial;
                byte count = r.ReadByte();
                if (count > NetManager.MaxSlots) throw new InvalidDataException("Invalid player count");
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
                    uint ack = r.ReadUInt32();
                    bool hasGhost = r.ReadBoolean();
                    float gx = 0, gy = 0; int souls = 0, required = 1;
                    if (hasGhost) { gx = r.ReadSingle(); gy = r.ReadSingle(); souls = PacketIO.Number(r, 100000); required = PacketIO.Number(r, 100000); }
                    int animationHash = r.ReadInt32(); float animationTime = r.ReadSingle(), animationSpeed = r.ReadSingle();
                    bool visible = r.ReadBoolean();
                    if (!Finite(x) || !Finite(y) || !Finite(gx) || !Finite(gy) || !Finite(mvx) || !Finite(mvy)
                        || !Finite(animationTime) || !Finite(animationSpeed) || hp < 0 || id >= NetManager.MaxSlots)
                        throw new InvalidDataException("Invalid player snapshot");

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
                    // others are interpolated remote puppets.
                    bool isLocal = id == NetManager.OwnSlot;
                    if (!isLocal)
                    {
                        Remote[id].Receive(p, hostPos);
                    }
                    else
                    {
                        Vector2 cur = rb != null ? rb.position : (Vector2)p.transform.position;
                        if (!_ownAligned[id])
                        {
                            if (rb != null) { rb.position = hostPos; rb.velocity = Vector2.zero; }
                            p.transform.position = new Vector3(x, y, p.transform.position.z);
                            _ownAligned[id] = true;
                            History.Reset(); Smooth.Reset();
                        }
                        else if (!dead && !p.IsDead) CorrectPredicted(p, ack, hostPos);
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
                    CombatSync.ApplyingLife = true;
                    try
                    {
                        if (p.fsm == null) continue;
                        bool clientDead = p.fsm.currentStateName == "Dead";
                        if (dead && !clientDead && p.fsm.HasState("Dead"))
                        {
                            bool spawn = p.spawnGhostOnDeath;
                            p.spawnGhostOnDeath = false; // Ghost existence comes from the same authoritative snapshot.
                            try { p.fsm.ChangeState("Dead"); }
                            finally { p.spawnGhostOnDeath = spawn; }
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
                            p.health.CurrentHealthValue = hp; // ResetPlayer fully restores by default.
                            Plugin.Log.LogInfo($"[Sync] Player {id} revival mirrored from host");
                        }
                    }
                    finally { CombatSync.ApplyingLife = false; }
                    if (!hasGhost) CombatSync.RemoveGhost(p);
                    else
                    {
                        var ghost = CombatSync.EnsureGhost(p);
                        if (ghost != null)
                        {
                            ghost.soulCount = souls; ghost.soulRequired = required;
                            if (isLocal) CorrectPredicted(ghost, ack, new Vector2(gx, gy));
                            else Remote[id + NetManager.MaxSlots].Receive(ghost, new Vector2(gx, gy));
                        }
                    }
                    if (!isLocal && p.anim != null && p.anim.HasState(0, animationHash))
                    {
                        var current = p.anim.GetCurrentAnimatorStateInfo(0);
                        if (current.fullPathHash != animationHash || Mathf.Abs(current.normalizedTime - animationTime) > 0.3f)
                            p.anim.Play(animationHash, 0, animationTime);
                        p.anim.speed = Mathf.Clamp(animationSpeed, 0, 5);
                        if (p.spriteRenderer != null) p.spriteRenderer.enabled = visible;
                    }
                }
                PacketIO.End(r);
            }
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && Mathf.Abs(value) < 10000000;
        private static void SetPosition(Entity entity, Vector2 position)
        {
            var body = entity.GetComponent<Rigidbody2D>();
            if (body != null) body.position = position;
            entity.transform.position = new Vector3(position.x, position.y, entity.transform.position.z);
        }
        private static void CorrectPredicted(Entity entity, uint ack, Vector2 hostPos)
        {
            if (_predictedObject != entity.GetInstanceID()) return;
            float dx, dy;
            if (!History.Reconcile(ack, hostPos.x, hostPos.y, out dx, out dy, 0.15f)) return;
            var error = new Vector2(dx, dy);
            if (error.sqrMagnitude < 0.00000001f) return;
            if (error.magnitude >= 8)
            {
                // A native portal may already have moved this body. Its old
                // acknowledgement is an absolute rebase, never another displacement.
                SetPosition(entity, hostPos);
                History.Reset(); Smooth.Reset();
                CorrectionCount++;
                if (Time.unscaledTime >= _nextDiagnostic)
                {
                    _nextDiagnostic = Time.unscaledTime + 2;
                    Plugin.Log.LogInfo("[Latency] acknowledged correction=" + error.magnitude + " ack=" + ack + " rtt=" + NetManager.LastRttMs);
                }
            }
            else Smooth.Add(dx, dy);
        }
        internal static void ClientTick()
        {
            if (NetManager.IsHost || !NetManager.IsConnected) return;
            foreach (var motion in Remote) motion.Tick();
            if (_predictedEntity == null) return;
            var state = _predictedEntity.fsm != null ? _predictedEntity.fsm.currentState : null;
            bool defer = state is Player.BaseDashState || state is Player.PlayerFallState || state is Player.PlayerTeleToLocState;
            float dx, dy; Smooth.Step(Time.unscaledDeltaTime, defer, out dx, out dy);
            if (dx != 0 || dy != 0)
            {
                var body = _predictedEntity.GetComponent<Rigidbody2D>();
                Vector2 pos = body != null ? body.position : (Vector2)_predictedEntity.transform.position;
                SetPosition(_predictedEntity, pos + new Vector2(dx, dy));
            }
        }
    }
}

