# Building and contributing

This guide is for people who want to read, modify or contribute to the mod. If you just want to
play, see [README.md](../README.md) - you never need to build anything.

## How the project fits together

- A **BepInEx 5 + HarmonyX** plugin, compiled for **.NET Framework 3.5** (`net35`), because the
  game runs Unity's legacy .NET 3.5 Mono runtime. Libraries built for newer .NET will not load.
- **Host-authoritative networking**: the host simulates the game and streams authoritative
  state; clients run local, input-driven copies corrected by that stream.
- Start with **[AGENTS.md](../AGENTS.md)** for the architecture summary, working rules and the
  gotchas that have bitten this project before. **[PROGRESS.md](PROGRESS.md)** is the full design
  history: why each decision was made and the root cause of every significant bug.

## Repository layout

```
WolMultiplayer/            the mod (a single C# project)
  Network/                 transports (UDP/TCP), session, handshake and state sync
  AutoTest/                automated test scenarios (Debug builds only)
  Assets/WolHud/           HUD icons shipped with the mod
  lib/                     bundled dependencies (LiteNetLib, a small .NET stub + its source)
  *.cs                     Harmony patches and gameplay sync, one file per subsystem
scripts/                   Windows PowerShell tooling: test harness, multi-instance setup
docs/                      BUILDING.md (this file), PROGRESS.md (design history)
local.props.example        template for your machine-specific build settings
```

All commands below are run from the repository root.

## Prerequisites

- **.NET SDK 8 or newer** (https://dotnet.microsoft.com/download) - the SDK builds the `net35`
  target using NuGet reference assemblies, so no old .NET Framework install is needed.
- **Wizard of Legend** installed, with **BepInEx 5.4.x** installed into it (see README.md).
  The build references the game's own assemblies (`Assembly-CSharp.dll`, Unity, Rewired) and
  BepInEx from your install. They are never committed to this repository.

Builds are routinely done on Windows. Linux and macOS should work with the .NET SDK (the build
uses NuGet reference assemblies), but are untested.

## Build

1. Tell the build where the game is. Either copy `local.props.example` to `local.props`
   (git-ignored) and set `GameDir`, or pass it on the command line. If the game is in the
   default Steam location (`C:\Program Files (x86)\Steam\steamapps\common\Wizard of Legend`),
   you can skip this.
2. Build:

```
dotnet build WolMultiplayer/WolMultiplayer.csproj -c Release
dotnet build WolMultiplayer/WolMultiplayer.csproj -c Release -p:GameDir="D:\Games\Wizard of Legend"
```

Output: `WolMultiplayer/bin/Release/net35/WolMultiplayer.dll`. Install it the same way as a
release: copy it, `WolMultiplayer/lib/LiteNetLib.dll`, `WolMultiplayer/lib/System.Runtime.Serialization.dll`
and the `WolMultiplayer/Assets/WolHud` folder into `BepInEx/plugins/`.

| Setting (local.props or `-p:`) | Purpose |
|---|---|
| `GameDir` | Your Wizard of Legend folder (contains `WizardOfLegend.exe`). |
| `GameManagedDir` | Game assemblies folder; defaults to `$(GameDir)\WizardOfLegend_Data\Managed`. Override for a macOS `.app` layout. |
| `BepInExCoreDir` | BepInEx core folder; defaults to `$(GameDir)\BepInEx\core`. |
| `ExtraDeployDirs` | More game folders that Debug builds also deploy to (semicolon-separated). |
| `DeployOnBuild` | `false` stops Debug builds from deploying. |

### Debug vs Release

- **Debug** is the development build. It includes the automated test framework
  (`WolMultiplayer/AutoTest/`, all `#if DEBUG`) and, after every build, **copies the mod
  into the game's `BepInEx/plugins`** (and any `ExtraDeployDirs`), replacing whatever was there.
- **Release** is what players get. No test code, no deployment. Always publish Release builds.

## Researching the game

The mod patches game classes with Harmony, so you will need to read the game's code. Decompile
`Assembly-CSharp.dll` from your own install with [ILSpy](https://github.com/icsharpcode/ILSpy)
(or `ilspycmd`) into a local `decompiled/` folder at the repo root - it is git-ignored. **Never
commit decompiled game code**; it is the game developer's copyrighted work.

## Testing

### Manual (two or more players)

The easiest way is two computers, each with the game and the mod. Testing on one PC needs a
second copy of the game that can run alongside the first:

- `scripts/setup-p2-folder.ps1` creates a lightweight second game folder (default `D:\WoL-P2`) that links
  to your real install's data and uses the [Goldberg Steam Emulator](https://gitlab.com/Mr_Goldberg/goldberg_emulator)
  so Steam's single-instance check doesn't block it. You still need to own the game.
- `scripts/setup-pn-folder.ps1 -Slot 3` (and `-Slot 4`) creates further instances for 3-4
  player tests.
- `scripts/launch-second-instance.ps1` starts the second instance next to a running first one.

Script defaults reflect the original author's paths (`D:\SteamLibrary\...`, `D:\WoL-P2`); pass
parameters to override them.

### Automated harness (Windows)

`scripts/run-autotest.ps1` builds Debug, writes each instance's config to run a named scenario, launches
2-4 game instances, watches their logs for `[AUTOTEST] PASS|FAIL` results, captures window
screenshots, and prints a verdict (exit code 0 PASS, 1 FAIL, 2 INCOMPLETE, 3 ERROR, 4 STUCK):

```
.\scripts\run-autotest.ps1 -Scenario udp-validate
.\scripts\run-autotest.ps1 -Scenario versus-duel-4p -Instances 4
.\scripts\run-autotest.ps1 -Scenario tcp-regression -UseTcp
```

- **It force-closes every running Wizard of Legend process** at start and end. Steam must be
  running (instance 1 launches through Steam).
- Run one harness at a time - instances share log files and the network port.
- Scenarios drive real input through the same pipeline a human uses; combat bots cast their real
  loadouts. The scenario list is in `WolMultiplayer/AutoTest/AutoTestRunner.cs`.
- Evidence (logs, transcripts, PNGs) lands in `autotest-runs/<timestamp>/` (git-ignored).

## Contributing

- **Explain the why.** Changes should come with evidence (logs, a failing scenario, decompiled
  source) and fix the root cause rather than stacking guards. Record significant decisions and
  root causes in PROGRESS.md.
- **Network protocol changes**: bump `NetManager.ProtocolVersion` whenever the wire format
  changes (new message type or changed payload). Mismatched versions are refused at connect.
- **net35 constraints**: no `lock` keyword or 2-argument `Monitor.Enter`, no `Span<T>`,
  `IReadOnlyList<T>` or `ValueTuple`. Use `Monitor.Enter(o); try { ... } finally { Monitor.Exit(o); }`.
- **Patching game types**: types whose static initializers need game data (`Player`, `Enemy`,
  `Health`, ...) must be patched in `Plugin.EnsureDeferredPatches()`, not with attributes -
  otherwise Harmony's PatchAll fails and every patch is lost. See AGENTS.md "Critical gotchas".
- **Keep `.ps1` scripts pure ASCII** (Windows PowerShell 5.1 misreads UTF-8 without a BOM).
- Releases: see "Publishing a release" in AGENTS.md.

By contributing you agree that your contributions are licensed under the project's
[MIT License](../LICENSE).
