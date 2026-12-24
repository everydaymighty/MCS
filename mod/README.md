# Mono (game mod)

The mod for the Mono pack. It runs on the server and on every player's game (it adds a block, so everyone needs the same jar). It also brings MCserver into the game. It talks to the MCserver
app on the same PC over `http://127.0.0.1:25583` (see `native/MCserver/Core/LocalLink.cs`).

**Start room (server side)**

- The first time a player joins a world, they arrive in a white room (the `mono:lobby` dimension).
- Walking into the portal on the north wall takes them to the world's normal spawn.
- `/mono lobby` goes back to the room; `/mono spawn` (from the room) goes to the world spawn.
- Only creative players can break or use blocks in the room.

**Friends (client side)**

- **Friends screen**: press **G** (rebindable under Controls > Mono), or use the
  **Friends** button in the top-left of the title and pause menus. Shows everyone on your
  Tailscale network, whether their MCserver is open and what they're doing.
- **Host overlay**: top-left while playing, a green dot with the host's name (yellow while their server starts) and the friends online. **H** shows or hides it (remembered in `config/mono-client.txt`).
- **Join** whoever is hosting, straight from the screen.
- **Host** this pack from your PC when nobody is hosting. Works when the game folder was set
  up by MCserver (it reads `mcserver-pack.json`). You join automatically once the server is up.
- **Invite** a friend to the server being hosted. They get a pop-up in game and in MCserver.
- **Pass host** to a friend while you're hosting. MCserver saves the world, sends it to them,
  and their PC becomes the server. Everyone who was playing rejoins the new host automatically.
- **Skins**: a skin made in MCserver (Edit skin) shows in the game, yours and your friends', on every
  server and in the player list. Each player needs this mod to see them; a new skin shows within seconds of
  MCserver getting it. Anyone without one keeps their usual skin.
- Pop-ups when a friend opens MCserver or starts hosting.

Your name comes from MCserver's Minecraft name (taken from your launcher). There is no
Microsoft sign-in.

## Building

One codebase, one jar per loader (`common/` holds almost everything; `neoforge/` and
`fabric/` are thin entry points). Needs Java 21. On this PC Prism's bundled Java works:

```powershell
$env:JAVA_HOME = "$env:APPDATA\PrismLauncher\java\java-runtime-delta"
.\gradlew.bat build
```

Jars land in `neoforge/build/libs/` and `fabric/build/libs/` (`mono-<loader>-1.21.1-<version>.jar`); copy them to `dist/` as `mono-<loader>-1.21.1.jar` (stable names MCserver uses).

Scripted in-game checks: `.\gradlew.bat :neoforge:runClient -Pselftest=lobby` (new world, start room, portal) `-Pselftest=friends` (needs something answering on 127.0.0.1:25583), or `-Pselftest=skins` (with `python3 selftest/link.py` running). GitHub runs the skins one on every pull request that changes `mod/` (`.github/workflows/mod.yml`). Screenshots go to `neoforge/run/screenshots/`.
The Fabric jar also runs on Quilt, and needs Fabric API.

## Adding another Minecraft version or Forge

Copy this folder per Minecraft version (game code changes between versions), adjust
`gradle.properties`, and fix what no longer compiles. For Forge, add a `forge/` entry point
the same way as `neoforge/` (Forge 1.20.1 uses `RegisterKeyMappingsEvent`, `TickEvent.ClientTickEvent`
and `ScreenEvent.Init.Post` too).
