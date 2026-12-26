# VoxelTycoonMP

**[Русский](README.md) | English**

An unofficial multiplayer mod for [Voxel Tycoon](https://store.steampowered.com/app/732050/Voxel_Tycoon/).
It lets you share one world with a friend or a group, over Steam or a local network.

**Status:** beta. **Protocol:** 38. **License:** MIT.
**Steam Workshop:** [Multiplayer BETA](https://steamcommunity.com/sharedfiles/filedetails/?id=3821840070).
Not affiliated with the developers of Voxel Tycoon.

![Multiplayer main menu](docs/screenshots/menu.png)

## Why this exists

The mod grew out of wanting to play Voxel Tycoon together. My friend and I have spent a lot of
time in this game, and at first we just watched demos and imagined building one shared world.

At first it was an experiment for us. Over time I wanted to make it proper: add a UI, permissions,
saves, support for different versions and game modes. Now I am developing the mod together with
you - thanks to everyone who reports bugs, shares ideas and tests it. If something is broken or
missing, open an issue: the project keeps getting additions and improvements.

## What's inside

- A shared world: buildings, rails and roads, terrain, vehicles, production, cities and money.
  Changes are synchronized in real time.
- Two party modes: **Together** - one company for everyone; **Separate businesses** - each player
  has their own company, money, research, region licenses and contracts.
- Steam connection: invites, a friend in the list, or a 6-character room code. LAN joining is
  supported too.
- Guest permissions: building, demolition, vehicles, terrain, electrification, research, licenses,
  finance and ownership restrictions.
- The Access list is stored per world.
- Chat, player cursors with names, live build previews, a chronicle of actions; on 0.90 —
  the official world map and minimap (the mod's own map is removed), on 0.89 — the mod map/minimap.

Screenshots come from a test run; player names and data in them are fictional.

| Saving | Permissions | HUD |
|---|---|---|
| ![Saving](docs/screenshots/saving.png) | ![Permissions](docs/screenshots/permissions.png) | ![HUD](docs/screenshots/hud.png) |

## Requirements

- Windows and Voxel Tycoon installed from Steam.
- All players must have the same game version, the same mod build and the same set of mods.
- For Steam play: Steam running and signed in.
- For building from source: .NET SDK (C# 11, .NET Framework 4.8) and Python 3.

**Game versions:** the main archive is `VoxelTycoonMP-universal-v209-v207.1-workshop.zip`:
it picks **v209** (0.90, protocol 38) or **v207.1** (0.89, protocol 37) automatically.
Separate build archives remain available. Both peers must match on game and mod version;
see [GAME_VERSION_SUPPORT.md](docs/GAME_VERSION_SUPPORT.md) and
[UNIVERSAL_LOADER.md](docs/UNIVERSAL_LOADER.md).

## Getting started

### Steam Workshop

The mod is published in [Steam Workshop: Multiplayer BETA](https://steamcommunity.com/sharedfiles/filedetails/?id=3821840070).
Subscribe in Steam and enable it in the game.

### From source

1. Clone the repository into the game folder:
   `<Steam>/steamapps/common/VoxelTycoon/VoxelTycoonMP/`.
2. Build Release:

   ```bat
   dotnet build src\VoxelTycoonMP.csproj -c Release
   ```

   The DLL, `mod.json` and generated localization will be placed in the game's
   `Content\multiplayer_poc`.
3. Start the game and open multiplayer in the main menu.

If the repository is not inside the game folder, pass its path:
`dotnet build src\VoxelTycoonMP.csproj -c Release -p:GameDir="C:\...\VoxelTycoon"`.
After a game update the mod has to be rebuilt: it references game assemblies from
`VoxelTycoon_Data\Managed`.

## How to play

**Host:** main menu → "Play online" → "Create game" or "Load world".
A room with a code for friends opens after loading.

**Guest:** main menu → "Play online" → "Join a game". Pick a friend, find a game on the local
network, or enter the 6-character code. Steam invites work too.

The guest does not keep the world: every join downloads a fresh copy from the host. While in beta,
keep a backup of your save. More: [docs/HOW_TO_PLAY.en.md](docs/HOW_TO_PLAY.en.md).

## Build and tests

The repository is meant to be run from inside the game folder, as described above.

```bat
tools\fast.cmd
tools\verify_all.cmd
```

- `tools\fast.cmd` - quick build without deploying, followed by `patchtest`.
- `tools\verify_all.cmd` - Release build, localization checks, all `patchtest` and `protocoltest`
  suites, and the audit. It updates `Content\multiplayer_poc` of the installed game.
- `verify_all` needs Obfuscar (install once):
  `dotnet tool install --tool-path tools\release\.tool Obfuscar.GlobalTool --version 2.2.50`.
- The live harness in `tools\livetest\` needs running Steam and two copies of the game; it is not
  part of the production build.

## Update checking

On startup the mod compares its version with `version.json` on `main` in this repository. If a
new version is available on GitHub, it shows a one-time non-blocking notification with a button
to open Steam Workshop. The check runs in the background and is silently skipped when offline.
There is also a manual "Check for updates" button in "Multiplayer settings → Diagnostics".

When releasing a new mod version, update `MpLog.ModVersion` and `version.json`; the
`patchtest --hygiene` suite checks that they match.

## Project layout

| Path | What is there |
|---|---|
| `src/VoxelTycoonMP/` | core: sessions, message handlers, mod lifecycle |
| `src/VoxelTycoonMP.Net/` | protocol, transport, Steam P2P, SaveSync |
| `src/VoxelTycoonMP.Patches/` | Harmony patches for the game |
| `src/VoxelTycoonMP.Ui/` | windows, HUD, map, notifications |
| `patchtest/`, `protocoltest/` | automated checks |
| `tools/` | build, localization, audit, live harness |
| `PROTOCOL.md` | protocol and message classification |

## How this project was made

The mod is written by its author with AI tools. AI helped with code, documentation and review; the
tasks, decisions, in-game testing and release are the author's.
Bugs are possible, so issues and PRs are welcome. Run `tools\verify_all.cmd` before a PR and read
[CONTRIBUTING.md](CONTRIBUTING.md).

I know some people dislike neural networks. But here they helped brighten up boring days with my
friend. I hope they help you spend time with your friends too.

## Known limitations

- Vehicles may "jump" on the guest's screen at very high game speed.
- Production bars sometimes move in steps.
- Joining a large world takes a while; the host may freeze for a few seconds.
- Huge demolitions (tens of thousands of objects) are rejected on purpose.
- Game updates may break the UI and cause rare desynchronization.

## Security

The mod has no telemetry. Traffic goes directly between players via Steam P2P or LAN, with no
third-party servers. The host is the source of truth: clients send intents, and the host applies
world changes.

Report security issues privately: [SECURITY.md](SECURITY.md).
The source code is licensed under MIT ([LICENSE](LICENSE)); the license does not cover Voxel
Tycoon, its assets, or libraries shipped with the game.
Voxel Tycoon is a trademark of its respective owner.
