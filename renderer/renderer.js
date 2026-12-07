// Renderer (UI) — talks to the main process only through window.api.

const $ = (id) => document.getElementById(id);
const qs = (sel, el = document) => el.querySelector(sel);
const qsa = (sel, el = document) => Array.from(el.querySelectorAll(sel));

const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) =>
  ({ '&':'&amp;', '<':'&lt;', '>':'&gt;', '"':'&quot;', "'":'&#39;' }[c]));

// ---------- Cached UI state ----------
let me           = { ip: null, name: null };
let peers        = [];
let currentHost  = null;
let installedPacks = [];
let serverStatus = { running: false, ready: false, packSlug: null };

// =============================================================================
// Boot
// =============================================================================
(async function init() {
  me = await window.api.host.me();
  await refreshAll();
  setInterval(refreshNetwork, 5000);
  setInterval(refreshServerStatus, 2000);
  setInterval(refreshHost, 5000); // belt-and-suspenders in case a push event is missed

  wireEvents();
  wireTabs();
  wireTutorial();
})();

// =============================================================================
// Tutorial + per-step hints (for friends new to this)
// =============================================================================
const STEP_HINTS = {
  tailscale: 'Install <b>Tailscale</b> and sign in — it puts you and your friends on one private network. '
    + 'To play together, everyone must be on the <b>same</b> tailnet: the host invites friends from the '
    + 'Tailscale website (Settings → Users → Invite, or share a link). When connected, your name and IP appear top-right.',
  install: 'Open the <b>Search Modrinth</b> tab below to find a pack, use <b>Import server pack</b> for CurseForge packs like All the Mods 10, or use <b>Install from .mrpack file</b> '
    + 'for a custom one. Click <b>Install</b> and wait for it to finish. Every player needs the <b>same</b> pack.',
  claim: 'Click <b>Claim host</b> to start the server on your PC. Watch the Server log on the right until it '
    + 'shows <b>Done</b> — that means players can join.',
  connect: 'Copy the <b>Connect</b> address at the top and send it to your friends. In Minecraft they choose '
    + '<b>Multiplayer → Direct Connect</b> and paste it in. (Everyone needs the same pack installed.)',
  handoff: 'When you want to stop hosting, click <b>Hand off →</b> next to a friend in the Friends list. Your '
    + 'world saves and transfers to them, and they become the host. They need the app open and the same pack installed.',
};

function wireTutorial() {
  const modal = $('tutorial');
  const openModal  = () => { modal.hidden = false; };
  const closeModal = () => { modal.hidden = true; };

  // Show automatically on first launch (unless the user opted out).
  let seen = false;
  try { seen = localStorage.getItem('mcserver_tut_seen') === '1'; } catch {}
  if (!seen) openModal();

  $('btn-help').addEventListener('click', openModal);
  $('tut-x').addEventListener('click', closeModal);
  $('tut-close').addEventListener('click', () => {
    if ($('tut-dontshow').checked) {
      try { localStorage.setItem('mcserver_tut_seen', '1'); } catch {}
    }
    closeModal();
  });
  // Click the dim backdrop to close.
  modal.addEventListener('click', (e) => { if (e.target === modal) closeModal(); });

  // Per-step hints: click a step to see what to do there.
  const hint = $('step-hint');
  const hintBody = $('step-hint-body');
  qsa('.stepper .step').forEach((el) => {
    el.addEventListener('click', () => {
      const key = el.dataset.step;
      hintBody.innerHTML = STEP_HINTS[key] || '';
      hint.hidden = false;
    });
  });
  $('step-hint-x').addEventListener('click', () => { hint.hidden = true; });
}

// =============================================================================
// In-app updater — pulls the latest code from GitHub for non-technical friends
// =============================================================================
(function wireUpdater() {
  const btn = $('btn-update');
  if (!btn) return;

  window.api.app.onUpdateProgress((p) => {
    if (p?.message) btn.textContent = p.message;
  });

  btn.addEventListener('click', async () => {
    // If a previous update already finished, this button restarts the app.
    if (btn.dataset.mode === 'restart') {
      await window.api.app.restart();
      return;
    }

    const original = btn.textContent;
    btn.disabled = true;
    btn.textContent = 'Checking…';
    try {
      const res = await window.api.app.update();
      if (!res.ok) {
        toast('bad', 'Update failed', res.reason || 'unknown');
        btn.textContent = original;
      } else if (!res.updated) {
        toast('good', 'Up to date', res.message);
        btn.textContent = original;
      } else {
        toast('good', 'Updated', res.message);
        // Flip the button into a one-click restart.
        btn.dataset.mode = 'restart';
        btn.textContent = '↻ Restart to apply';
        btn.classList.remove('ghost');
      }
    } catch (err) {
      toast('bad', 'Update failed', err.message || String(err));
      btn.textContent = original;
    } finally {
      btn.disabled = false;
    }
  });
})();

async function refreshAll() {
  await Promise.all([refreshNetwork(), refreshHost(), refreshInstalled(), refreshServerStatus()]);
  renderBanner();
}

// =============================================================================
// Event wiring (main -> renderer pushes)
// =============================================================================
function wireEvents() {
  window.api.host.onChange(async (h) => {
    currentHost = h;
    renderBanner();
    await refreshServerStatus();
  });
  window.api.host.onPhase((p) => {
    const labels = {
      request:    'Asking peer to take host...',
      stopping:   'Saving + stopping your server...',
      sending:    `Sending world to ${p.target}...`,
      finalizing: 'Finalizing handoff...',
    };
    toast('info', 'Handoff', labels[p.phase] || p.phase);
  });
  window.api.host.onIncoming((r) => {
    toast('info', 'Incoming handoff', `${r.from} is sending you the host for ${r.packSlug}`);
  });
  window.api.host.onBecame((x) => {
    toast('good', 'You are now host', `Pack: ${x.slug}`);
    renderBanner();
  });
  window.api.host.onError((e) => toast('bad', 'Host error', e.message));

  window.api.modrinth.onProgress(renderInstallProgress);

  window.api.world.onProgress((p) => {
    const labels = {
      'zip':         'Compressing world...',
      'connect':     `Connecting to ${p.detail || 'peer'}...`,
      'send':        `Sending world — ${p.detail || ''}`,
      'recv-start':  'Receiving world...',
      'recv':        `Receiving — ${p.detail || ''}`,
      'recv-done':   'World received',
      'error':       'World sync error: ' + (p.detail || ''),
    };
    const label = labels[p.stage] || p.stage;
    // World sync re-uses the same progress strip; make sure it's visible.
    if (p.stage === 'recv-done' || p.stage === 'error') {
      setInstallProgressText(label, p.pct ?? 100);
      hideInstallProgress();
    } else {
      showInstallProgress();
      setInstallProgressText(label, p.pct);
    }
  });

  window.api.server.onLog(appendLog);
}

// =============================================================================
// Tabs
// =============================================================================
function wireTabs() {
  qsa('.tab-btn').forEach((b) => {
    b.addEventListener('click', () => {
      qsa('.tab-btn').forEach(x => x.classList.remove('active'));
      qsa('.tab-panel').forEach(x => x.classList.remove('active'));
      b.classList.add('active');
      $('tab-' + b.dataset.tab).classList.add('active');
    });
  });
}

// =============================================================================
// Title bar — my identity
// =============================================================================
function renderMe() {
  if (!me.ip) { $('me-info').textContent = 'Tailscale not detected — install + log in'; return; }
  $('me-info').innerHTML = `You: <b>${esc(me.name || '?')}</b> · <code>${esc(me.ip)}</code>`;
}

// =============================================================================
// Network + peers
// =============================================================================
async function refreshNetwork() {
  me = await window.api.host.me();
  renderMe();
  peers = await window.api.network.peers();
  renderPeers();
}

function renderPeers() {
  const el = $('peer-list');
  if (!peers.length) {
    el.innerHTML = '<div class="empty">no peers found on your tailnet</div>';
    return;
  }
  el.innerHTML = peers.map(p => {
    const isHost = currentHost && !currentHost.isLocal && currentHost.ip === p.ip;
    const canHandoff = currentHost?.isLocal && p.online;
    return `
      <div class="row-item ${isHost ? 'is-host' : ''}">
        <span class="dot ${p.online ? 'on' : ''}"></span>
        <div class="grow">
          <div class="name">${esc(p.name)} ${isHost ? '<span class="pill good">hosting</span>' : ''}</div>
          <div class="meta">${esc(p.ip || 'no ip')}</div>
        </div>
        ${canHandoff ? `<div class="actions">
          <button class="small ghost" data-handoff="${esc(p.ip)}" data-name="${esc(p.name)}">Hand off →</button>
        </div>` : ''}
      </div>
    `;
  }).join('');

  qsa('[data-handoff]', el).forEach(b => {
    b.addEventListener('click', async () => {
      b.disabled = true;
      b.textContent = 'sending...';
      const res = await window.api.host.release(b.dataset.handoff, b.dataset.name);
      if (!res.ok) toast('bad', 'Handoff failed', res.reason || 'unknown');
      else toast('good', 'Handoff done', `${b.dataset.name} is now hosting`);
      await refreshAll();
    });
  });
}

// =============================================================================
// Guided stepper — figure out which step the user is on and highlight it
// =============================================================================
function renderStepper() {
  // Order of the steps as they appear in index.html.
  const order = ['tailscale', 'install', 'claim', 'connect', 'handoff'];

  const hasTailscale = !!me.ip;
  const hasPack      = installedPacks.some(p => p.ready);
  const iAmHost      = !!currentHost?.isLocal;
  const peerHosts    = !!currentHost && !currentHost.isLocal;

  // Decide the single "active" step (the next thing to do).
  let active;
  if (!hasTailscale)      active = 'tailscale';
  else if (!hasPack)      active = 'install';
  else if (iAmHost)       active = 'handoff';   // hosting — next skill is handing off
  else if (peerHosts)     active = 'connect';   // someone hosts — go join
  else                    active = 'claim';     // ready, nobody hosting yet

  const activeIdx = order.indexOf(active);

  qsa('.stepper .step').forEach((el) => {
    const idx = order.indexOf(el.dataset.step);
    el.classList.toggle('active', idx === activeIdx);
    el.classList.toggle('done',   idx < activeIdx);
  });
}

// =============================================================================
// Host state + banner
// =============================================================================
async function refreshHost() {
  currentHost = await window.api.host.current();
  renderBanner();
}

function renderBanner() {
  renderStepper();
  const banner = $('banner');
  const icon   = $('banner-icon');
  const title  = $('banner-title');
  const sub    = $('banner-sub');
  const connect = $('banner-connect');
  const addr   = $('banner-addr');
  const actions = $('banner-actions');

  banner.classList.remove('is-hosting', 'is-peer-host', 'is-idle');

  // Step 1 first: without Tailscale, nothing else can work. Guide the user there.
  if (!me.ip) {
    banner.classList.add('is-idle');
    icon.textContent = '①';
    title.textContent = 'Start by connecting Tailscale';
    sub.innerHTML = 'Tailscale puts you and your friends on one private network so the server '
      + 'address never changes. Install it, sign in, then this will update automatically.';
    connect.style.display = 'none';
    actions.innerHTML = '<button id="btn-get-tailscale">Install Tailscale</button>';
    $('btn-get-tailscale').addEventListener('click', async (e) => {
      const b = e.currentTarget;
      b.disabled = true; b.textContent = 'Downloading…';
      const res = await window.api.network.installTailscale();
      if (res.ok) toast('good', 'Tailscale installer opened', 'Finish the installer, then sign in. This screen updates by itself.');
      else toast('bad', 'Opened the Tailscale download page', res.reason || 'Install it from there, then sign in.');
      b.disabled = false; b.textContent = 'Install Tailscale';
    });
    return;
  }

  if (!currentHost) {
    banner.classList.add('is-idle');
    icon.textContent = '·';
    title.textContent = 'Nobody is hosting yet';
    sub.textContent = 'Install a pack below, then claim host to start a session.';
    connect.style.display = 'none';

    // Claim button — only enabled if there's an installed pack.
    const readyPack = installedPacks.find(p => p.ready);
    actions.innerHTML = readyPack
      ? `<button id="btn-claim">Claim host with ${esc(readyPack.meta.title || readyPack.slug)}</button>`
      : '<button class="ghost" disabled>Install a pack first</button>';
    const cb = $('btn-claim');
    if (cb) cb.addEventListener('click', () => doClaim(readyPack.slug));
    return;
  }

  if (currentHost.isLocal) {
    banner.classList.add('is-hosting');
    icon.textContent = '●';
    title.innerHTML = `You are hosting <b>${esc(currentHost.packSlug)}</b>`;
    sub.textContent = serverStatus.ready
      ? 'Server is ready. Share the address below with your friends.'
      : 'Server is starting up — share the address below in a moment.';
    connect.style.display = 'inline-flex';
    addr.textContent = `${me.ip || 'localhost'}:25565`;
    actions.innerHTML = `<button class="danger" id="btn-stop-host">Stop hosting</button>`;
    $('btn-stop-host').addEventListener('click', doStopHost);
    return;
  }

  // Peer is hosting.
  banner.classList.add('is-peer-host');
  icon.textContent = '○';
  title.innerHTML = `<b>${esc(currentHost.name)}</b> is hosting <b>${esc(currentHost.packSlug)}</b>`;
  sub.textContent = 'Connect in Minecraft → Multiplayer → Direct Connect.';
  connect.style.display = 'inline-flex';
  addr.textContent = `${currentHost.ip}:25565`;
  actions.innerHTML = '';
}

$('btn-copy-addr').addEventListener('click', async () => {
  const v = $('banner-addr').textContent;
  try { await navigator.clipboard.writeText(v); toast('good', 'Copied', v); }
  catch { toast('bad', 'Copy failed', 'browser blocked clipboard'); }
});

async function doClaim(slug) {
  const res = await window.api.host.claim(slug);
  if (!res.ok) toast('bad', 'Cannot claim', res.reason || 'unknown');
  else toast('good', 'You are now host', slug);
  await refreshAll();
}

async function doStopHost() {
  await window.api.host.abdicate();
  toast('info', 'Server stopped', 'You are no longer hosting');
  await refreshAll();
}

// =============================================================================
// Installed packs
// =============================================================================
async function refreshInstalled() {
  installedPacks = await window.api.modrinth.installed();
  renderInstalled();
}

function renderInstalled() {
  const el = $('installed-list');
  if (!installedPacks.length) {
    el.innerHTML = '<div class="empty">none yet — install a pack from the Search tab</div>';
    return;
  }
  el.innerHTML = installedPacks.map(p => {
    const title = p.meta?.title || p.slug;
    const isRunning = serverStatus.running && serverStatus.packSlug === p.slug;
    const meta = p.meta
      ? `<span class="pill">${esc(p.meta.loader)} ${esc(p.meta.mcVersion)}</span>`
      : '<span class="pill warn">install incomplete</span>';
    return `
      <div class="row-item">
        <div class="grow">
          <div class="name">${esc(title)} ${isRunning ? '<span class="pill good">running</span>' : ''}</div>
          <div class="meta">${meta}</div>
        </div>
        <div class="actions">
          ${isRunning
            ? `<button class="small danger" data-stop>Stop</button>`
            : `<button class="small" data-claim="${esc(p.slug)}" ${p.ready ? '' : 'disabled'}>Claim host</button>`}
        </div>
      </div>
    `;
  }).join('');

  qsa('[data-claim]', el).forEach(b => b.addEventListener('click', () => doClaim(b.dataset.claim)));
  qsa('[data-stop]', el).forEach(b => b.addEventListener('click', doStopHost));
}

// =============================================================================
// Search + install
// =============================================================================
$('btn-search').addEventListener('click', runSearch);
$('pack-search').addEventListener('keydown', (e) => { if (e.key === 'Enter') runSearch(); });

async function runSearch() {
  const q = $('pack-search').value.trim();
  if (!q) return;
  const results = $('pack-results');
  results.innerHTML = '<div class="empty">searching...</div>';
  const hits = await window.api.modrinth.search(q);
  if (!hits.length) { results.innerHTML = '<div class="empty">no results</div>'; return; }
  results.innerHTML = hits.map(h => `
    <div class="row-item">
      <div class="grow">
        <div class="name">${esc(h.title)}</div>
        <div class="meta">${esc(h.description || '')} <span class="pill">${h.downloads.toLocaleString()} dl</span></div>
      </div>
      <div class="actions">
        <button class="small" data-install="${esc(h.id)}" data-title="${esc(h.title)}">Install</button>
      </div>
    </div>
  `).join('');
  qsa('[data-install]', results).forEach(b => {
    b.addEventListener('click', () => doInstall(b.dataset.install, b.dataset.title, b));
  });
}

$('btn-install-file').addEventListener('click', () => doInstallFromFile('btn-install-file', window.api.modrinth.installFile));
$('btn-import-server-pack').addEventListener('click', () => doInstallFromFile('btn-import-server-pack', window.api.modrinth.importServerPack));
async function doInstallFromFile(buttonId, pick) {
  const btn = $(buttonId);
  btn.disabled = true;
  const original = btn.textContent;
  btn.textContent = 'Choose a file…';
  showInstallProgress();
  try {
    const res = await pick();
    if (res.canceled) return;                 // user closed the picker
    if (!res.ok) { toast('bad', 'Install failed', res.reason || 'unknown'); return; }
    toast('good', 'Installed', `${res.title} (${res.loader} ${res.mcVersion})`);
    await refreshInstalled();
    renderBanner();
  } catch (err) {
    toast('bad', 'Install failed', err.message || String(err));
  } finally {
    hideInstallProgress();
    btn.disabled = false;
    btn.textContent = original;
  }
}

async function doInstall(id, title, button) {
  button.disabled = true;
  button.textContent = 'installing...';
  showInstallProgress();
  try {
    const out = await window.api.modrinth.install(id);
    toast('good', 'Installed', `${out.title} (${out.loader} ${out.mcVersion})`);
    await refreshInstalled();
    renderBanner();
  } catch (err) {
    toast('bad', 'Install failed', err.message || String(err));
  } finally {
    hideInstallProgress();
    button.disabled = false;
    button.textContent = 'Install';
  }
}

function showInstallProgress() { $('install-progress').classList.add('show'); setInstallProgressText('Starting...', 0); }
function hideInstallProgress() { setTimeout(() => $('install-progress').classList.remove('show'), 1500); }

function renderInstallProgress(p) {
  const stageNames = {
    metadata: 'Fetching pack details',
    download: 'Downloading modpack',
    extract:  'Unpacking',
    overrides:'Copying config files',
    mods:     'Downloading mods',
    loader:   'Setting up the mod loader',
    done:     'Installed ✓',
  };
  // The loader stage carries useful detail (e.g. "running NeoForge installer").
  let label = stageNames[p.stage] || p.stage;
  if (p.stage === 'loader' && p.detail) label = p.detail.charAt(0).toUpperCase() + p.detail.slice(1);
  if (p.stage === 'mods' && p.detail)   label = `Downloading mods — ${p.detail.split('/').pop()}`;
  setInstallProgressText(label, p.pct);
}

function setInstallProgressText(label, pct) {
  qs('.progress-text', $('install-progress')).textContent = label + (pct != null ? ` (${pct}%)` : '');
  qs('.fill', $('install-progress')).style.width = (pct != null ? pct : 0) + '%';
}

// =============================================================================
// Server log + status + commands
// =============================================================================
const logEl = $('server-log');
function appendLog(line) {
  if (logEl.textContent === '(server log will appear here)') logEl.textContent = '';
  const cls = classifyLine(line);
  if (cls) {
    const span = document.createElement('span');
    span.className = cls;
    span.textContent = line + '\n';
    logEl.appendChild(span);
  } else {
    logEl.appendChild(document.createTextNode(line + '\n'));
  }
  // Cap the buffer to avoid eating memory on long runs.
  const MAX = 1200;
  while (logEl.childNodes.length > MAX) logEl.removeChild(logEl.firstChild);
  logEl.scrollTop = logEl.scrollHeight;
}
function classifyLine(line) {
  if (/\[mcserver\]/.test(line))                  return 'line-sys';
  if (/Done \([0-9.]+s\)!/.test(line))            return 'line-good';
  if (/\bWARN\b|warning/i.test(line))             return 'line-warn';
  if (/\bERROR\b|exception|caused by/i.test(line))return 'line-error';
  return null;
}

async function refreshServerStatus() {
  serverStatus = await window.api.server.status();
  const pill = $('server-state');
  const cmd = $('server-cmd');
  const cmdBtn = $('btn-cmd');
  if (!serverStatus.running) {
    pill.textContent = 'not running';
    pill.className = 'pill';
    cmd.disabled = true; cmdBtn.disabled = true;
  } else if (!serverStatus.ready) {
    pill.textContent = 'starting…';
    pill.className = 'pill warn';
    cmd.disabled = true; cmdBtn.disabled = true;
  } else {
    pill.textContent = 'ready';
    pill.className = 'pill good';
    cmd.disabled = false; cmdBtn.disabled = false;
  }
  // Banner sub-text may depend on ready state.
  if (currentHost?.isLocal) renderBanner();
  // Installed list shows running pill.
  renderInstalled();
}

$('btn-cmd').addEventListener('click', sendCmd);
$('server-cmd').addEventListener('keydown', (e) => { if (e.key === 'Enter') sendCmd(); });
function sendCmd() {
  const v = $('server-cmd').value.trim();
  if (!v) return;
  window.api.server.command(v);
  $('server-cmd').value = '';
}

// =============================================================================
// Toasts
// =============================================================================
function toast(kind, title, body) {
  const el = document.createElement('div');
  el.className = 'toast ' + (kind || 'info');
  el.innerHTML = `<div class="t-title">${esc(title)}</div>${body ? `<div class="t-body">${esc(body)}</div>` : ''}`;
  $('toasts').appendChild(el);
  setTimeout(() => {
    el.style.transition = 'opacity 0.3s, transform 0.3s';
    el.style.opacity = '0';
    el.style.transform = 'translateX(20px)';
    setTimeout(() => el.remove(), 320);
  }, 4500);
}
