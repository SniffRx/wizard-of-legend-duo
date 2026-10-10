#if DEBUG
using System.Collections.Generic;
using WolMultiplayer.Network;

namespace WolMultiplayer.AutoTest
{
    // ── corrupt-fuzz: hostile-frame robustness oracle (DEBUG ONLY) ──────────
    //
    // F4 unhappy-path acceptance: garbage/hostile frames must NEVER crash the
    // pump or wedge the session (PRIME law). BOTH instances inject a battery
    // of malformed frames into their OWN real NetManager.DispatchMsg — the
    // exact production entry the transports hand received bytes to — then
    // assert, after a pump-soak window:
    //   1. dispatch-no-throw        : zero exceptions escaped DispatchMsg
    //   2. hostile-loot-not-applied : applied-loot total unchanged by fuzz
    //                                 (hostile kinds/payloads are dropped)
    //   3. pump-alive-post-fuzz     : this Tick still runs N seconds later
    //                                 (pump survived) and the session is
    //                                 still connected on both ends
    // The unknown-kind guard tag is REQUIRED coverage, proving the Phase-1
    // bounds fix fires end-to-end through queue + LateUpdate drain.
    internal sealed class CoopCorruptFuzz : IAutoTestScenario
    {
        private const float WaitPeerTimeoutSec = 90f;
        private const float PostFuzzSoakSec = 6f;

        private readonly IScenarioHost _host;
        private enum Phase { Boot, WaitPeer, Injected, Done }
        private Phase _phase = Phase.Boot;
        private float _phaseAt;
        private int _dispatchExceptions;
        private int _appliedBefore;

        public string[] RequiredTags => new[] { "F7.apply.unknown-kind-dropped" };
        public string[] ResidueTags => new string[0];

        public CoopCorruptFuzz(IScenarioHost host)
        {
            _host = host;
        }

        public void Tick(float now)
        {
            switch (_phase)
            {
                case Phase.Boot:
                    Plugin.Log.LogInfo($"[AUTOTEST] scenario={_host.ScenarioName} role={(_host.IsHostRole ? "host" : "client")} started");
                    // Transport bootstrap (verbatim sibling pattern): pluggable
                    // scenarios bypass the legacy phase machine, so they own
                    // starting the session.
                    if (_host.IsHostRole) NetManager.StartHost();
                    else NetManager.StartClient(Plugin.HostIP.Value);
                    _phaseAt = now;
                    _phase = Phase.WaitPeer;
                    break;

                case Phase.WaitPeer:
                    // Role-split join gate, identical to coop-move-smoke's proven
                    // condition: PeerSlotCount is a HOST-side registry; clients
                    // learn membership via their assigned slot instead.
                    bool joined = _host.IsHostRole
                        ? NetManager.PeerSlotCount >= 1
                        : NetManager.OwnSlot >= 1 && NetManager.IsConnected;
                    if (joined)
                    {
                        Plugin.Log.LogInfo("[AUTOTEST] PASS peer-connected injecting hostile frame battery");
                        _appliedBefore = PickupSyncPatch.StatAppliedTotal;
                        InjectBattery();
                        Plugin.Log.LogInfo($"[AUTOTEST] battery injected dispatchExceptions={_dispatchExceptions}");
                        _phaseAt = now;
                        _phase = Phase.Injected;
                    }
                    else if (now - _phaseAt > WaitPeerTimeoutSec)
                    {
                        _host.Fail("peer-connected", $"no peer within {WaitPeerTimeoutSec}s");
                        _host.Finish();
                        _phase = Phase.Done;
                    }
                    break;

                case Phase.Injected:
                    if (now - _phaseAt < PostFuzzSoakSec) return;
                    if (_dispatchExceptions == 0)
                        _host.Pass("dispatch-no-throw", "every hostile frame dispatched without escaping an exception");
                    else
                        _host.Fail("dispatch-no-throw", $"{_dispatchExceptions} exception(s) escaped DispatchMsg");

                    int appliedDelta = PickupSyncPatch.StatAppliedTotal - _appliedBefore;
                    if (appliedDelta == 0)
                        _host.Pass("hostile-loot-not-applied", "applied-loot total unchanged across the hostile battery");
                    else
                        _host.Fail("hostile-loot-not-applied", $"hostile battery mutated applied-loot total by {appliedDelta}");

                    // Reaching this line at all proves the pump still ticks.
                    if (NetManager.IsConnected)
                        _host.Pass("pump-alive-post-fuzz", $"session alive {PostFuzzSoakSec}s after battery (both roles)");
                    else
                        _host.Fail("pump-alive-post-fuzz", "session dropped during/after fuzz window");

                    _host.Finish();
                    _phase = Phase.Done;
                    break;
            }
        }

        // Every frame below is byte-level hostile: out-of-range kind indexes,
        // truncated known-kind payloads, bad slots, unknown MsgType bytes.
        private void InjectBattery()
        {
            var loot = (byte kind, byte slot, byte[] tail) =>
            {
                var all = new byte[2 + tail.Length];
                all[0] = kind; all[1] = slot;
                for (int i = 0; i < tail.Length; i++) all[2 + i] = tail[i];
                Dispatch(MsgType.LootEvent, all);
            };

            // Unknown kinds: pre-fix these indexed _appliedByKind[200/255] → crash.
            loot(200, 0, new byte[0]);
            loot(255, 255, new byte[0]);
            loot(0, 0, new byte[0]);
            // Known kinds with truncated payloads: pre-guard these threw
            // EndOfStreamException into the unguarded drain loop.
            loot((byte)PickupSyncPatch.KindGold, 0, new byte[0]);
            loot((byte)PickupSyncPatch.KindHeal, 1, new byte[] { 0x01 });
            loot((byte)PickupSyncPatch.KindItem, 9, new byte[] { 0x41 });
            loot((byte)PickupSyncPatch.KindBanker, 0, new byte[] { 0xFF });
            // Valid-shape frames aimed at nonexistent slots are NOT in this
            // battery: an applicable frame legitimately mutates state (that is
            // coop-loot-pickup's proven territory). Every frame here must be
            // hostile so the unchanged-applied-total assertion stays exact.
            loot((byte)PickupSyncPatch.KindPlat, 9, new byte[0]);

            Dispatch(MsgType.InputState, new byte[] { 0xFF, 0x00, 0x01, 0x02 });
            Dispatch((MsgType)0x7F, new byte[] { 0xDE, 0xAD });
            Dispatch(MsgType.PlayerState, new byte[] { 0x01 });
        }

        private void Dispatch(MsgType type, byte[] data)
        {
            try
            {
                NetManager.DispatchForTest(type, data);
            }
            catch (System.Exception e)
            {
                _dispatchExceptions++;
                Plugin.Log.LogWarning($"[AUTOTEST] dispatch threw for {type}: {e.GetType().Name}");
            }
        }
    }
}
#endif
