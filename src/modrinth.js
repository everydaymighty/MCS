// Modrinth modpack handler.
//
// .mrpack files are ZIPs containing:
//   - modrinth.index.json     manifest of every file (URL + sha hashes) + deps
//   - overrides/              copied verbatim into the pack folder
//   - server-overrides/       same, but server-only (wins over overrides/)
//   - client-overrides/       ignored for server installs
//
// Each file in the manifest has an `env: { client, server }` block. We only
// download files where env.server is "required" or "optional".
//
// Modrinth API docs: https://docs.modrinth.com/api/   (public, no auth needed)
// Fabric meta API:   https://meta.fabricmc.net/

const fetch = require('node-fetch');
const fs    = require('fs');
const path  = require('path');
const crypto = require('crypto');
const AdmZip = require('adm-zip');
const { spawn } = require('child_process');
const { safeJoin, safeExtract } = require('./worldsync');
const deps = require('./deps');

const MODRINTH_API   = 'https://api.modrinth.com/v2';
const FABRIC_META    = 'https://meta.fabricmc.net/v2';
const NEOFORGE_MAVEN = 'https://maven.neoforged.net/releases/net/neoforged/neoforge';
const FORGE_MAVEN    = 'https://maven.minecraftforge.net/net/minecraftforge/forge';
const PACKS_DIR = process.env.MCSERVER_PACKS_DIR || path.join(__dirname, '..', 'packs');

// Pick the OS-specific NeoForge/Forge launch args file. The installer writes
// both; we launch with whichever matches the machine we're running on.
const ARGS_FILE = process.platform === 'win32' ? 'win_args.txt' : 'unix_args.txt';

if (!fs.existsSync(PACKS_DIR)) fs.mkdirSync(PACKS_DIR, { recursive: true });

// ---------------------------------------------------------------------------
// Public API
// ---------------------------------------------------------------------------

async function search(query) {
  const url = `${MODRINTH_API}/search?query=${encodeURIComponent(query)}`
            + `&facets=${encodeURIComponent('[["project_type:modpack"]]')}&limit=20`;
  const res = await fetch(url, { headers: { 'User-Agent': 'MCserver/0.5 (github)' } });
  if (!res.ok) throw new Error(`Modrinth search failed (${res.status})`);
  const data = await res.json();
  return data.hits.map(h => ({
    id:          h.project_id,
    slug:        h.slug,
    title:       h.title,
    description: h.description,
    downloads:   h.downloads,
    icon:        h.icon_url,
  }));
}

/**
 * Install a Modrinth modpack for SERVER use.
 *
 * @param {string} packId   Modrinth project id or slug
 * @param {(p: {stage:string, detail?:string, pct?:number}) => void} onProgress
 *        Optional progress callback (stage = "metadata"|"download"|"extract"
 *        |"mods"|"overrides"|"loader"|"done").
 * @returns {Promise<{ok:true, packDir, slug, mcVersion, loader, loaderVersion, serverJar}>}
 */
async function installPack(packId, onProgress = () => {}) {
  onProgress({ stage: 'metadata' });

  const project = await fetchJson(`${MODRINTH_API}/project/${packId}`);
  const versions = await fetchJson(`${MODRINTH_API}/project/${packId}/version`);
  if (!versions.length) throw new Error(`Pack ${packId} has no published versions`);
  const latest = versions[0];

  const mrpackFile = latest.files.find(f => f.filename.endsWith('.mrpack'))
                  || latest.files.find(f => f.primary)
                  || latest.files[0];
  if (!mrpackFile) throw new Error('No .mrpack file in this version');

  // Download the .mrpack into the pack folder, then run the shared installer.
  const packDir = path.join(PACKS_DIR, project.slug);
  fs.mkdirSync(packDir, { recursive: true });
  const mrpackPath = path.join(packDir, '_pack.mrpack');
  onProgress({ stage: 'download', detail: mrpackFile.filename });
  await downloadFile(mrpackFile.url, mrpackPath);

  return installFromMrpack(mrpackPath, project.slug, project.title, onProgress, { deleteSource: true });
}

/**
 * Install a modpack from a local .mrpack file the user picked (e.g. one they
 * exported from the Modrinth App). Reuses the exact same install pipeline as a
 * Modrinth download — only the source of the .mrpack differs.
 */
async function installFromFile(filePath, onProgress = () => {}) {
  if (!filePath || !fs.existsSync(filePath)) throw new Error(`File not found: ${filePath}`);
  if (!filePath.toLowerCase().endsWith('.mrpack')) {
    throw new Error('Please pick a .mrpack file (export one from the Modrinth App: ⋯ → Export).');
  }
  const baseName = path.basename(filePath).replace(/\.mrpack$/i, '');
  const slug  = slugify(baseName);
  // Don't delete the user's own file.
  return installFromMrpack(filePath, slug, baseName, onProgress, { deleteSource: false });
}

/**
 * Shared installer: takes a path to a .mrpack on disk plus a slug/title, and
 * does the real work — unpack overrides, download manifest files, install the
 * loader server, and write pack-meta.json.
 */
async function installFromMrpack(mrpackPath, slug, title, onProgress, { deleteSource } = {}) {
  if (!slug) throw new Error('Could not derive a name for this pack');
  const packDir = path.join(PACKS_DIR, slug);
  fs.mkdirSync(packDir, { recursive: true });

  // Read the manifest.
  onProgress({ stage: 'extract' });
  const zip = new AdmZip(mrpackPath);
  const manifestEntry = zip.getEntry('modrinth.index.json');
  if (!manifestEntry) throw new Error('Not a valid .mrpack (missing modrinth.index.json)');
  const manifest = JSON.parse(manifestEntry.getData().toString('utf8'));

  // Reinstall/update: drop the previous version's mods so removed or renamed
  // mods don't linger and crash the server. Worlds and configs are kept.
  clearMods(packDir);

  // Copy overrides/ then server-overrides/ (server wins on conflict).
  await extractOverrides(zip, packDir, 'overrides', onProgress);
  await extractOverrides(zip, packDir, 'server-overrides', onProgress);

  // Download every server-relevant file in the manifest.
  const serverFiles = (manifest.files || []).filter(f => (f.env || {}).server !== 'unsupported');
  for (let i = 0; i < serverFiles.length; i++) {
    const file = serverFiles[i];
    const dest = safeJoin(packDir, file.path);  // manifest paths must stay inside the pack
    onProgress({ stage: 'mods', detail: file.path, pct: Math.round(((i + 1) / serverFiles.length) * 100) });
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    await downloadWithFallback(file.downloads || [], dest, file.hashes?.sha1, file.path);
  }

  // Resolve loader + version from dependencies, install the loader server.
  onProgress({ stage: 'loader' });
  const deps = manifest.dependencies || {};
  const mcVersion = deps.minecraft;
  if (!mcVersion) throw new Error('Pack manifest missing minecraft version');

  let loader, loaderVersion, launch;
  if (deps['fabric-loader']) {
    loader        = 'fabric';
    loaderVersion = deps['fabric-loader'];
    const jar     = await downloadFabricServerJar(mcVersion, loaderVersion, packDir);
    launch = { kind: 'jar', jar: path.basename(jar) };
  } else if (deps['neoforge']) {
    loader        = 'neoforge';
    loaderVersion = deps['neoforge'];
    launch = { kind: 'args', base: await installNeoForgeServer(mcVersion, loaderVersion, packDir, onProgress) };
  } else if (deps['forge']) {
    loader        = 'forge';
    loaderVersion = deps['forge'];
    launch = { kind: 'args', base: await installForgeServer(mcVersion, loaderVersion, packDir, onProgress) };
  } else if (deps['quilt-loader']) {
    throw new Error('Quilt support not implemented yet (TODO in src/modrinth.js)');
  } else {
    throw new Error(`Unknown loader in deps: ${JSON.stringify(deps)}`);
  }

  // Save a small meta file so server.start() knows what to launch.
  const meta = {
    slug, title, mcVersion, loader, loaderVersion, launch,
    serverJar: launch.kind === 'jar' ? launch.jar : null,  // back-compat
    installedAt: new Date().toISOString(),
  };
  fs.writeFileSync(path.join(packDir, 'pack-meta.json'), JSON.stringify(meta, null, 2));

  if (deleteSource) { try { fs.unlinkSync(mrpackPath); } catch {} }

  onProgress({ stage: 'done' });
  return { ok: true, packDir, ...meta };
}

/** Make a filesystem/network-safe slug from an arbitrary pack name. */
function slugify(name) {
  return String(name).toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')   // non-alphanumerics -> dash
    .replace(/^-+|-+$/g, '')       // trim dashes
    .replace(/-{2,}/g, '-')        // collapse repeats
    || 'custom-pack';
}

function listInstalled() {
  if (!fs.existsSync(PACKS_DIR)) return [];
  return fs.readdirSync(PACKS_DIR, { withFileTypes: true })
    .filter(d => d.isDirectory())
    .map(d => {
      const metaPath = path.join(PACKS_DIR, d.name, 'pack-meta.json');
      let meta = null;
      try { meta = JSON.parse(fs.readFileSync(metaPath, 'utf8')); } catch {}
      return {
        slug: d.name,
        path: path.join(PACKS_DIR, d.name),
        ready: !!meta,
        meta,
      };
    });
}

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

async function fetchJson(url) {
  const res = await fetch(url, { headers: { 'User-Agent': 'MCserver/0.2 (github)' } });
  if (!res.ok) throw new Error(`GET ${url} -> ${res.status}`);
  return res.json();
}

/** Try each URL in order. Resolves on first success, throws if all fail. */
async function downloadWithFallback(urls, destPath, expectedSha1, label) {
  if (!urls.length) throw new Error(`No download URLs for ${label}`);
  let lastErr;
  for (const url of urls) {
    try {
      await downloadFile(url, destPath, expectedSha1);
      return;
    } catch (err) {
      lastErr = err;
    }
  }
  throw new Error(`All mirrors failed for ${label}: ${lastErr?.message || 'unknown'}`);
}

async function downloadFile(url, destPath, expectedSha1) {
  const res = await fetch(url, { headers: { 'User-Agent': 'MCserver/0.2' } });
  if (!res.ok) throw new Error(`GET ${url} -> ${res.status}`);

  await new Promise((resolve, reject) => {
    const out = fs.createWriteStream(destPath);
    res.body.pipe(out);
    res.body.on('error', reject);
    out.on('finish', resolve);
  });

  if (expectedSha1) {
    const got = sha1OfFile(destPath);
    if (got !== expectedSha1) {
      throw new Error(`Hash mismatch for ${destPath}: expected ${expectedSha1}, got ${got}`);
    }
  }
}

function sha1OfFile(p) {
  const h = crypto.createHash('sha1');
  h.update(fs.readFileSync(p));
  return h.digest('hex');
}

async function extractOverrides(zip, packDir, folderName, onProgress) {
  const prefix = folderName + '/';
  const entries = zip.getEntries().filter(e => e.entryName.startsWith(prefix) && !e.isDirectory);
  if (!entries.length) return;
  onProgress({ stage: 'overrides', detail: folderName });
  for (const entry of entries) {
    const rel = entry.entryName.slice(prefix.length);
    if (!rel) continue;
    const dest = safeJoin(packDir, rel);  // refuses "../" and absolute paths
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    fs.writeFileSync(dest, entry.getData());
  }
}

/**
 * Install a NeoForge server into packDir by downloading the official installer
 * jar and running it headless. The installer downloads the vanilla server,
 * builds the libraries/ tree, and writes the launch args files
 * (unix_args.txt / win_args.txt). Returns the args-file BASE dir (relative to
 * packDir) so the launcher can append the OS-specific file at runtime.
 *
 * Docs: https://docs.neoforged.net/user/docs/server
 */
async function installNeoForgeServer(mcVersion, neoVersion, packDir, onProgress, localInstaller) {
  const installerUrl = `${NEOFORGE_MAVEN}/${neoVersion}/neoforge-${neoVersion}-installer.jar`;
  const base = `libraries/net/neoforged/neoforge/${neoVersion}`;
  await runLoaderInstaller('NeoForge', installerUrl, base, packDir, onProgress, localInstaller, mcVersion);
  return base;
}

/**
 * Install a Forge server. Forge's coordinate combines MC + Forge version
 * (e.g. 1.20.1-47.2.0) and lives under net/minecraftforge/forge. Same headless
 * installer mechanism as NeoForge.
 */
async function installForgeServer(mcVersion, forgeVersion, packDir, onProgress, localInstaller) {
  const combined = `${mcVersion}-${forgeVersion}`;
  const installerUrl = `${FORGE_MAVEN}/${combined}/forge-${combined}-installer.jar`;
  const base = `libraries/net/minecraftforge/forge/${combined}`;
  await runLoaderInstaller('Forge', installerUrl, base, packDir, onProgress, localInstaller, mcVersion);
  return base;
}

/** Shared installer driver for NeoForge/Forge. */
async function runLoaderInstaller(label, installerUrl, argsBase, packDir, onProgress, localInstaller, mcVersion) {
  const installerPath = path.join(packDir, '_loader-installer.jar');
  if (localInstaller && fs.existsSync(localInstaller)) {
    // Server packs usually ship the exact installer they were tested with.
    fs.copyFileSync(localInstaller, installerPath);
  } else {
    onProgress({ stage: 'loader', detail: `downloading ${label} installer` });
    await downloadFile(installerUrl, installerPath);
  }

  onProgress({ stage: 'loader', detail: `running ${label} installer (this can take a minute)` });
  const java = await deps.ensureJava(deps.requiredJavaFor(mcVersion), onProgress);
  await runJava(java, ['-jar', installerPath, '--installServer'], packDir);

  // The installer should have produced the OS-specific args file.
  const argsPath = path.join(packDir, argsBase, ARGS_FILE);
  if (!fs.existsSync(argsPath)) {
    throw new Error(
      `${label} install finished but ${argsBase}/${ARGS_FILE} is missing. ` +
      `The installer may have failed — check that Java is installed.`,
    );
  }
  try { fs.unlinkSync(installerPath); } catch {}
  // The installer log + jar aren't needed at runtime.
  try { fs.unlinkSync(path.join(packDir, 'installer.log')); } catch {}
}

/** Run `<java> <args>` in cwd, resolving on exit code 0, rejecting otherwise. */
function runJava(java, args, cwd) {
  return new Promise((resolve, reject) => {
    let proc;
    try {
      proc = spawn(java, args, { cwd });
    } catch (err) {
      return reject(new Error('Could not launch Java — is it installed and on PATH? ' + err.message));
    }
    let tail = '';
    const grab = (d) => { tail = (tail + d.toString('utf8')).slice(-2000); };
    proc.stdout.on('data', grab);
    proc.stderr.on('data', grab);
    proc.on('error', (err) =>
      reject(new Error('Java failed to start (install Java 21 from https://adoptium.net/): ' + err.message)));
    proc.on('exit', (code) => {
      if (code === 0) resolve();
      else reject(new Error(`Installer exited with code ${code}.\n${tail.trim()}`));
    });
  });
}

async function downloadFabricServerJar(mcVersion, loaderVersion, packDir) {
  // Get the latest installer version (first entry is latest stable).
  const installers = await fetchJson(`${FABRIC_META}/versions/installer`);
  const installerVersion = installers.find(i => i.stable)?.version || installers[0].version;

  const url = `${FABRIC_META}/versions/loader/${encodeURIComponent(mcVersion)}`
            + `/${encodeURIComponent(loaderVersion)}`
            + `/${encodeURIComponent(installerVersion)}/server/jar`;
  const dest = path.join(packDir, 'server.jar');
  await downloadFile(url, dest);
  return dest;
}

// ---------------------------------------------------------------------------
// CurseForge-style server packs (All the Mods 10 and friends)
// ---------------------------------------------------------------------------

/** Delete <packDir>/mods so a reinstall starts from the new pack's mod list. */
function clearMods(packDir) {
  fs.rmSync(path.join(packDir, 'mods'), { recursive: true, force: true });
}

/** Files a re-import must not clobber: the world and the user's own settings. */
const KEEP_ON_REIMPORT = /^(world(\.previous)?\/|server\.properties$|eula\.txt$|ops\.json$|whitelist\.json$|banned-(players|ips)\.json$)/;

/**
 * Look inside a server-pack zip and work out what it needs. Pure: reads the
 * zip only, writes nothing. Exported for tests.
 *
 * Returns { prefix, loader, loaderVersion, mcVersion, installerEntry, memoryMb }.
 */
function inspectServerPack(zip) {
  const files = zip.getEntries().filter(e => !e.isDirectory).map(e => e.entryName.replace(/\\/g, '/'));
  if (!files.length) throw new Error('This zip is empty.');

  // Many server packs wrap everything in one top-level folder; look through it.
  const firstDir = files[0].includes('/') ? files[0].split('/')[0] + '/' : '';
  const prefix = firstDir && files.every(f => f.startsWith(firstDir)) ? firstDir : '';
  const rel = files.map(f => f.slice(prefix.length));

  if (rel.includes('modrinth.index.json')) {
    throw new Error('This is a Modrinth pack — rename it to .mrpack and use "Install from .mrpack file" instead.');
  }
  if (!rel.some(f => f.startsWith('mods/'))) {
    throw new Error('No mods/ folder found. Pick the pack\'s SERVER files zip (on CurseForge: Files → the version → Additional Files → Server Pack).');
  }

  const readText = (name) => {
    const e = zip.getEntry(prefix + name);
    return e ? e.getData().toString('utf8') : '';
  };
  // Scripts/variable files at the top level that may name the versions.
  const scriptText = rel
    .filter(f => !f.includes('/') && /\.(sh|bat|cmd|ps1|txt|cfg|properties)$/i.test(f))
    .map(readText).join('\n');
  const variable = (name) => {
    const m = scriptText.match(new RegExp(`(?:^|\\s|set\\s+)"?${name}\\s*=\\s*"?([0-9A-Za-z._-]+)`, 'mi'));
    return m ? m[1] : null;
  };

  let loader = null, loaderVersion = null, installerEntry = null;
  let mcVersion = variable('MINECRAFT_VERSION') || variable('MC_VERSION');

  const neoJar = rel.find(f => /^neoforge-[0-9][\w.-]*-installer\.jar$/i.test(f));
  const forgeJar = rel.find(f => /^forge-[0-9][\w.-]*-installer\.jar$/i.test(f));
  if (neoJar) {
    loader = 'neoforge';
    loaderVersion = neoJar.replace(/^neoforge-/i, '').replace(/-installer\.jar$/i, '');
    installerEntry = prefix + neoJar;
  } else if (variable('NEOFORGE_VERSION')) {
    loader = 'neoforge';
    loaderVersion = variable('NEOFORGE_VERSION');
  } else if (forgeJar) {
    loader = 'forge';
    const combined = forgeJar.replace(/^forge-/i, '').replace(/-installer\.jar$/i, '');
    const dash = combined.indexOf('-');
    mcVersion = mcVersion || combined.slice(0, dash);
    loaderVersion = combined.slice(dash + 1);
    installerEntry = prefix + forgeJar;
  } else if (variable('FORGE_VERSION')) {
    loader = 'forge';
    loaderVersion = variable('FORGE_VERSION');
  } else {
    const lib = rel.find(f => /^libraries\/net\/neoforged\/neoforge\/[^/]+\/(unix|win)_args\.txt$/.test(f));
    if (lib) { loader = 'neoforge'; loaderVersion = lib.split('/')[4]; }
  }
  if (!loader) {
    throw new Error('Could not tell which mod loader this server pack uses (looked for a NeoForge/Forge installer or NEOFORGE_VERSION / FORGE_VERSION in its start scripts). Fabric server packs aren\'t supported yet.');
  }
  if (loader === 'neoforge' && !mcVersion) mcVersion = mcVersionFromNeoForge(loaderVersion);
  if (loader === 'forge' && !mcVersion) {
    throw new Error('Found Forge ' + loaderVersion + ' but not the Minecraft version (MINECRAFT_VERSION) in the start scripts.');
  }

  // Memory: honour -Xmx from user_jvm_args.txt; modded server packs need lots.
  let memoryMb = 8192;
  const jvm = readText('user_jvm_args.txt').split('\n').filter(l => !l.trim().startsWith('#')).join(' ');
  const xmx = jvm.match(/-Xmx(\d+)([gGmM])/);
  if (xmx) memoryMb = Number(xmx[1]) * (/g/i.test(xmx[2]) ? 1024 : 1);

  return { prefix, loader, loaderVersion, mcVersion, installerEntry, memoryMb };
}

/** NeoForge 21.1.x → Minecraft 1.21.1, 20.4.x → 1.20.4, 21.0.x → 1.21. */
function mcVersionFromNeoForge(v) {
  const [maj, min] = String(v).split('.').map(n => parseInt(n, 10));
  if (!Number.isFinite(maj) || !Number.isFinite(min)) return null;
  if (maj <= 21) return min === 0 ? `1.${maj}` : `1.${maj}.${min}`;
  return `${maj}.${min}`; // year-style Minecraft versions (26.1, ...)
}

/**
 * Import a CurseForge-style server pack zip (e.g. All the Mods 10's
 * "Server Pack" download). Extracts it into packs/<slug>, installs the
 * NeoForge/Forge server, and writes pack-meta.json like a Modrinth install.
 * Everyone in the group should import the same zip so the slug matches.
 */
async function importServerPack(zipPath, onProgress = () => {}) {
  if (!zipPath || !fs.existsSync(zipPath)) throw new Error(`File not found: ${zipPath}`);
  if (!/\.zip$/i.test(zipPath)) throw new Error('Pick the server pack .zip file.');

  onProgress({ stage: 'extract' });
  const zip = new AdmZip(zipPath);
  const info = inspectServerPack(zip);
  const title = path.basename(zipPath).replace(/\.zip$/i, '');
  const slug = slugify(title);
  const packDir = path.join(PACKS_DIR, slug);
  fs.mkdirSync(packDir, { recursive: true });

  clearMods(packDir);
  onProgress({ stage: 'overrides', detail: 'server files' });
  let installerPath = null;
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue;
    const name = entry.entryName.replace(/\\/g, '/');
    const rel = name.slice(info.prefix.length);
    if (!rel) continue;
    const dest = safeJoin(packDir, rel);
    if (KEEP_ON_REIMPORT.test(rel) && fs.existsSync(dest)) continue;
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    fs.writeFileSync(dest, entry.getData());
    if (info.installerEntry && name === info.installerEntry) installerPath = dest;
  }

  onProgress({ stage: 'loader', detail: `${info.loader} ${info.loaderVersion}` });
  const base = info.loader === 'neoforge'
    ? await installNeoForgeServer(info.mcVersion, info.loaderVersion, packDir, onProgress, installerPath)
    : await installForgeServer(info.mcVersion, info.loaderVersion, packDir, onProgress, installerPath);

  const meta = {
    slug, title, mcVersion: info.mcVersion, loader: info.loader, loaderVersion: info.loaderVersion,
    launch: { kind: 'args', base }, serverJar: null, memoryMb: info.memoryMb,
    source: 'server-pack', installedAt: new Date().toISOString(),
  };
  fs.writeFileSync(path.join(packDir, 'pack-meta.json'), JSON.stringify(meta, null, 2));
  onProgress({ stage: 'done' });
  return { ok: true, packDir, ...meta };
}

module.exports = {
  search, installPack, installFromFile, importServerPack, listInstalled,
  inspectServerPack, mcVersionFromNeoForge, slugify, PACKS_DIR,
};
