# Build and test

The plugin targets net35 for Unity5.6.7 Mono. The separate Steam/Input bridge targets .NET8 win-x64. Use .NET SDK8 or a compatible newer SDK; do not upgrade game/runtime dependencies just to build.

You need your own Windows installation of Wizard of Legend and BepInEx5.4.x (5.4.23.2 was used). Game assemblies are build references, never distributable repository files. Steamworks.NET binaries and notices are under WolSteamBridge/lib; the native bridge SDK DLL must never replace the game's original Steam DLL.

Copy local.props.example to ignored local.props and set GameDir, or pass your own directory:

~~~powershell
dotnet build WolMultiplayer/WolMultiplayer.csproj -c Release -p:DeployOnBuild=false -p:GameDir="D:/SteamLibrary/steamapps/common/Wizard of Legend"
dotnet publish WolSteamBridge/WolSteamBridge.csproj -c Release --self-contained true
dotnet run --project tests/WolDuo.Tests.csproj -c Release -p:GameDir="D:/SteamLibrary/steamapps/common/Wizard of Legend"
~~~

The default GameDir is the standard Windows Steam path. GameManagedDir and BepInExCoreDir can be overridden. Test scripts still have Windows-oriented assumptions. Do not upload Assembly-CSharp, Unity, Rewired or personal save data to make CI pass.

Release excludes AutoTest. Debug includes the native scenarios and defaults to deployment in the upstream project: always pass DeployOnBuild=false for safe development.

The Shared suite checks framing, input codec/edge dependencies, world epochs, prediction/reconciliation, cached snapshots and lifecycle cancellation. Passing pure tests does not demonstrate a full game session. The optional --bridge executable argument additionally tests actual Windows Raw Input IPC/shutdown; physical keys are not pressed.

## Real game scenarios

Use separate game copies and a private save root, with the same Debug DLL on both. AutoTestRunner registers field-tab, field-rebase, field-portal, field-combat, field-boss, field-boss-reward, field-boss-reconnect, field-boss-duel, field-boss-pickup, combat-latency, economy-motion, dash-hazard, dash-floor-hazard, shop-contract and relic-contract, among inherited scenarios.

scripts/test-duo.ps1 provides isolated fixture creation for the scenarios in its ValidateSet. The additional field scenarios are also selectable through the AutoTest Scenario and Role config in an isolated fixture. Native/Steam-lab results must not be described as WAN. Use an external UDP latency/loss proxy for Direct tests. Only count a scenario when both peers produce an AUTOTEST-RESULT with zero failures.

Run only one pair/harness at a time. Some older scripts under scripts/ force-close all WizardOfLegend processes: read the script before using it. Never run them against a personal session or change somebody's resolution/options for a gameplay test. Do not publish raw logs without redaction.

## Packaging

scripts/package-duo.ps1 builds a full package from an extracted, clean BepInEx archive. scripts/package-duo-update.ps1 compares two staged full packages and verifies a small delta against the entire target inventory. Packages must use forward-slash ZIP entries for Proton. Include licenses; exclude game binaries, personal configs/saves, private probes and PDBs with personal build paths. Use a sanitized PathMap for public builds. Mark releases as experimental prereleases until gameplay qualification justifies otherwise.

Wire changes must bump NetManager.ProtocolVersion and WolSteamBridge.Program's compatibility marker together. Keep the current paired Steamworks.NET SDK version; no certificate bypass or automatic dependency update.
