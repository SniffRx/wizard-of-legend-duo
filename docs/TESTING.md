# Test scope for 1.3.6

Game: Wizard of Legend Steam build 8336037, Unity 5.6.7 Mono. Plugin: net35. Bridge: .NET 8 Windows x64. Protocol: 15.

## What was observed

Focused automated scenarios run two actual isolated Windows game instances. The development audit collected two consecutive passing runs per listed feature, 32 selected scenario pairs in total; these are not 32 full playthroughs. Saved passing logs contained no error/exception lines. Private logs are not published because they contain machine/account information.

| Area | Checked behavior |
|---|---|
| Input / Tab | Separate player slots; native inventory opens and closes |
| Combat | Guest and host melee/ranged attacks cause native host Health.TakeDamage and kill alerted Ghouls; no injected damage |
| Movement | Acknowledged position correction, convergence after native portal coroutine, stable movement/stop and wallets |
| Death / rooms | Native ghost, souls, revival, gate repair/unlock and one host reward chest |
| Spikes | Walking control is damaged; a native dash is safe across static and ordinary active spikes |
| Shops | Host stock/prices, actual guest F purchases, exact recipient, duplicate-request protection, reconnect and guest save preservation |
| Boss | Real EarthBoss is assigned a host enemy identity; death/outro/chest/actual loot and reconnect parity |
| Default post-boss duel | Native PvP transition/unpause, diagnostic loser death, native restore, no false ghost, reward parity |
| Ground reward | Real guest F produces exactly one native host PickUpSkill for slot 1; host loadout unchanged |

The jitter profile targets RTT 150 ms with spikes to 500 ms and 1% packet loss. Additional constant-delay spike tests used 250 ms each way, jitter up to 30 ms and 1% loss; measured final RTT was about 507–518 ms. Direct UDP carried these gameplay tests; they are not Steam WAN certification.

The shared codec/lifecycle suite plus actual Windows Raw Input helper IPC/shutdown passed 22 checks. Release startup with the external keyboard helper passed twice in an isolated real game copy. Neither test presses real physical devices. Full Release builds succeeded; existing warnings remain.

## What the tests do not establish

Boss lifecycle fixtures explicitly set boss death; the default duel fixture explicitly sets the loser. In separate organic boss-fight attempts, both players dealt genuine damage but the bots died. Full organic victory, all five bosses, every relic effect, a complete dungeon, new-build two-account WAN and Proton runtime are not certified.

The source scenarios are in WolMultiplayer/AutoTest and are compiled only in Debug. Test isolation and fixture setup matter: never point automated saves or process cleanup at a personal game session. See BUILDING.md and KNOWN-ISSUES.md before running inherited tools.
