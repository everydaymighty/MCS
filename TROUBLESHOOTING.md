# Troubleshooting

If something is wrong, the first place to look is the **Server panel** on the right side of the app — it shows the live log of the Minecraft server. Most failures will leave a clear error there.

---

## Setup checklist (before you blame the app)

For each friend who's going to play:

| Requirement       | How to install                                      | How to verify                                  |
| ----------------- | --------------------------------------------------- | ---------------------------------------------- |
| Node.js (LTS)     | https://nodejs.org/                                 | Open a terminal, run `node -v` → should print v20+ |
| Java 21           | https://adoptium.net/temurin/releases/?version=21   | Run `java -version` → should print `21.x.x`    |
| Tailscale         | https://tailscale.com/download                      | Run `tailscale status` → should list your devices |
| Minecraft (Java edition) | https://www.minecraft.net/                   | n/a — you already have this if you're reading this |

All four are required. Without Java, the server won't start. Without Tailscale, peers can't find each other.

---

## "Server won't start" — what to look for

After clicking **Claim host**, the server log streams in. Common failures and what they mean:

### `Java not found on PATH`
The app calls `java` directly, which depends on `java` being in your shell's PATH.
- **Windows:** install Java 21 from Adoptium (linked above), and during install make sure **"Set JAVA_HOME"** and **"Add to PATH"** are checked. Restart the app.
- **Mac:** `brew install --cask temurin@21`
- **Linux:** `sudo apt install temurin-21-jdk` (after adding Adoptium's apt repo) or `sudo pacman -S jdk-openjdk` on Arch.

### `UnsupportedClassVersionError`
Your Java is too old for the modpack's Minecraft version.
- Modpack uses MC 1.20.5+ → install **Java 21**.
- Modpack uses MC 1.17 to 1.20.4 → install **Java 17**.
- Modpack uses MC pre-1.17 → install **Java 8**.

The app prints a `⚠️ WARNING` if it detects a mismatch before the server starts.

### `Failed to start the server: java.net.BindException: Address already in use`
Something else is using port 25565. Either another Minecraft server is running, or a previous run didn't shut down cleanly.
- Close the other server.
- On Windows, find what's holding the port: open PowerShell as admin and run `Get-NetTCPConnection -LocalPort 25565`. Kill that process (`Stop-Process -Id <pid>`).

### `Couldn't load X mod` or `Mod requires Y but found Z`
A mod failed to load. This is the modpack's problem, not the app's — usually a mod is corrupted or a dependency is missing.
- In the app, delete the pack from `packs/<slug>/` and reinstall (Search tab → Install).
- If it still fails, the pack itself may be broken. Try a different pack to confirm the app works.

### Server starts but immediately exits with code 1
Look at the lines just above the exit. The error is almost always there. If you can't tell, paste the last 20 lines into a text file and we can look at it together.

---

## "Friends can't connect to my server"

Steps to debug, in order:

1. **Is the server actually running?** The Server pill at the top right should say `ready` (green). If it says `starting…`, wait. If `not running`, click Claim host.
2. **Are you on the tailnet?** The top-right of the app should show `You: yourname · 100.x.x.x`. If it says "Tailscale not detected," run `tailscale up` and re-open the app.
3. **Are your friends on the same tailnet?** They should appear in the **Friends** panel with a green dot. If not, check:
   - Are they signed into the same Tailscale account/tailnet as you?
   - Did they accept the device invite if you sent one?
   - On their machine, `tailscale status` should list your device too.
4. **Are they using the right address?** The banner shows the address in the format `100.x.x.x:25565`. They paste this into Minecraft → Multiplayer → Direct Connect. Use the **Copy** button to avoid typos.
5. **Firewall.** First-time Minecraft will trigger a Windows Defender prompt — **click Allow**. If you accidentally clicked Block, undo it: Settings → Privacy & Security → Windows Security → Firewall → Allow an app → find `java.exe` and check both Private and Public.

---

## "Handoff failed"

The app shows the reason as a toast. Common ones:

| Toast says                                       | What it means                                                 |
| ------------------------------------------------ | ------------------------------------------------------------- |
| `peer refused or unreachable`                    | The other person's app isn't running, or they're not on the tailnet. Ask them to open the app. |
| `pack "X" not installed on receiver`             | The receiver doesn't have the pack. They need to install it first (Search tab). |
| `I am already hosting`                           | They're already running their own server. They have to Stop first. |
| `world transfer failed`                          | TCP connection dropped mid-transfer. Try again — usually transient. |
| `timeout`                                        | Their app received the request but didn't respond in 5s. Their app may be frozen; ask them to restart. |

After a successful handoff, the previous host's Minecraft client will disconnect. Each friend has to copy the new host's address from their banner and reconnect via Direct Connect. (Future v: auto-update the Minecraft server list so this is one click.)

---

## "Install failed"

Toasts give the reason. Common ones:

- **`Pack X has no published versions`** — the pack hasn't been released yet on Modrinth. Pick another.
- **`Forge/NeoForge support not implemented yet`** — pick a Fabric pack. The Modrinth search filter unfortunately includes Forge packs too. Look at the pack page on modrinth.com to confirm it's Fabric.
- **`Hash mismatch`** — the downloaded file's SHA-1 didn't match what the manifest said. Re-try; usually a flaky CDN.
- **`All mirrors failed for X`** — a mod's hosting is down. Try the install again later, or pick a different pack.

If the install gets partway through and crashes, the pack folder is left in a broken state. Delete `packs/<slug>/` manually and re-install.

---

## Where things live

```
packs/<pack-slug>/
├── pack-meta.json        ← what the app uses to know how to launch this pack
├── server.jar            ← Fabric server launcher
├── eula.txt              ← Auto-accepted EULA
├── server.properties     ← Server config (edit if you want non-default settings)
├── mods/                 ← All the mods the modpack ships with
├── config/               ← Per-mod config files
├── world/                ← Your save (gets sent during handoffs)
└── logs/                 ← Minecraft server logs (in addition to the live view in the app)
```

If anything goes wrong, the most useful diagnostic file is `packs/<slug>/logs/latest.log`.

---

## Resetting everything

If the app gets into a weird state:

1. **Restart the app.** Close it, re-open. State like "who's hosting" is rebuilt from polling the tailnet.
2. **Delete a pack and reinstall.** Quit the app, delete `packs/<bad-slug>/`, restart.
3. **Nuclear option:** quit, delete the whole `packs/` folder, restart. You lose all installed packs but no app data.

The app stores nothing else outside the project folder.

---

## Still stuck?

- Check the latest server log: `packs/<slug>/logs/latest.log` — that's Minecraft's own log, more detail than the live view.
- Check the app's terminal output if you ran `npm start` from a terminal — Electron errors print there.
- The Modrinth API status: https://status.modrinth.com/ — if it's red, downloads will fail.
- Tailscale status: https://status.tailscale.com/
