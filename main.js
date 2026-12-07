// Electron main process — owns the window, IPC handlers, and orchestrates
// the modules in src/ to make the host-swap flow actually work.

const { app, BrowserWindow, ipcMain, dialog, shell } = require('electron');
const path = require('path');
const fs = require('fs');
const os = require('os');
const { execFile, spawn } = require('child_process');
const { promisify } = require('util');
const execFileP = promisify(execFile);

// The installed .exe lives in a read-only folder, so keep packs, worlds and
// downloaded Java in the user's AppData (%APPDATA%\MCserver). Running from a
// git clone (npm start) keeps the old behaviour: everything next to the code.
if (app.isPackaged) {
  const data = app.getPath('userData');
  process.env.MCSERVER_DATA_DIR  = process.env.MCSERVER_DATA_DIR  || data;
  process.env.MCSERVER_PACKS_DIR = process.env.MCSERVER_PACKS_DIR || path.join(data, 'packs');
}

const RELEASES_API = 'https://api.github.com/repos/everydaymighty/MCS/releases/latest';

const modrinth   = require('./src/modrinth');
const server     = require('./src/server');
const network    = require('./src/network');
const handoff    = require('./src/handoff');
const worldsync  = require('./src/worldsync');
const deps       = require('./src/deps');

let mainWindow = null;
let myTailnetIp = null;
let myTailnetName = null;

// ---------------------------------------------------------------------------
// Window setup
// ---------------------------------------------------------------------------
function createWindow() {
  mainWindow = new BrowserWindow({
    width: 1180,
    height: 800,
    minWidth: 960,
    minHeight: 640,
    title: 'MCserver',
    backgroundColor: '#0f1115',
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      nodeIntegration: false,
    },
  });
  // Links (e.g. "Get Tailscale") open in the real browser, not a new app window.
  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    if (/^https:\/\//.test(url)) shell.openExternal(url);
    return { action: 'deny' };
  });
  mainWindow.loadFile(path.join(__dirname, 'renderer', 'index.html'));
}

app.whenReady().then(async () => {
  await bootServices();
  registerIpcHandlers();
  createWindow();
  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) createWindow();
  });
});

app.on('window-all-closed', () => {
  if (process.platform !== 'darwin') app.quit();
});

// ---------------------------------------------------------------------------
// Boot — services that should run for the app's lifetime
// ---------------------------------------------------------------------------
async function bootServices() {
  // Cache our own tailnet identity for later use in messages.
  try {
    const s = await network.getStatus();
    myTailnetIp = s.ip;
    myTailnetName = s.hostname;
  } catch {}

  // Handoff coordinator: listen for peer messages, poll for who is hosting.
  handoff.setPeerProvider(() => network.listPeers());
  handoff.setSelfIp(myTailnetIp);
  await handoff.start().catch((e) => console.error('handoff failed to start:', e.message));

  // World sync receiver: always listening for incoming worlds.
  await worldsync.startReceiver().catch((e) => console.error('worldsync failed to start:', e.message));

  // Bridge events to the renderer.
  handoff.on('host-change', (h) => sendUi('host:change', h));
  handoff.on('incoming-handoff', (msg, ack) => onIncomingHandoff(msg, ack));

  worldsync.onEvent('progress', (p) => sendUi('world:progress', p));
  worldsync.onEvent('received', (info) => onWorldReceived(info));

  server.onLogLine((line) => sendUi('server:log', line));

  // If the MC server dies unexpectedly while we are host, we are no longer
  // hosting — clear handoff state so peers don't try to connect to a dead box.
  server.onExit((code, info) => {
    if (!info.intentional && handoff.localHost) {
      handoff.releaseLocal();
      sendUi('host:error', { message: `Server process died (code ${code}). You are no longer hosting.` });
    }
  });
}

function sendUi(channel, payload) {
  if (mainWindow && !mainWindow.isDestroyed()) {
    mainWindow.webContents.send(channel, payload);
  }
}

// ---------------------------------------------------------------------------
// Orchestrators — these glue the modules together to do the real flows
// ---------------------------------------------------------------------------

/**
 * Someone is asking us to take host.
 * Auto-accept if: not currently hosting AND we have the pack installed.
 */
function onIncomingHandoff(msg, ack) {
  const installed = modrinth.listInstalled();
  const havePack = installed.some(p => p.slug === msg.packSlug && p.ready);

  if (handoff.localHost || server.getStatus().running) {
    return ack(false, { reason: 'I am already hosting' });
  }
  if (!havePack) {
    return ack(false, { reason: `pack "${msg.packSlug}" not installed on receiver` });
  }
  sendUi('host:incoming-request', { from: msg.fromName, fromIp: msg.fromIp, packSlug: msg.packSlug });
  // Allow exactly one world upload, from the address that actually sent this
  // request, for this pack. Unrequested uploads are refused by worldsync.
  worldsync.expectWorld(msg.remoteIp, msg.packSlug);
  // Server will be started after the world arrives.
  ack(true, { worldSyncPort: worldsync.WORLD_SYNC_PORT });
}

/** When the world has arrived, start our server and become host. */
async function onWorldReceived({ slug }) {
  if (server.getStatus().running) {
    sendUi('host:error', { message: 'A world arrived while a server was already running; not starting a second one.' });
    return;
  }
  // Claim host state BEFORE the async server start. The old host sends
  // HANDOFF_DONE right after the transfer ack, which can arrive before
  // server.start() resolves; if localHost weren't already set, that handler
  // would mistakenly mark us as our own remote host.
  handoff.localHost = { packSlug: slug, mcPort: 25565, since: Date.now() };
  handoff.remoteHost = null;
  try {
    await server.start(slug);
    handoff.emit('host-change', handoff.currentHost());
    sendUi('host:became-host', { slug });
  } catch (err) {
    // Roll back the optimistic claim so we don't advertise a dead server.
    handoff.releaseLocal();
    sendUi('host:error', { message: 'Failed to start server after world receive: ' + err.message });
  }
}

/**
 * Claim host: install (already done by user) + start server + announce.
 */
async function claimHost(packSlug) {
  if (!packSlug) return { ok: false, reason: 'no pack selected' };
  const installed = modrinth.listInstalled();
  if (!installed.some(p => p.slug === packSlug && p.ready)) {
    return { ok: false, reason: 'pack not installed' };
  }
  const claim = await handoff.claimHost(packSlug, 25565);
  if (!claim.ok) return claim;
  try {
    await server.start(packSlug);
    return { ok: true };
  } catch (err) {
    // Roll back claim.
    handoff.releaseLocal();
    return { ok: false, reason: 'server failed to start: ' + err.message };
  }
}

/** Release host: request handoff, stop server, send world, finalize. */
async function releaseHostTo(peerIp, peerName) {
  if (!handoff.localHost) return { ok: false, reason: 'you are not hosting' };
  const packSlug = handoff.localHost.packSlug;

  sendUi('host:phase', { phase: 'request', target: peerName || peerIp });
  const ack = await handoff.requestHandoff(peerIp, peerName, packSlug, myTailnetName || 'me', myTailnetIp || '');
  if (!ack || !ack.accepted) {
    return { ok: false, reason: ack?.reason || 'peer refused or unreachable' };
  }

  sendUi('host:phase', { phase: 'stopping' });
  await server.stop();

  sendUi('host:phase', { phase: 'sending', target: peerName || peerIp });
  try {
    await worldsync.sendTo(peerIp, packSlug);
  } catch (err) {
    // Our world is still intact (the receiver only swaps worlds after a full
    // transfer), so go back to hosting rather than advertising a stopped server.
    const reason = 'world transfer failed: ' + err.message;
    try {
      await server.start(packSlug);
      return { ok: false, reason: reason + ' — you are still hosting; your server was restarted.' };
    } catch (restartErr) {
      handoff.releaseLocal();
      return { ok: false, reason: reason + ' — and your server could not restart (' + restartErr.message + '). Nobody is hosting now.' };
    }
  }

  sendUi('host:phase', { phase: 'finalizing' });
  await handoff.sendHandoffDone(peerIp, peerIp, packSlug);
  handoff.markRemoteHost(peerIp, peerName || peerIp, packSlug);
  return { ok: true };
}

/**
 * Self-update: pull the latest code from the git repo this app was cloned from,
 * and install new dependencies if package.json changed. Returns a result the
 * UI can show. Does NOT restart — the renderer offers that as a separate step.
 */
async function checkForUpdate() {
  if (app.isPackaged) return checkForReleaseUpdate();
  const cwd = __dirname;
  const git = (args) => execFileP('git', args, { cwd });

  // Must be a git clone for this to work.
  try {
    await git(['rev-parse', '--is-inside-work-tree']);
  } catch {
    return { ok: false, reason: 'This copy isn\'t a git clone, so it can\'t self-update. Download the latest from GitHub instead.' };
  }

  // Record the current commit, then pull fast-forward only (no surprise merges).
  let before = '';
  try { before = (await git(['rev-parse', 'HEAD'])).stdout.trim(); } catch {}

  try {
    await git(['pull', '--ff-only']);
  } catch (err) {
    const msg = (err.stderr || err.message || '').trim();
    // Most common cause: the user edited tracked files locally.
    return { ok: false, reason: 'Update failed:\n' + msg + '\n\nIf you changed any files, undo them (or re-download) and try again.' };
  }

  const after = (await git(['rev-parse', 'HEAD'])).stdout.trim();
  if (before && before === after) {
    return { ok: true, updated: false, message: 'You\'re already on the latest version.' };
  }

  // If dependencies changed, install them so the new code can run.
  let ranInstall = false;
  try {
    const { stdout } = await git(['diff', '--name-only', `${before}`, `${after}`]);
    if (/(^|\n)(package\.json|package-lock\.json)\b/.test(stdout)) {
      sendUi('app:update-progress', { stage: 'deps', message: 'Installing updated dependencies…' });
      await execFileP(process.platform === 'win32' ? 'npm.cmd' : 'npm', ['install'], { cwd });
      ranInstall = true;
    }
  } catch {
    // Non-fatal: code still updated; deps may already be fine.
  }

  return { ok: true, updated: true, ranInstall, message: 'Updated to the latest version. Restart to apply.' };
}

/** Is version a (e.g. "0.6.0") newer than b ("0.5.0")? */
function isNewer(a, b) {
  const pa = String(a).replace(/^v/, '').split('.').map(n => parseInt(n, 10) || 0);
  const pb = String(b).replace(/^v/, '').split('.').map(n => parseInt(n, 10) || 0);
  for (let i = 0; i < 3; i++) if ((pa[i] || 0) !== (pb[i] || 0)) return (pa[i] || 0) > (pb[i] || 0);
  return false;
}

/**
 * Installed-app updates: look at the latest GitHub Release, and if it's newer,
 * download its Setup .exe and run it (it upgrades in place, keeping packs and
 * worlds in AppData), then quit so the installer can replace the app.
 */
async function checkForReleaseUpdate() {
  const fetch = require('node-fetch');
  let release;
  try {
    const res = await fetch(RELEASES_API, { headers: { 'User-Agent': 'MCserver', Accept: 'application/vnd.github+json' } });
    if (res.status === 404) return { ok: true, updated: false, message: 'No releases published yet.' };
    if (!res.ok) throw new Error(`GitHub answered ${res.status}`);
    release = await res.json();
  } catch (err) {
    return { ok: false, reason: 'Could not check for updates: ' + err.message };
  }
  const latest = release.tag_name || '';
  if (!isNewer(latest, app.getVersion())) {
    return { ok: true, updated: false, message: `You're on the latest version (${app.getVersion()}).` };
  }
  if (handoff.localHost || server.getStatus().running) {
    return { ok: false, reason: `Version ${latest} is available. Stop hosting first, then update.` };
  }
  const asset = (release.assets || []).find(a => /setup.*\.exe$/i.test(a.name));
  if (!asset) return { ok: false, reason: `Version ${latest} is out but has no installer yet. Try again in a few minutes.` };

  const dest = path.join(os.tmpdir(), asset.name);
  sendUi('app:update-progress', { stage: 'download', message: `Downloading ${latest}…` });
  try {
    await deps.downloadTo(asset.browser_download_url, dest,
      (pct) => sendUi('app:update-progress', { stage: 'download', message: `Downloading ${latest}… ${pct}%` }));
  } catch (err) {
    return { ok: false, reason: 'Download failed: ' + err.message };
  }
  spawn(dest, [], { detached: true, stdio: 'ignore' }).unref();
  setTimeout(() => app.quit(), 500);
  return { ok: true, updated: true, message: `Installing ${latest}. MCserver will reopen when it's done.` };
}

// ---------------------------------------------------------------------------
// IPC handlers
// ---------------------------------------------------------------------------
function registerIpcHandlers() {
  ipcMain.handle('network:status', () => network.getStatus());
  ipcMain.handle('network:peers',  () => network.listPeers());
  ipcMain.handle('network:installTailscale', async () => {
    const res = await deps.installTailscale();
    if (!res.ok && res.openUrl) shell.openExternal(res.openUrl);
    return res;
  });

  ipcMain.handle('modrinth:search',    (_e, q)    => modrinth.search(q));
  ipcMain.handle('modrinth:install',   (_e, id)   => modrinth.installPack(id, (p) => sendUi('modrinth:progress', { id, ...p })));
  ipcMain.handle('modrinth:installed', () => modrinth.listInstalled());
  ipcMain.handle('modrinth:installFile', async () => {
    // Let the user pick a .mrpack they exported (e.g. from the Modrinth App).
    const res = await dialog.showOpenDialog(mainWindow, {
      title: 'Select a .mrpack file',
      properties: ['openFile'],
      filters: [{ name: 'Modrinth pack', extensions: ['mrpack'] }],
    });
    if (res.canceled || !res.filePaths.length) return { ok: false, canceled: true };
    try {
      const out = await modrinth.installFromFile(res.filePaths[0], (p) => sendUi('modrinth:progress', p));
      return { ok: true, ...out };
    } catch (err) {
      return { ok: false, reason: err.message };
    }
  });

  ipcMain.handle('modrinth:importServerPack', async () => {
    // CurseForge server packs (All the Mods 10 etc.) — the "Server Pack" zip.
    const res = await dialog.showOpenDialog(mainWindow, {
      title: 'Select a server pack .zip (e.g. All the Mods 10 server files)',
      properties: ['openFile'],
      filters: [{ name: 'Server pack', extensions: ['zip'] }],
    });
    if (res.canceled || !res.filePaths.length) return { ok: false, canceled: true };
    try {
      const out = await modrinth.importServerPack(res.filePaths[0], (p) => sendUi('modrinth:progress', p));
      return { ok: true, ...out };
    } catch (err) {
      return { ok: false, reason: err.message };
    }
  });

  ipcMain.handle('server:start',   (_e, slug) => server.start(slug));
  ipcMain.handle('server:stop',    () => server.stop());
  ipcMain.handle('server:status',  () => server.getStatus());
  ipcMain.handle('server:command', (_e, line) => server.sendCommand(line));

  ipcMain.handle('host:claim',    (_e, slug)            => claimHost(slug));
  ipcMain.handle('host:release',  (_e, ip, name)        => releaseHostTo(ip, name));
  ipcMain.handle('host:abdicate', async () => {
    // Stop the server AND mark ourselves as not-host (no handoff target).
    await server.stop();
    handoff.releaseLocal();
    return { ok: true };
  });
  ipcMain.handle('host:current',  () => handoff.currentHost());
  ipcMain.handle('host:me',       () => ({ ip: myTailnetIp, name: myTailnetName }));

  ipcMain.handle('app:update',  () => checkForUpdate());
  ipcMain.handle('app:restart', () => { app.relaunch(); app.exit(0); });
  ipcMain.handle('app:version', () => app.getVersion());
}
