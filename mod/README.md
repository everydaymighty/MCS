# MCserver Link (game mod)

A client-side mod that brings MCserver into the game. It talks to the MCserver
app on the same PC over `http://127.0.0.1:25583` (see `native/MCserver/Core/LocalLink.cs`).

**What it does**

- **Friends screen**: press **G** (rebindable under Controls > MCserver Link), or use the
  **Friends** button in the top-left of the title and pause menus. Shows everyone on your
  Tailscale network, whether their MCserver is open and what they're doing.
- **Join** whoever is hosting, straight from the screen.
- **Host** this pack from your PC when nobody is hosting. Works when the game folder was set
  up by MCserver (it reads `mcserver-pack.json`). You join automatically once the server is up.
- **Invite** a friend to the server being hosted. They get a pop-up in game and in MCserver.
- **Pass host** to a friend while you're hosting. MCserver saves the world, sends it to them,
  and their PC becomes the server. Everyone who was playing rejoins the new host automatically.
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

Jars land in `neoforge/build/libs/` and `fabric/build/libs/` (`mcserverlink-<loader>-1.21.1-<version>.jar`).
The Fabric jar also runs on Quilt, and needs Fabric API.

## Adding another Minecraft version or Forge

Copy this folder per Minecraft version (game code changes between versions), adjust
`gradle.properties`, and fix what no longer compiles. For Forge, add a `forge/` entry point
the same way as `neoforge/` (Forge 1.20.1 uses `RegisterKeyMappingsEvent`, `TickEvent.ClientTickEvent`
and `ScreenEvent.Init.Post` too).
