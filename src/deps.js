// Gets the outside programs MCserver needs, so friends don't have to.
//
//  - Java: Minecraft servers need a specific Java (21 for 1.20.5+). If the
//    Java on PATH is missing or too old, we download Eclipse Temurin (the
//    free OpenJDK build) into our own data folder. Nothing is installed
//    system-wide and no admin rights are needed.
//  - Tailscale: needs a real installer (it adds a network driver), so we
//    download the official installer and open it; the user clicks through.

const fs   = require('fs');
const os   = require('os');
const path = require('path');
const fetch = require('node-fetch');
const AdmZip = require('adm-zip');
const { execFile, spawn } = require('child_process');
const { promisify } = require('util');
const execFileP = promisify(execFile);

const DATA_DIR = process.env.MCSERVER_DATA_DIR || path.join(__dirname, '..');
const JAVA_DIR = path.join(DATA_DIR, 'java');
const ADOPTIUM  = 'https://api.adoptium.net/v3/binary/latest';
const TAILSCALE_WIN_INSTALLER = 'https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe';
const UA = { 'User-Agent': 'MCserver (github.com/everydaymighty/MCS)' };

const EXE = process.platform === 'win32' ? 'java.exe' : 'java';
const cache = new Map(); // major -> java command

/** Java major version a Minecraft version needs.
 *  Pre-1.17 → 8, 1.17–1.20.4 → 17, 1.20.5–1.21.x → 21, year versions (26.1+) → 25. */
function requiredJavaFor(mcVersion) {
  if (!mcVersion) return 21;
  const parts = String(mcVersion).split('.').map(n => parseInt(n, 10));
  const [maj, min, patch] = [parts[0] || 0, parts[1] || 0, parts[2] || 0];
  if (maj >= 26) return 25;
  if (maj < 1 || (maj === 1 && min < 17)) return 8;
  if (maj === 1 && (min < 20 || (min === 20 && patch < 5))) return 17;
  return 21;
}

/** Parse "openjdk version \"21.0.4\"" (→ 21) or "java version \"1.8.0_421\"" (→ 8). */
function parseJavaMajor(text) {
  const m = String(text || '').match(/version\s+"(\d+)(?:\.(\d+))?/);
  if (!m) return null;
  const a = parseInt(m[1], 10);
  return a === 1 && m[2] ? parseInt(m[2], 10) : a;
}

async function javaMajorOf(cmd) {
  try {
    const { stderr, stdout } = await execFileP(cmd, ['-version'], { timeout: 15000 });
    return parseJavaMajor(stderr || stdout);
  } catch {
    return null;
  }
}

/** Where a downloaded Java for `major` lives. */
function localJavaPath(major) {
  return path.join(JAVA_DIR, `jre-${major}`, 'bin', EXE);
}

/**
 * Return a java command that can run Minecraft needing Java `major`.
 * Order: our own downloaded copy → Java on PATH if it's the right version
 * → download one now. Minecraft wants an exact-ish match for old versions
 * (Java 8 for <1.17), so PATH Java is only used if its major is in range.
 */
async function ensureJava(major, onProgress = () => {}) {
  if (cache.has(major)) return cache.get(major);

  const local = localJavaPath(major);
  if (fs.existsSync(local) && (await javaMajorOf(local)) === major) {
    cache.set(major, local);
    return local;
  }

  const onPath = await javaMajorOf('java');
  const pathOk = onPath && (major === 8 ? onPath === 8 : onPath >= major && onPath < major + 8);
  if (pathOk) {
    cache.set(major, 'java');
    return 'java';
  }

  await downloadJava(major, onProgress);
  if ((await javaMajorOf(local)) !== major) {
    throw new Error(`Downloaded Java ${major}, but it won't run. Try installing Java ${major} from https://adoptium.net/ yourself.`);
  }
  cache.set(major, local);
  return local;
}

function adoptiumTarget() {
  const osName = { win32: 'windows', darwin: 'mac', linux: 'linux' }[process.platform];
  const arch = { x64: 'x64', arm64: 'aarch64' }[process.arch];
  if (!osName || !arch) throw new Error(`No automatic Java download for ${process.platform}/${process.arch}. Install Java from https://adoptium.net/.`);
  return { osName, arch };
}

/** Download a Temurin JRE for `major` into JAVA_DIR/jre-<major>. */
async function downloadJava(major, onProgress) {
  const { osName, arch } = adoptiumTarget();
  const url = `${ADOPTIUM}/${major}/ga/${osName}/${arch}/jre/hotspot/normal/eclipse`;
  fs.mkdirSync(JAVA_DIR, { recursive: true });
  const isZip = osName === 'windows';
  const archive = path.join(JAVA_DIR, `_download-${major}${isZip ? '.zip' : '.tar.gz'}`);

  onProgress({ stage: 'java', detail: `Downloading Java ${major} (about 50 MB, one time only)…` });
  await downloadTo(url, archive, (pct) => onProgress({ stage: 'java', pct, detail: `Downloading Java ${major}… ${pct}%` }));

  onProgress({ stage: 'java', detail: `Unpacking Java ${major}…` });
  const staging = path.join(JAVA_DIR, `_unpack-${major}`);
  fs.rmSync(staging, { recursive: true, force: true });
  fs.mkdirSync(staging, { recursive: true });
  try {
    if (isZip) {
      const { safeExtract } = require('./worldsync');
      safeExtract(new AdmZip(archive), staging);
    } else {
      await execFileP('tar', ['-xzf', archive, '-C', staging]);
    }
    // The archive holds one folder like "jdk-21.0.5+11-jre" (macOS: …/Contents/Home).
    const top = fs.readdirSync(staging).filter(n => !n.startsWith('.'));
    if (top.length !== 1) throw new Error('Unexpected Java download layout');
    let home = path.join(staging, top[0]);
    if (fs.existsSync(path.join(home, 'Contents', 'Home'))) home = path.join(home, 'Contents', 'Home');
    const dest = path.join(JAVA_DIR, `jre-${major}`);
    fs.rmSync(dest, { recursive: true, force: true });
    fs.renameSync(home, dest);
  } finally {
    fs.rmSync(staging, { recursive: true, force: true });
    try { fs.unlinkSync(archive); } catch {}
  }
  onProgress({ stage: 'java', detail: `Java ${major} is ready.` });
}

/** Stream a URL to disk with a percentage callback. */
async function downloadTo(url, dest, onPct = () => {}) {
  const res = await fetch(url, { headers: UA });
  if (!res.ok) throw new Error(`Download failed (${res.status}) from ${url}`);
  const total = Number(res.headers.get('content-length')) || 0;
  let got = 0, last = -1;
  await new Promise((resolve, reject) => {
    const out = fs.createWriteStream(dest);
    res.body.on('data', (chunk) => {
      got += chunk.length;
      const pct = total ? Math.floor((got / total) * 100) : 0;
      if (pct !== last && pct % 5 === 0) { last = pct; onPct(pct); }
    });
    res.body.on('error', reject);
    out.on('error', reject);
    out.on('finish', resolve);
    res.body.pipe(out);
  });
}

/**
 * Download Tailscale's official Windows installer and open it. Returns
 * { ok, started } or { ok:false, openUrl } where the UI should send the user
 * to the download page instead (non-Windows, or the download failed).
 */
async function installTailscale(onProgress = () => {}) {
  const page = 'https://tailscale.com/download';
  if (process.platform !== 'win32') return { ok: false, openUrl: page };
  try {
    const dest = path.join(os.tmpdir(), 'tailscale-setup-latest.exe');
    onProgress({ stage: 'tailscale', detail: 'Downloading Tailscale…' });
    await downloadTo(TAILSCALE_WIN_INSTALLER, dest,
      (pct) => onProgress({ stage: 'tailscale', pct, detail: `Downloading Tailscale… ${pct}%` }));
    spawn(dest, [], { detached: true, stdio: 'ignore' }).unref();
    return { ok: true, started: true };
  } catch (err) {
    return { ok: false, openUrl: page, reason: err.message };
  }
}

module.exports = {
  ensureJava, requiredJavaFor, parseJavaMajor, installTailscale, downloadTo, localJavaPath, JAVA_DIR,
};
