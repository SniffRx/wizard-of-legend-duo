Pinned Steamworks.NET Standalone 2025.165.0 (Windows x64).

Source: https://github.com/rlabrecque/Steamworks.NET/releases/tag/2025.165.0

Downloaded archive SHA-256: `9B86DDA48B257013A350C8FEA87EDF3AB3F6F8FD6A812563FDDEC73FB1189FEE`.

- Steamworks.NET.dll: `6FDC892BBC76EA5346249427AE65952864D65A695B028351A66BCD2AF17307ED`
- steam_api64.dll: `E6D9BAFB9A41E42FBA7B21553DB49F8719027AF3F0DEB23FF86CFC44D60E776D`

Both files must remain paired. The SDK runs in the separate bridge process.
Do not copy its native DLL over Wizard of Legend's original steam_api64.dll.
Native initialization/lobby and data-exchange tests have different scope. An optional loopback exchange encountered certificate/time-out errors; a full new-build Steam WAN run is not qualified. Do not bypass certificate checks.
Steamworks.NET's MIT notice is in LICENSE.txt.
