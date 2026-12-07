// Minecraft server controller.
// Spawns the server JAR as a child process, captures its stdout/stderr,
// and lets us send commands via stdin (so we can /save-all, /stop, etc.).

const { spawn, execFile } = require('child_process');
const path = require('path');
const fs   = require('fs');
const util = require('util');
const execFileP = util.promisify(execFile);

const PACKS_DIR = process.env.MCSERVER_PACKS_DIR || path.join(__dirname, '..', 'packs');

// Module state — only one server at a time per app instance.
let proc = null;
let currentSlug = null;
let isReady = false;
let intentionalStop = false; // set true when stop() is called, false on unexpected death
const logListeners = [];
const exitListeners = [];   // cb(code, { intentional }) — fired when server process exits

// ---------------------------------------------------------------------------
// Public API
// ---------------------------------------------------------------------------

/**
 * Start the Minecraft server for an installed pack.
 * Auto-accepts the EULA. Resolves once the process is spawned (not when MC
 * finishes loading — that's signaled later via isReady / "Done" log line).
 */
async function start(packSlug, { memoryMb } = {}) {
  if (proc) throw new Error('Server already running');

  const packDir = path.join(PACKS_DIR, packSlug);
  const metaPath = path.join(packDir, 'pack-meta.json');
  if (!fs.existsSync(metaPath)) {
    throw new Error(`Pack "${packSlug}" not installed (no pack-meta.json). Install it first.`);
  }
  const meta = JSON.parse(fs.readFileSync(metaPath, 'utf8'));
  // Server packs record how much memory they need (ATM10 wants 8 GB+).
  memoryMb = memoryMb || meta.memoryMb || 4096;

  // Resolve how to launch this pack. Newer installs carry a `launch` descriptor;
  // older Fabric-only installs only have `serverJar`, so fall back to that.
  const launch = meta.launch
    || (meta.serverJar ? { kind: 'jar', jar: meta.serverJar } : { kind: 'jar', jar: 'server.jar' });

  const launchArgs = resolveLaunchArgs(launch, packDir);  // throws if files are missing

  // Verify Java is available; helpful error if not.
  const javaInfo = await detectJava();
  if (!javaInfo.found) {
    throw new Error('Java not found on PATH. Install Java 21 from https://adoptium.net/ and restart.');
  }

  // Accept the EULA up front (idempotent).
  writeEula(packDir);

  // Reasonable defaults in server.properties so the server is reachable.
  // We only write the file if it doesn't already exist, so user edits stick.
  ensureServerProperties(packDir);

  emit(`[mcserver] starting "${meta.title || packSlug}" (${meta.loader} ${meta.mcVersion}) with ${memoryMb}MB...`);
  emit(`[mcserver] java: ${javaInfo.version}`);

  // Warn if Java major version looks wrong for the pack's MC version.
  const javaMajor    = parseJavaMajor(javaInfo.version);
  const requiredJava = requiredJavaFor(meta.mcVersion);
  if (javaMajor && requiredJava && javaMajor < requiredJava) {
    emit(`[mcserver] ⚠️  WARNING: Your Java is ${javaMajor}, but Minecraft ${meta.mcVersion} typically needs Java ${requiredJava} or higher. The server will likely refuse to start. Install Java ${requiredJava}: https://adoptium.net/`);
  }

  proc = spawn('java', [
    `-Xmx${memoryMb}M`,
    `-Xms${Math.floor(memoryMb / 2)}M`,
    ...launchArgs,
    'nogui',
  ], { cwd: packDir });

  currentSlug = packSlug;
  isReady = false;
  intentionalStop = false;

  attachStreams(proc);

  proc.on('exit', (code) => {
    const wasIntentional = intentionalStop;
    emit(`[mcserver] exited with code ${code}${wasIntentional ? '' : ' (unexpected)'}`);
    if (!wasIntentional && code !== 0) {
      emit(`[mcserver] ⚠️  Server died unexpectedly. Check the log above for errors. Common causes: Java version mismatch, mod crash, missing dependencies, or port 25565 already in use.`);
    }
    proc = null;
    currentSlug = null;
    isReady = false;
    for (const cb of exitListeners) {
      try { cb(code, { intentional: wasIntentional }); } catch {}
    }
  });

  return { ok: true, packSlug, pid: proc.pid };
}

/**
 * Cleanly stop the server: /save-all, then /stop, then wait for the process
 * to exit. Resolves when the process has exited (or after a 30s hard timeout).
 */
async function stop() {
  if (!proc) return { ok: true, alreadyStopped: true };

  intentionalStop = true;
  const local = proc;
  sendCommand('save-all');
  await wait(2000);
  sendCommand('stop');

  await Promise.race([
    new Promise(res => local.once('exit', res)),
    wait(30_000),
  ]);

  if (proc === local) {
    try { local.kill('SIGKILL'); } catch {}
  }
  return { ok: true };
}

/** Send a console command to the running server (no leading slash). */
function sendCommand(line) {
  if (!proc) return false;
  proc.stdin.write(line + '\n');
  return true;
}

function getStatus() {
  return {
    running:    !!proc,
    ready:      isReady,
    packSlug:   currentSlug,
    pid:        proc?.pid || null,
  };
}

function onLogLine(cb) {
  logListeners.push(cb);
}

/** Register a callback fired when the server process exits.
 *  cb signature: (code, { intentional: bool }) */
function onExit(cb) {
  exitListeners.push(cb);
}

// ---------------------------------------------------------------------------
// Internals
// ---------------------------------------------------------------------------

/**
 * Turn a pack's launch descriptor into the java arguments that select the
 * server, and verify the referenced files exist.
 *   { kind: 'jar',  jar: 'server.jar' }       -> ['-jar', 'server.jar']
 *   { kind: 'args', base: 'libraries/.../X' } -> ['@libraries/.../X/<os>_args.txt']
 * The args-file form is how NeoForge/Forge launch — the installer writes a file
 * full of the module path + main class, which java reads via the '@' prefix.
 */
function resolveLaunchArgs(launch, packDir) {
  if (launch.kind === 'jar') {
    const jar = launch.jar || 'server.jar';
    if (!fs.existsSync(path.join(packDir, jar))) {
      throw new Error(`Server JAR missing at ${path.join(packDir, jar)}`);
    }
    return ['-jar', jar];
  }

  if (launch.kind === 'args') {
    const argsFile = process.platform === 'win32' ? 'win_args.txt' : 'unix_args.txt';
    const rel = `${launch.base}/${argsFile}`;
    if (!fs.existsSync(path.join(packDir, launch.base, argsFile))) {
      throw new Error(
        `Launch args file missing at ${rel}. The ${launch.base.includes('neoforge') ? 'NeoForge' : 'Forge'} `
        + `install may be incomplete — try reinstalling the pack.`,
      );
    }
    // java reads launch args from the file; pass the path relative to cwd.
    return [`@${rel}`];
  }

  throw new Error(`Unknown launch kind: ${launch.kind}`);
}

function attachStreams(p) {
  let stdoutBuf = '';
  let stderrBuf = '';

  p.stdout.on('data', (chunk) => {
    stdoutBuf += chunk.toString('utf8');
    let i;
    while ((i = stdoutBuf.indexOf('\n')) !== -1) {
      const line = stdoutBuf.slice(0, i).replace(/\r$/, '');
      stdoutBuf = stdoutBuf.slice(i + 1);
      handleLine(line);
    }
  });

  p.stderr.on('data', (chunk) => {
    stderrBuf += chunk.toString('utf8');
    let i;
    while ((i = stderrBuf.indexOf('\n')) !== -1) {
      const line = stderrBuf.slice(0, i).replace(/\r$/, '');
      stderrBuf = stderrBuf.slice(i + 1);
      handleLine(line);
    }
  });
}

function handleLine(line) {
  if (!isReady && /Done \([0-9.]+s\)!/.test(line)) {
    isReady = true;
    emit('[mcserver] ✅ server is ready for players');
  }
  emit(line);
}

function emit(line) {
  if (line == null) return;
  for (const cb of logListeners) cb(line);
}

function writeEula(packDir) {
  const eulaPath = path.join(packDir, 'eula.txt');
  fs.writeFileSync(
    eulaPath,
    `# Mojang EULA auto-accepted by MCserver — by using this app you agree to https://aka.ms/MinecraftEULA\neula=true\n`,
  );
}

function ensureServerProperties(packDir) {
  const propsPath = path.join(packDir, 'server.properties');
  if (fs.existsSync(propsPath)) return;
  fs.writeFileSync(
    propsPath,
    [
      'server-port=25565',
      'online-mode=true',           // everyone uses real Microsoft/Mojang accounts — proper auth + skins
      'enable-rcon=false',
      'motd=A MCserver-hosted Modrinth pack',
      'max-players=10',
      'view-distance=10',
      'difficulty=normal',
      'gamemode=survival',
      '',
    ].join('\n'),
  );
}

async function detectJava() {
  try {
    const { stderr } = await execFileP('java', ['-version']);
    const first = stderr.split('\n')[0]?.trim() || 'java present';
    return { found: true, version: first };
  } catch {
    return { found: false };
  }
}

/** Parse a major Java version number from `java -version` output.
 *  Handles both "java version \"1.8.0_421\"" (→ 8) and "openjdk version \"21.0.4\"" (→ 21). */
function parseJavaMajor(versionLine) {
  if (!versionLine) return null;
  const m = versionLine.match(/version\s+"(\d+)(?:\.(\d+))?/);
  if (!m) return null;
  const a = parseInt(m[1], 10);
  const b = m[2] ? parseInt(m[2], 10) : null;
  // Old style 1.8 means Java 8.
  if (a === 1 && b != null) return b;
  return a;
}

/** Map a Minecraft version to the Java major version it typically requires.
 *  Pre-1.17 → 8, 1.17–1.20.4 → 17, 1.20.5+ → 21. */
function requiredJavaFor(mcVersion) {
  if (!mcVersion) return null;
  const parts = mcVersion.split('.').map(n => parseInt(n, 10));
  const [maj, min, patch] = [parts[0] || 0, parts[1] || 0, parts[2] || 0];
  if (maj < 1 || (maj === 1 && min < 17)) return 8;
  if (maj === 1 && (min < 20 || (min === 20 && patch < 5))) return 17;
  return 21;
}

function wait(ms) { return new Promise(r => setTimeout(r, ms)); }

module.exports = { start, stop, sendCommand, getStatus, onLogLine, onExit };
