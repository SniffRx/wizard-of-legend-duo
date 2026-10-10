# Wizard of Legend Online Multiplayer

Play **Wizard of Legend online with up to 4 players** - co-op runs through the dungeon, or
free-for-all versus matches. The base game only supports two players on one screen; this mod
lets friends join over the internet or your local network, each on their own computer.

## Features

- **Online co-op for 2-4 players** - explore the hub, change your loadout, run the dungeon,
  share gold, relics and shop purchases, fight enemies together.
- **Online versus for 2-4 players** - free-for-all rounds, last wizard standing wins, with win
  counters for every player and a rematch option.
- **Your own wizard** - every player keeps their own outfit and arcana from their own save.
- **Join mid-game** - friends can join (or rejoin after a disconnect) while a session is running.
- **Connection display** - your ping and signal strength are shown in the top-right corner.

What's new in each version: see the [changelog](CHANGELOG.md).

## Before you start

- **Every player needs their own copy of Wizard of Legend** and must install this mod.
- **Everyone must use the same version of the mod.** If versions differ, the game tells you
  and refuses the connection.
- **Back up your save first** (recommended). The mod adjusts save data to make room for 4
  players. Save locations:
  - Windows: `%USERPROFILE%\AppData\LocalLow\Contingent99\Wizard of Legend`
  - macOS: `~/Library/Application Support/Contingent99/Wizard of Legend`
  - Linux / Steam Deck (Proton): `steamapps/compatdata/445980/pfx/drive_c/users/steamuser/AppData/LocalLow/Contingent99/Wizard of Legend`

## Platform support

| Platform | Status |
|---|---|
| Windows | Supported and tested |
| Linux / Steam Deck (via Proton) | Should work (uses the Windows version of the game) - not yet tested |
| macOS | Untested - may work, see the macOS notes below |

Players on different platforms can play together as long as everyone has the same mod version.

## Installation

### Step 1 - Install BepInEx 5 (the mod loader)

Download **BepInEx 5.4.x** (5.4.23 is tested) from the
[BepInEx releases page](https://github.com/BepInEx/BepInEx/releases). Use version 5, not 6.

**Windows**
1. Download `BepInEx_win_x64_5.4.x.zip`.
2. Extract it into your Wizard of Legend folder, next to `WizardOfLegend.exe`
   (in Steam: right-click the game > Manage > Browse local files).
3. Start the game once and quit. A `BepInEx/plugins` folder now exists.

**Linux / Steam Deck (Proton)**
1. Download `BepInEx_win_x64_5.4.x.zip` (the Windows version - the game runs through Proton).
2. Extract it into the game folder, next to `WizardOfLegend.exe`.
3. In Steam, open the game's Properties > Launch Options and enter:
   `WINEDLLOVERRIDES="winhttp=n,b" %command%`
4. Start the game once and quit.

**macOS (untested)**
1. Download the macOS/Unix build of BepInEx 5.4.x.
2. Extract it into the game folder and follow the
   [BepInEx installation guide](https://docs.bepinex.dev/articles/user_guide/installation/index.html)
   to set up `run_bepinex.sh` and the Steam launch option.
3. Start the game once and quit. If it works on your Mac, please let us know!

### Step 2 - Install the mod

1. Download `WolMultiplayer-vX.Y.Z.zip` from the
   [Releases page](https://github.com/SlightlyEpic/wizard-of-legend-multiplayer-mod/releases).
   The same zip works on every platform.
2. Extract it into `BepInEx/plugins/` inside your game folder, so that folder contains:
   - `WolMultiplayer.dll`
   - `LiteNetLib.dll`
   - `System.Runtime.Serialization.dll`
   - the `WolHud` folder (connection signal icons)
3. Start the game. You should see a new **Online Multiplayer** option on the title screen.

## How to play

### Connecting

1. Everyone starts the game and picks **Online Multiplayer** on the title screen.
2. **The host** picks **Host Game**. The screen shows "Hosting on port 7890...".
3. **Everyone else** picks **Join Game**, types the host's IP address and presses Enter.
   The IP is remembered for next time.
4. Once connected you'll see "Connected!". Leave the menu - **only the host chooses what to
   play**. Everyone else waits on the title screen and is brought along automatically.

### Co-op

1. The host picks **Two Players** on the title screen.
2. The host joins with their wizard as usual. The other players appear next to them
   automatically, with their own outfits and arcana.
3. Play as normal: visit the hub NPCs, enter the dungeon, fight, loot and shop together.

Tip: if the host has never finished the tutorial, **Two Players** starts the tutorial
instead. The host should complete the tutorial in single player first.

### Versus

1. The host picks **Versus** on the title screen.
2. Everyone fights in free-for-all rounds - the last wizard standing wins the round.
3. When the match ends, the winner chooses rematch or exit.

### Good to know

- **Pausing only opens your own menu.** The game keeps running for everyone, so your wizard can
  still be hit while you're in the menu.
- **Each player's camera follows their own wizard.**
- **Joining late:** players can join while the host is already playing. They're brought to the
  host's current floor (occasionally on the next floor change).
- **Leaving:** if a guest leaves, everyone else keeps playing. If the host leaves or the
  connection drops, everyone returns to the title screen.

## Playing over the internet

The host's IP address is what other players type into **Join Game**.

- **Same house / local network:** use the host's local IP address (for example `192.168.1.20`).
- **Over the internet**, either:
  - **Use a virtual LAN tool** (easiest) such as Tailscale, ZeroTier or Radmin VPN. Everyone
    joins the same virtual network and uses the host's address from that tool. No router setup.
  - **Or forward a port:** the host forwards **UDP port 7890** on their router to their computer
    and gives friends their public IP address.
- Only the host needs an open port. Guests don't.
- If a firewall prompt appears when hosting, allow the game.

The host plays with no delay; guests feel their connection's ping. The game plays best with
low ping (nearby players or a local network).

## Settings

Settings are in `BepInEx/config/dev.wol.multiplayer.cfg`, created the first time you start the
game with the mod. Edit it while the game is closed.

| Setting | Default | What it does |
|---|---|---|
| `HostIP` | `127.0.0.1` | The last IP you joined (set automatically by Join Game). |
| `UseUDP` | `true` | Network mode. Leave it on. **All players must have the same value.** |
| `MaxPlayers` | `4` | Maximum players in the host's session (2-4). Only the host's value matters. |
| `OwnSnapThreshold` | `1.5` | How far your own wizard may drift from the host's version before it is corrected. Higher = smoother movement on laggy connections, but corrections are bigger when they happen. |
| `InputDelayEqualization` | `false` | Experimental fairness option: delays other players' inputs to even out the host's latency advantage in versus. |

## Known limitations

- Guests play with their connection's delay; the host does not. Best with low ping.
- Some co-op details are still being polished: a few enemy animations and effects may look
  slightly different on guests' screens, and summoned minions can behave a little differently
  between screens.
- The end-of-match winner text may show "P1"/"P2"-style names for players 3 and 4.
- Maximum 4 players.

## Troubleshooting

**No "Online Multiplayer" option on the title screen**
- BepInEx isn't running or the mod files are in the wrong place. Check that a
  `BepInEx/LogOutput.log` file exists after starting the game, and that the three `.dll` files
  are directly inside `BepInEx/plugins/`.
- Linux / Steam Deck: check the launch option from the installation steps.

**Can't connect**
- Double-check the host's IP address.
- Make sure the host chose **Host Game** before you pressed Enter.
- Internet play: the host must forward **UDP 7890**, or everyone must be on the same virtual
  LAN (see above). Allow the game through the host's firewall.
- Everyone needs the same mod version and the same `UseUDP` setting.

**"Lobby full" or version mismatch message**
- The session already has the maximum number of players, or someone has a different mod
  version. Everyone should install the same release.

**Reporting a bug**
Open an issue on the
[Issues page](https://github.com/SlightlyEpic/wizard-of-legend-multiplayer-mod/issues).
Please include `BepInEx/LogOutput.log` from every player involved, and describe what happened.

## Source code and license

The mod is open source under the [MIT License](LICENSE): you can read the code, audit it,
modify it and share your changes. To build it yourself or contribute, see
[docs/BUILDING.md](docs/BUILDING.md). Third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This is an unofficial fan project, not affiliated with or endorsed by the makers of Wizard of
Legend.

## Uninstalling

Delete `WolMultiplayer.dll`, `LiteNetLib.dll`, `System.Runtime.Serialization.dll` and the
`WolHud` folder from `BepInEx/plugins/`. To remove BepInEx completely, also delete the
`BepInEx` folder, `winhttp.dll` and `doorstop_config.ini` from the game folder (and remove the
launch option on Linux / Steam Deck / macOS).
