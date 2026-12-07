// World sync over the tailnet — peer-to-peer transfer of the world save.
//
// Receiver (always listening on WORLD_SYNC_PORT once startReceiver() runs):
//   1. Accept a TCP connection.
//   2. Read a header line: {"slug":"foo","sizeBytes":12345}\n
//   3. Receive sizeBytes raw bytes into packs/<slug>/_incoming-world.zip
//   4. Unzip into packs/<slug>/world/ (replacing what's there)
//   5. Reply with {"type":"OK"}\n and close.
//
// Sender (sendTo):
//   1. Zip packs/<slug>/world/ into memory.
//   2. Open TCP to peer:WORLD_SYNC_PORT, write header, write bytes.
//   3. Read ack line, resolve.
//
// For typical modded worlds (~20-200 MB) this fits in memory fine. For
// monsters bigger than that, stream the zip to disk while sending — TODO.

const fs   = require('fs');
const path = require('path');
const net  = require('net');
const { EventEmitter } = require('events');
const AdmZip = require('adm-zip');

const WORLD_SYNC_PORT = 25581;
const PACKS_DIR = process.env.MCSERVER_PACKS_DIR || path.join(__dirname, '..', 'packs');

// Slugs become directory names and arrive over the network, so constrain them
// hard to avoid path traversal (e.g. "../../etc").
const SAFE_SLUG = /^[a-z0-9][a-z0-9._-]*$/i;
function isSafeSlug(slug) {
  return typeof slug === 'string' && slug.length <= 128 && SAFE_SLUG.test(slug)
    && !slug.includes('..');
}

const events = new EventEmitter();
let server = null;

// Never take a world nobody asked for. main.js calls expectWorld() when it
// accepts a REQUEST_HANDOFF; only that peer, for that pack, within the time
// window, may upload. Anything else is refused before a byte is written.
const EXPECT_TTL_MS = 10 * 60 * 1000;
let expected = null; // { ip, slug, until }

function normalizeIp(ip) {
  return String(ip || '').replace(/^::ffff:/i, '');
}

/** Allow one upload of `slug` from `ip` in the next EXPECT_TTL_MS. */
function expectWorld(ip, slug, ttlMs = EXPECT_TTL_MS) {
  expected = { ip: normalizeIp(ip), slug, until: Date.now() + ttlMs };
}

function cancelExpectedWorld() { expected = null; }

function takeExpectation(remoteIp, slug) {
  if (!expected) return 'no handoff was requested';
  if (Date.now() > expected.until) { expected = null; return 'handoff request expired'; }
  if (normalizeIp(remoteIp) !== expected.ip) return 'sender is not the peer that requested the handoff';
  if (slug !== expected.slug) return 'unexpected pack';
  expected = null; // one upload per accepted handoff
  return null;
}

/**
 * Only Tailscale (100.64.0.0/10, fd7a:115c:a1e0::/48) and loopback peers may
 * talk to the coordination and world-sync ports, so a stranger on the same
 * Wi-Fi can't reach them even though the sockets listen on every interface.
 */
function isTrustedPeer(remoteIp) {
  const ip = normalizeIp(remoteIp);
  if (ip === '127.0.0.1' || ip === '::1') return true;
  if (/^fd7a:115c:a1e0:/i.test(ip)) return true;
  const m = ip.match(/^(\d+)\.(\d+)\.\d+\.\d+$/);
  return !!m && Number(m[1]) === 100 && Number(m[2]) >= 64 && Number(m[2]) <= 127;
}

/**
 * Start the always-on receiver. Idempotent.
 * Emits 'progress' { stage, pct, detail } and 'received' { slug, bytes }.
 */
async function startReceiver() {
  if (server) return { ok: true, alreadyRunning: true, port: WORLD_SYNC_PORT };

  server = net.createServer((sock) => handleIncoming(sock));
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(WORLD_SYNC_PORT, () => resolve());
  });
  return { ok: true, port: WORLD_SYNC_PORT };
}

async function stopReceiver() {
  if (!server) return;
  await new Promise(r => server.close(r));
  server = null;
}

/**
 * Zip and send the world for packSlug to peerIp.
 * Returns { ok, bytes } on success, throws on error.
 */
async function sendTo(peerIp, packSlug) {
  if (!isSafeSlug(packSlug)) throw new Error(`Invalid pack slug: ${packSlug}`);
  const packDir  = path.join(PACKS_DIR, packSlug);
  const worldDir = path.join(packDir, 'world');
  if (!fs.existsSync(worldDir)) {
    throw new Error(`No world folder at ${worldDir} — has the server run at least once?`);
  }

  events.emit('progress', { stage: 'zip', detail: packSlug });
  const zip = new AdmZip();
  zip.addLocalFolder(worldDir);
  const buf = zip.toBuffer();

  events.emit('progress', { stage: 'connect', detail: peerIp });
  return new Promise((resolve, reject) => {
    const sock = net.connect(WORLD_SYNC_PORT, peerIp);
    let ackBuf = '';
    let settled = false;
    const fail = (e) => { if (settled) return; settled = true; try { sock.destroy(); } catch {}; reject(e); };

    sock.on('error', fail);
    sock.setTimeout(120_000, () => fail(new Error('Send timeout')));
    sock.on('connect', () => {
      const header = JSON.stringify({ slug: packSlug, sizeBytes: buf.length }) + '\n';
      sock.write(header);
      // Chunk the buffer to emit progress.
      const CHUNK = 256 * 1024;
      let sent = 0;
      const sendNext = () => {
        if (sent >= buf.length) return;
        const end = Math.min(buf.length, sent + CHUNK);
        const ok = sock.write(buf.slice(sent, end));
        sent = end;
        events.emit('progress', {
          stage: 'send', pct: Math.round((sent / buf.length) * 100), detail: `${(sent/1024/1024).toFixed(1)} MB`,
        });
        if (ok) setImmediate(sendNext);
        else sock.once('drain', sendNext);
      };
      sendNext();
    });
    sock.on('data', (chunk) => {
      ackBuf += chunk.toString('utf8');
      const i = ackBuf.indexOf('\n');
      if (i !== -1) {
        let ack; try { ack = JSON.parse(ackBuf.slice(0, i)); } catch {}
        if (settled) return; settled = true;
        try { sock.destroy(); } catch {}
        if (ack?.type === 'OK') resolve({ ok: true, bytes: buf.length });
        else reject(new Error('Receiver rejected: ' + (ack?.reason || 'unknown')));
      }
    });
  });
}

function onEvent(evt, cb) { events.on(evt, cb); }

// ---------------------------------------------------------------------------
// Receiver internals
// ---------------------------------------------------------------------------

function handleIncoming(sock) {
  if (!isTrustedPeer(sock.remoteAddress)) { sock.destroy(); return; }
  // IMPORTANT: do NOT set encoding — we need raw Buffers since the body is
  // binary zip data. The header is ASCII so we can scan bytes for '\n' = 0x0a.
  let phase = 'header';
  let headerBytes = Buffer.alloc(0);
  let header = null;
  let received = 0;
  let outStream = null;
  let outPath = null;

  // If the sender disappears mid-transfer, throw the partial zip away. The
  // existing world is untouched: it is only replaced after a full receive.
  const abandon = (reason) => {
    if (phase !== 'body') return;
    phase = 'done';
    if (outStream) outStream.destroy();
    try { if (outPath) fs.unlinkSync(outPath); } catch {}
    events.emit('progress', { stage: 'error', detail: reason });
  };
  sock.on('error', (err) => { try { sock.destroy(); } catch {}; abandon(err.message); });
  sock.on('close', () => abandon('sender disconnected before the transfer finished'));

  sock.on('data', (chunk) => {
    if (phase === 'done') return;
    if (phase === 'header') {
      headerBytes = Buffer.concat([headerBytes, chunk]);
      const nl = headerBytes.indexOf(0x0a);
      if (nl === -1) {
        // Safety cap so a malicious peer can't grow this forever.
        if (headerBytes.length > 64 * 1024) { sock.destroy(); return; }
        return;
      }
      const headerStr = headerBytes.slice(0, nl).toString('utf8');
      try { header = JSON.parse(headerStr); }
      catch { sock.write('{"type":"ERROR","reason":"bad header"}\n'); sock.end(); return; }

      if (!header.slug || typeof header.sizeBytes !== 'number') {
        sock.write('{"type":"ERROR","reason":"bad header fields"}\n'); sock.end(); return;
      }
      if (!isSafeSlug(header.slug)) {
        sock.write('{"type":"ERROR","reason":"invalid slug"}\n'); sock.end(); return;
      }
      if (!Number.isSafeInteger(header.sizeBytes) || header.sizeBytes <= 0) {
        sock.write('{"type":"ERROR","reason":"bad size"}\n'); sock.end(); return;
      }
      const refusal = takeExpectation(sock.remoteAddress, header.slug);
      if (refusal) {
        sock.write(JSON.stringify({ type: 'ERROR', reason: refusal }) + '\n'); sock.end(); return;
      }

      const packDir = path.join(PACKS_DIR, header.slug);
      fs.mkdirSync(packDir, { recursive: true });
      outPath = path.join(packDir, '_incoming-world.zip');
      outStream = fs.createWriteStream(outPath);
      phase = 'body';
      events.emit('progress', { stage: 'recv-start', detail: header.slug });

      // Anything past the newline is part of the body — write it as-is.
      const overflow = headerBytes.slice(nl + 1);
      if (overflow.length) {
        outStream.write(overflow);
        received += overflow.length;
      }
      if (received >= header.sizeBytes) {
        phase = 'done';
        outStream.end(() => completeReceive(sock, header, outPath));
      }
      return;
    }

    // phase === 'body' — chunk is raw bytes.
    outStream.write(chunk);
    received += chunk.length;
    const pct = Math.round((received / header.sizeBytes) * 100);
    if (pct % 5 === 0) events.emit('progress', { stage: 'recv', pct, detail: `${(received/1024/1024).toFixed(1)} MB` });
    if (received >= header.sizeBytes) {
      phase = 'done';
      outStream.end(() => completeReceive(sock, header, outPath));
    }
  });
}

function completeReceive(sock, header, zipPath) {
  try {
    const packDir  = path.join(PACKS_DIR, header.slug);
    const worldDir = path.join(packDir, 'world');

    // Unpack next to the live world first; only swap once it fully extracted.
    // The previous world is kept as world.previous until the next handoff.
    const stagingDir = path.join(packDir, '_incoming-world');
    const previousDir = path.join(packDir, 'world.previous');
    fs.rmSync(stagingDir, { recursive: true, force: true });
    fs.mkdirSync(stagingDir, { recursive: true });
    try {
      safeExtract(new AdmZip(zipPath), stagingDir);
    } catch (err) {
      fs.rmSync(stagingDir, { recursive: true, force: true });
      throw err;
    } finally {
      try { fs.unlinkSync(zipPath); } catch {}
    }
    if (fs.existsSync(worldDir)) {
      fs.rmSync(previousDir, { recursive: true, force: true });
      fs.renameSync(worldDir, previousDir);
    }
    fs.renameSync(stagingDir, worldDir);

    events.emit('received', { slug: header.slug, bytes: header.sizeBytes });
    events.emit('progress', { stage: 'recv-done', detail: header.slug });
    try { sock.write('{"type":"OK"}\n'); sock.end(); } catch {}
  } catch (err) {
    try { sock.write(`{"type":"ERROR","reason":${JSON.stringify(err.message)}}\n`); sock.end(); } catch {}
    events.emit('progress', { stage: 'error', detail: err.message });
  }
}

/**
 * Extract a zip into destDir, rejecting any entry whose resolved path would
 * land outside destDir (zip-slip protection). adm-zip's extractAllTo trusts
 * entry names, so we do the placement ourselves.
 */
function safeExtract(zip, destDir) {
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue;
    const outPath = safeJoin(destDir, entry.entryName);
    fs.mkdirSync(path.dirname(outPath), { recursive: true });
    fs.writeFileSync(outPath, entry.getData());
  }
}

/**
 * path.join that refuses to leave baseDir (absolute paths, "..", drive
 * letters). Use for every path that comes from a zip or a manifest.
 */
function safeJoin(baseDir, rel) {
  const root = path.resolve(baseDir);
  const out = path.resolve(root, String(rel).replace(/\\/g, '/'));
  if (out === root || !out.startsWith(root + path.sep)) {
    throw new Error(`Refusing unsafe path: ${rel}`);
  }
  return out;
}

module.exports = {
  startReceiver, stopReceiver, sendTo, onEvent, WORLD_SYNC_PORT,
  expectWorld, cancelExpectedWorld, isTrustedPeer, safeJoin, safeExtract,
};
