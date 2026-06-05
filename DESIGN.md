# MCserver — Design Doc

A desktop app that lets a small group of friends share the responsibility of hosting a
Minecraft Modrinth modpack server. Anyone in the group can "take host" at any time,
and the world save follows whoever is hosting.

---

## The problem in one paragraph

When you and your friends play a custom Modrinth modpack together, one person has to
host the Minecraft server on their PC. If that person wants to leave, the server dies.
Two things have to happen for someone else to take over: (1) the **world save file**
has to get to the new host, and (2) everyone's Minecraft client has to know the
**new IP** to connect to. Doing this manually is annoying. This app automates both.

---

## The 5 components

The app is split into 5 pieces. Each one is a separate module in `src/`.

### 1. Modrinth pack handler (`src/modrinth.js`)
Downloads a `.mrpack` file (Modrinth's modpack format — it's just a ZIP with a JSON
manifest), reads the manifest, downloads every mod listed in it, and lays them out in
a folder structure the Minecraft server expects (`mods/`, `config/`, etc.). Also
figures out which Minecraft version + mod loader (Fabric/Forge/NeoForge) the pack
needs, and downloads the matching server JAR.

The Modrinth API is public and doesn't need a key.

### 2. Server controller (`src/server.js`)
Spawns the Minecraft server as a child process (`java -jar fabric-server.jar nogui`).
Captures its stdout/stderr (so we can show it in the UI), and sends commands to its
stdin (so we can do `/save-all`, `/stop`, etc. when handing off).

### 3. Networking (`src/network.js`)
We're using **Tailscale** to solve the "host's IP keeps changing" problem.

Tailscale is a free VPN-style service. Once everyone installs it and joins the same
"tailnet," each person gets a permanent virtual IP like `100.x.x.x` that **never
changes**, regardless of whose PC is hosting. So if Bob's tailnet IP is `100.64.1.5`,
his friends always connect to `100.64.1.5:25565` in Minecraft — whether Bob is
hosting, or his friend who is using Bob's machine remotely, etc.

When **the host changes**, the IP that friends connect to changes too — to the new
host's tailnet IP. The app handles this by editing each friend's Minecraft server
list automatically (or by them pasting the IP from the app — TBD, both are easy).

This module's job: detect if Tailscale is installed, get the local tailnet IP,
list other peers in the tailnet.

### 4. Host handoff protocol (`src/handoff.js`)
The coordination layer. Has to answer: "who is hosting right now?" and "is anyone
trying to take over?"

For a small friend group, the simplest approach is to make the **current host
publish their status** on a well-known port over the tailnet. Other clients poll
that port. When someone clicks "Take host," they send a `REQUEST_HANDOFF` message
to the current host. The current host:

1. Tells Minecraft `/save-all`
2. Sends `/stop`
3. Waits for the server to shut down cleanly
4. Triggers the world sync to send the world to the new host (component 5)
5. Sends `HANDOFF_DONE` back

The new host then starts their server and broadcasts "I am host now" on the tailnet.

If nobody is hosting yet, whoever clicks "Take host" first becomes host.

### 5. World sync (`src/worldsync.js`)
Zips the `world/` folder, sends it to the new host over the tailnet (direct TCP
stream — no cloud storage, no third party). New host receives, unzips, places it
where the server expects, then starts the server.

For a typical modded world this is ~20-200 MB and over tailnet it transfers in
seconds-to-a-minute.

---

## What a typical session looks like

1. **Bob opens the app.** It shows: "Modpack: Create: Astral. No one is hosting. [Take host]".
2. Bob clicks Take host. App downloads the modpack mods (if not cached), starts the server.
3. UI now shows: "You are hosting. Connect address: `100.64.1.5:25565`. 0 players."
4. Alice and Carl open the app on their PCs. It shows: "Bob is hosting. Connect to `100.64.1.5:25565` in Minecraft." They join in their Minecraft client.
5. Bob has to go. He clicks "Release host," picks Alice from the dropdown.
6. App tells Bob's server to `/save-all` then `/stop`. Zips the world. Streams it to Alice's app over the tailnet. Alice's app unzips it, starts her server.
7. UI on everyone's app now shows: "Alice is hosting. Connect to `100.64.2.8:25565`." Alice and Carl click a "Copy connect address" button, paste it into Minecraft's "Direct Connect," and keep playing.

(Optional polish for later: app could write the new IP directly into Minecraft's
`servers.dat` so users don't have to copy/paste.)

---

## Tech choices (and why)

| Choice                        | Why                                                                      |
| ----------------------------- | ------------------------------------------------------------------------ |
| **Electron** for the desktop app | Cross-platform (Win/Mac/Linux), uses HTML+JS for UI, huge ecosystem.   |
| **Node.js** for backend logic | Same language as the UI; easy to spawn child processes (the MC server). |
| **Tailscale** for networking  | Free for personal use, gives stable IPs, no port forwarding needed.     |
| **Direct TCP** for world sync | Free, fast over tailnet, no third-party storage to set up.              |
| **No central server**         | The "who is hosting" coordination is peer-to-peer over the tailnet.     |

---

## What's hard / unsolved

These are things you'll hit as we keep building:

- **Coordination when nobody is online.** If Alice opens the app and Bob is offline,
  she can't know "was Bob the last host? Does he have the latest world?" Possible fix:
  a small JSON file in a free cloud bucket (Backblaze B2 free tier, or even a GitHub
  Gist) that tracks "last host = Alice, world version = 47, at timestamp X."
- **Crash recovery.** If the host's PC crashes mid-session, the world save on their
  disk is the latest, but the app doesn't know that until Bob comes back online. Same
  fix as above — track version numbers.
- **Java setup.** Each user needs a Java runtime matching what the modpack wants
  (usually Java 17 or 21). The app should detect and download this if missing.
- **Firewall prompts.** First time the MC server starts, Windows Defender will pop a
  firewall prompt. Users have to click "Allow." Document this in the README.
- **Anti-cheat / mod allowlist.** Out of scope — friends trust each other.

---

## Roadmap

- **v0.1 (today)**: Scaffold + stubs. App opens, UI mocks up the flows.
- **v0.2**: Modrinth pack download works. You can install a pack and start a vanilla-ish server.
- **v0.3**: Tailscale detection + display of peers.
- **v0.4**: Single-user server start/stop with logs streaming to UI.
- **v0.5**: Host handoff protocol over tailnet.
- **v0.6**: World sync over tailnet.
- **v1.0**: Polished UI, error handling, auto-update of Minecraft server lists.
