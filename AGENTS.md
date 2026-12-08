# Wizard of Legend Duo contributor instructions

This is an experimental community fork of SlightlyEpic's MIT multiplayer mod.
Read README.md, docs/BUILDING.md, docs/TESTING.md and docs/KNOWN-ISSUES.md first.

- Preserve the plugin's net35 / Unity 5.6.7 Mono compatibility and the separate .NET8 Windows bridge.
- Diagnose before changing behavior. Read redacted logs from both peers and reproduce the affected hop.
- Keep host authority, entity IDs, device ownership, scene epochs, bounded decoding, reconnect and guest save isolation intact.
- Bump the protocol and helper compatibility marker together for any wire change.
- Game types with data-dependent static constructors are patched through Plugin.EnsureDeferredPatches, not eager Harmony PatchAll attributes.
- net35 has no two-argument Monitor.Enter, Span or IReadOnlyList. Use the existing compatible patterns.
- Do not change settings, close personal game sessions, or launch gameplay without the owner's authorization. Use isolated fixtures and saves; one harness at a time.
- Build with DeployOnBuild=false unless explicit deployment is requested. Never claim gameplay from compilation or a connection alone.
- Network changes need two actual instances, affected gameplay assertions, adverse latency/loss and reconnect where relevant. Keep red and green evidence distinct; seek two consecutive greens for feature claims.
- Do not publish copyrighted game files/decompilation, saves, private logs, secrets or machine-specific paths. Keep work-in-progress research outside the public tree.
- Do not contact others or publish without the owner's explicit instruction. Do not spawn subagents unless asked.

Current version1.3.6/protocol15, bridge wol-duo-1.3.6-p15. The default target is TWO players. Historical upstream 3–4-player and versus code is not qualification of those modes in this fork.
