# Contributing

Thank you for helping people enjoy games together. This project is unfinished and welcomes issues, pull requests, testing and documentation.

## Useful bug reports

Include the mod version, game build, Windows or Proton version, Steam Relay or Direct transport, approximate RTT/loss, and whether the problem affects the host, guest or both. Describe the starting scene and the shortest reproduction you know. Redact personal paths, Steam IDs, lobby IDs, tokens and chat content before attaching BepInEx logs. Do not upload saves or game files.

## Pull requests

- Discuss major architecture changes in an issue first. Small focused fixes are welcome directly.
- Explain the concrete before/after behavior, the evidence for the cause, and how you checked it.
- Preserve host authority, guest save isolation, ownership, entity identity, scene epochs, reconnect behavior and bounded message validation.
- Keep the Unity plugin on net35 and the bridge on its current runtime. Do not upgrade dependencies or protocols casually.
- Any wire change must update NetManager.ProtocolVersion and the bridge compatibility marker together.
- Build Release with DeployOnBuild=false. Run affected tests; for networking, use two real isolated game instances with latency/loss and reconnect checks where relevant. Report limits honestly.
- Do not commit game binaries, decompiled game source, saves, tokens, private logs, personal tool paths or generated build output.

See docs/BUILDING.md and docs/TESTING.md. Do not run legacy scripts that force-close every game process while you have a personal session open. Never change somebody's settings or close their game as a side effect of testing.

Contributions are licensed under this project's MIT license. Keep existing author and third-party notices.
