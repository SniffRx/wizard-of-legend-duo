# Public development status

Version1.3.6, protocol15, helper wol-duo-1.3.6-p15.

This fork adds Steam Relay and paired input to the upstream MIT mod. The shared session uses host progression; the guest's personal save is isolated. Wallets, shops, purchases, room gates, identified enemies/bosses and actual host reward state are replicated.

Recent fixes restore the native EquipMenu input alias, bind directly instantiated elemental bosses to enemy synchronization, mirror boss/room reward lifecycle, rebase large teleports absolutely and use host timestamps for bounded enemy extrapolation.

See TESTING.md for concrete automated observations and their limits, and KNOWN-ISSUES.md for remaining work. No full playthrough or unrestricted high-latency hit compensation is claimed. Private development logs, account IDs, paths and saves are intentionally excluded from this public history.

The upstream base is commit32864bea01e03cf2b79c8f9dde86c74492e53007 of SlightlyEpic/wizard-of-legend-multiplayer-mod. Existing upstream source history and MIT attribution remain intact. Meaningful new fixes should explain the cause and validation in their PR and changelog rather than copying personal chat transcripts here.
