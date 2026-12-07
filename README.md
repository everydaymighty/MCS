# MCserver

A desktop app that lets you and your friends share hosting duties for a Minecraft Modrinth modpack server. Anyone in the group can take over hosting at any time, and the world save follows.

For the full architecture, read **[DESIGN.md](DESIGN.md)**. If something breaks, see **[TROUBLESHOOTING.md](TROUBLESHOOTING.md)**.

---

## What works in v0.5

Full single-machine-tested handoff flow:

- Browse + install Modrinth modpacks (**Fabric, NeoForge, and Forge** loaders supported).
- **Import a CurseForge server pack** (e.g. **All the Mods 10**): download the pack's *Server Pack* zip from CurseForge (Files → pick the version → Additional Files), then click **Import server pack (.zip)…**. NeoForge and Forge server packs are supported. Everyone in the group must import the **same zip file** (the pack's name comes from the file name).
- Start a Minecraft server from any installed pack.
- Auto-discover friends on your tailnet.
- **Claim host** to become the active server for your group.
- **Hand off host** to a friend — your server saves, stops, the world zips and streams over the tailnet to them, and their server starts. Everyone's UI updates to show the new connect address.
- Send console commands from the UI.
- Toast notifications for handoff events, install completions, server-ready, etc.

The full host-swap flow needs two machines on the same tailnet to actually exercise — but each component is wired and the protocol is implemented.

---

## Project layout

```
MCserver/
├── DESIGN.md           ← read this first
├── README.md           ← you are here
├── package.json
├── main.js             ← Electron main + orchestrators (claim/release flow)
├── preload.js          ← safe API surface for the UI
├── src/
│   ├── modrinth.js     ← search + install Modrinth packs   ✅
│   ├── server.js       ← spawn/control the MC server       ✅
│   ├── network.js      ← Tailscale CLI wrapper             ✅
│   ├── handoff.js      ← TCP protocol for who-is-host      ✅
│   └── worldsync.js    ← P2P world transfer over TCP       ✅
├── renderer/
│   ├── index.html      ← UI shell
│   ├── styles.css      ← polished dark theme
│   └── renderer.js     ← UI logic
└── packs/              ← installed modpacks (gitignored)
```

---

## Download (friends start here)

Get **MCserver-Setup-x.y.z.exe** from the [latest release](https://github.com/everydaymighty/MCS/releases/latest) and run it. You don't need Node.js or npm.

- **Java** is downloaded automatically the first time a server needs it, into `%APPDATA%\MCserver\java`. It's the right version for the pack, nothing is installed system-wide, and you don't need admin rights.
- **Tailscale**: if it's missing, the app shows an **Install Tailscale** button that downloads and opens the official installer.
- Packs and worlds live in `%APPDATA%\MCserver\packs`. Uninstalling the app keeps them.
- **⟳ Update** downloads and installs the newest release (stop hosting first).
- Windows SmartScreen may warn about an unsigned app. Click *More info → Run anyway*.

To publish a new version, bump `version` in `package.json`, then push a tag `v<version>`. GitHub Actions builds the installer and attaches it to a release. Every push and pull request also builds an installer you can download from the Actions run's *Artifacts*.

## Setup (developers)

### One-time, per friend

1. **Node.js (LTS)**: https://nodejs.org/
2. **Java 21**: https://adoptium.net/ (Java must be on PATH)
3. **Tailscale**: https://tailscale.com/download — everyone signs into the same tailnet

### Run the app

From the project folder:

```
npm install
npm start
```

Run the tests with:

```
npm test
```

### Two ports the app needs

Both are used over Tailscale only — no public exposure:

| Port  | Used for                                                         |
| ----- | ---------------------------------------------------------------- |
| 25565 | The Minecraft server (only when you're host)                     |
| 25580 | Host coordination — who's hosting, handoff requests              |
| 25581 | World sync — incoming world saves from a previous host           |

Windows Defender will prompt on first run; allow them.

---

## How a session goes

1. **One person** installs a pack and clicks **Claim host**. The big status banner turns green: "You are hosting [pack]". The address shown is your Tailscale IP. Your friends' app updates automatically to "[your name] is hosting".
2. **Friends** join in Minecraft → Multiplayer → Direct Connect → paste the address. (Click "Copy" in the banner.)
3. When **you need to leave**: in the **Friends** panel, click "Hand off →" next to whoever should take over. Watch the toasts:
   - "Asking peer to take host..."
   - "Saving + stopping your server..."
   - "Sending world to [friend]..."
   - "[friend] is now hosting"
4. Friends' Minecraft will disconnect (server changed machines). Each friend clicks the **Copy** button in their banner for the new address and reconnects in Minecraft.

---

## Known gotchas

- **Pack must be installed on every host.** v0.3 doesn't ship the mod files in the world sync. Each potential host has to install the pack first. (Easy to add later — just transfer the whole pack folder.)
- **Direct Connect re-paste**: When the host changes, Minecraft doesn't re-resolve the address. Friends have to copy the new address from the banner. Future polish: auto-edit `servers.dat`.
- **Java on PATH**: `java -version` must work in your shell. If it doesn't, the server won't start.
- **Big worlds**: Currently the whole world is zipped into memory before sending. Fine up to ~500 MB. Streaming the zip is on the TODO list.
- **`online-mode=true`** is set in server.properties by default, so everyone needs a real Minecraft account. Edit `packs/<slug>/server.properties` to change it.
- **Only Tailscale peers can talk to the app.** The coordination (25580) and world-sync (25581) ports ignore anyone outside your tailnet, and a world is only accepted from the friend you just agreed to take over from. The previous world is kept in `packs/<slug>/world.previous` after each handoff.

---

## Roadmap

- ⬜ Auto-edit clients' `servers.dat` so friends don't have to re-paste the address.
- ✅ NeoForge + Forge loader support in `src/modrinth.js` (Quilt still TODO).
- ⬜ Stream the world zip to disk while sending (so giant worlds don't OOM).
- ⬜ Optional: ship the whole pack (mods + world) on handoff so receivers don't need to pre-install.
- ⬜ Discord-style presence ("Alice is playing", "Bob is AFK").
- ⬜ Auto-pause server when no players for N minutes.
