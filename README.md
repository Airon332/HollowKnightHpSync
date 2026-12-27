# HpSync

English | [Русский](README.ru.md)

**HpSync** is a co-op synchronization addon for [Hollow Knight Multiplayer (HKMP)](https://github.com/Extremelyd1/HKMP). It keeps enemy health, boss fights, vertical lifts and several co-op mechanics in sync for everyone playing Hollow Knight together.

## What is HpSync?

In HKMP multiplayer every player runs their own copy of the game, so without extra synchronization enemies can have different health, bosses can attack at different times and lifts can be on different floors. HpSync solves this for combat: in each scene the HKMP server chooses one player as the scene host, and the host's data becomes authoritative for everyone else.

HpSync 1.8.0 synchronizes:

- enemy health and death — all active `HealthManager` enemies, including regular enemies and bosses;
- movement, rotation, scale and PlayMaker FSM attacks (shockwaves, falling rocks, phases, etc.) for bosses, minibosses and regular enemies;
- boss encounters — synchronized start of the Mantis Lords fight, blocked arena entry while the fight is active and victory credit for all participants;
- vertical lifts in the current scene (Ruins, mines, stag stations, White Palace) — with 2+ players in the scene the host drives the lift and clients ride it with their hero;
- co-op features v1.7.0: boss health scaling by the number of players in the room, boss target switching (experimental), shared boss kill credit and calling Ruins lifts from the client;
- experimental v1.8.0 features: Ghost Warrior start synchronization and Hornet barb breaking synchronization.

World progress and quests (NPCs, doors, keys, charms, save flags, etc.) are **not** synchronized. It is best to start a new save together with all players (or play on saves with identical progress) and to back up saves before a co-op session.

For fuller world synchronization (map, benches, bosses, doors, levers, walls and more), it is recommended to also install [MapSyncMod](https://github.com/wdghzym/HollowKnight.MapSyncMod). It works together with [ItemSyncMod](https://github.com/Shadudev/HollowKnight.MultiWorld); see the MapSyncMod repository for its dependencies (MapChanger, Benchwarp, RecentItemsDisplay).

## Install

### Requirements

- Hollow Knight for PC, version **1.5.78.11833-77** (Steam / GOG) with the [Hollow Knight Modding API](https://github.com/hk-modding/api) installed.
- [HKMP](https://github.com/Extremelyd1/HKMP) **strictly v2.4.3** on every player's PC and on the server. HpSync 1.8.0 is built against this HKMP version.
- **HpSync 1.8.0** on every player's PC and on the server. HKMP checks that networked addons match, so all players and the server must use the same HpSync version. Version 1.8.0.
- No other mods that intercept enemy HP/damage or change enemy AI.

### Modding installer

[Lumafly](https://github.com/themulhima/lumafly) is a modding installer for Hollow Knight 1.5.
Using [this link](https://themulhima.github.io/Lumafly?download) will automatically download the correct version of the Lumafly installer for your OS.
Lumafly installs the Modding API for you and can install HKMP and other mods from its catalog. HpSync itself is not in the Lumafly catalog, so install it manually as described below.

### Manual install

You need `HpSync.dll` from the [Releases page](../../releases) (or from the `dist` folder of this repository).

1. Close the game.
2. Copy `HpSync.dll` into the mods folder, for example into a separate `HpSync` folder:
   - **Windows**: `C:\Program Files (x86)\Steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed\Mods\HpSync\`
   - **Linux**: `~/.local/share/Steam/steamapps/common/Hollow Knight/hollow_knight_Data/Managed/Mods/HpSync/`
   - **Mac**: `~/Library/Application Support/Steam/steamapps/common/Hollow Knight/hollow_knight.app/Contents/Resources/Data/Managed/Mods/HpSync/` (inside the app package: `content -> resources -> data -> managed -> mods`).

   If the game is installed on another drive, change the path accordingly. The folder can be named anything as long as it is inside `Managed\Mods\`; the Modding API scans it recursively. You can also put `HpSync.dll` next to `HKMP.dll` — HKMP will pick up the addon automatically.
3. Launch the game once. HpSync will register its client and server addons and create `HpSync.json` with default settings next to `HpSync.dll`.
4. Repeat on every player's PC.

### Dedicated server

The HpSync server addon does not use Unity or game libraries, so it can run on a dedicated HKMP server:

1. Extract the official `HKMPServer.zip` v2.4.3.
2. Put `HpSync.dll` 1.8.0 next to `HKMPServer.exe`.
3. Start the server with the port as an argument, for example `HKMPServer.exe 26940`. The server log should contain:
   `[HpSync] Server relay addon initialized (HKMP v2.4.3)`
4. Every player connecting to the server must also have `HpSync.dll` 1.8.0.

If you host the game through the in-game HKMP menu, the server addon is registered automatically — you only need HpSync on every player's PC.

### Checking that the mod is loaded

The Modding API log (`ModLog.txt`) should contain lines like these:

```text
[HpSync] Registered client addon HpSync v1.8.0
[HpSync] Registered server addon HpSync v1.8.0
```

If you see `HKMP assembly was not found` or a message saying this build targets HKMP v2.4.3, check that HKMP 2.4.3 is installed and that `HpSync.dll` lies inside `Managed\Mods\...`.

## Usage

1. Make sure every player and the server (if you use one) have HKMP 2.4.3 and HpSync 1.8.0.
2. Launch Hollow Knight and host or join a game through the HKMP menu as usual.
3. Play. HpSync has no in-game UI: as soon as players are in a scene together, the server chooses a scene host and synchronization starts automatically.

On first launch HpSync creates `HpSync.json` next to `HpSync.dll`. The default settings are fine for most games; the file can be edited in a text editor while the game is closed, and changes take effect after a restart. Each client reads its own file, so it is best to keep the same settings for everyone.

### Known issues

- **Ghosts may not be synchronized yet.** The Ghost Warrior start synchronization (`SyncGhostStart`, v1.8.0) is experimental: a ghost summoned by one player may not appear or activate for the others.
- **Possible bugs with Hornet at Kingdom's Edge.** The Hornet barb synchronization (`SyncHornetBarbs`, v1.8.0) is also experimental and may misbehave during the Hornet fight at Kingdom's Edge.
- **Start a new save.** World progress, quests and save flags are not synchronized, so it is best to start a new game together with all players (or use saves with identical progress). Back up your saves before playing.
- Experimental features can be disabled in `HpSync.json`: set `"SyncGhostStart": false` and/or `"SyncHornetBarbs": false`.

## Bug reports

The mod may contain bugs. If you find a bug, please message me on Discord: https://discord.com/users/624654080702414874 — my username is **airon332**. Please attach the logs and details described below.

### How to enable logs

1. Close the game.
2. Open `HpSync.json` next to `HpSync.dll` (by default `...\Hollow Knight\hollow_knight_Data\Managed\Mods\HpSync\HpSync.json`) in Notepad or any text editor.
3. Set `"VerboseLogging": true` and save the file. The default Modding API logging level (`LoggingLevel: 2`) is enough; no other settings are needed.
4. Launch the game, reproduce the bug, and close the game.

### Where to find the logs

Hollow Knight's logs are stored in the game's persistent data folder:

- **Windows**: `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight\`
- **Mac**: `~/Library/Application Support/unity.Team Cherry/Hollow Knight/`
- **Linux**: `~/.config/unity3d/Team Cherry/Hollow Knight/`

On Windows, paste `%appdata%\..\LocalLow\Team Cherry\Hollow Knight` into the address bar of File Explorer or the Run dialog to open the folder.

Needed files:

- `ModLog.txt` — the Modding API and mods log; this is where `[HpSync]` lines are written. If the bug happened during an earlier launch, look for the matching log in the `Old ModLogs` folder (the Modding API keeps recent logs there).
- `Player.log` — the Unity game log (useful for crashes and freezes; attach `Player-prev.log` too if the game crashed and was launched again).

### What to include in a bug report

- `ModLog.txt` (current or the matching one from `Old ModLogs`) and `Player.log`.
- HpSync and HKMP versions on the host and the client, and whether you used a dedicated server or hosted through the in-game menu.
- What happened, what you expected, and the steps to reproduce it: scene / boss / room, who was host, how many players were in the room.

Send the logs and details to me on Discord: https://discord.com/users/624654080702414874 (username **airon332**).
