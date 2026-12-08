# Known issues and open testing

This is an experimental 1.3.6 preview, not a finished replacement for native co-op.

- **High-latency combat:** movement is predicted, but full server hit rewind is absent. Host-confirmed attacks and the client's predicted scene can disagree around latency spikes. Interpolation does not make a 500 ms connection instantaneous.
- **Full dungeon/boss qualification:** no complete automated organic boss victory or whole dungeon playthrough is certified. Focused boss death/reward and default post-boss duel tests deliberately set terminal states and then verify the native lifecycle. They do not prove all five bosses and all phases work.
- **Steam WAN:** real users have connected and played through Steam Relay, but the new build has not completed a structured two-account WAN playthrough. An optional native SDK loopback test encountered certificate/time-out errors. Do not bypass certificates to work around that test.
- **Helper shutdown:** an older native Steam helper was observed surviving after its game process exited and holding its DLL open. The process was stopped only after confirming its parent game was gone. A complete native SDK shutdown qualification remains open; synthetic cancellation tests are narrower evidence.
- **Linux/Steam Deck:** Windows files and a Bash installer for Proton are prepared. Actual Proton gameplay, Steam invitations and device behavior need reports. Native Linux/macOS are outside this Windows helper package.
- **Physical devices:** automated input tests are not a qualification of every two-keyboard/two-gamepad combination.
- **Remaining game systems:** unusual relic effects, healer/outfit shops, banker/doctor, every projectile/effect, consumable/pickup type and long-run persistence still need broader coverage.

Please open or contribute to an issue with a reproducible case, especially for incorrect host/guest hits, missing rewards, unexpected teleports or save isolation. Do not attach private saves or unredacted logs.
