const { test, before, after } = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const net = require('net');
const path = require('path');
const crypto = require('crypto');
const { PACKS, makeZip } = require('./helpers');
const ws = require('../src/worldsync');

const world = (slug) => path.join(PACKS, slug, 'world');

function upload(slug, buf, { sizeBytes = buf.length, cutAfter = null } = {}) {
  return new Promise((resolve) => {
    const s = net.connect(ws.WORLD_SYNC_PORT, '127.0.0.1', () => {
      s.write(JSON.stringify({ slug, sizeBytes }) + '\n');
      if (cutAfter != null) { s.write(buf.slice(0, cutAfter)); setTimeout(() => { s.destroy(); resolve(null); }, 200); }
      else s.write(buf);
    });
    let got = '';
    s.on('data', (d) => { got += d; if (got.includes('\n')) { s.destroy(); resolve(JSON.parse(got)); } });
    s.on('error', () => resolve(null));
  });
}

function seedWorld(slug, text) {
  fs.mkdirSync(world(slug), { recursive: true });
  fs.writeFileSync(path.join(world(slug), 'level.dat'), text);
}
const level = (slug) => fs.readFileSync(path.join(world(slug), 'level.dat'), 'utf8');

before(() => ws.startReceiver());
after(() => ws.stopReceiver());

test('refuses a world upload nobody asked for', async () => {
  seedWorld('pack-a', 'MINE');
  const reply = await upload('pack-a', makeZip({ 'level.dat': 'INTRUDER' }).toBuffer());
  assert.equal(reply.type, 'ERROR');
  assert.match(reply.reason, /no handoff was requested/);
  assert.equal(level('pack-a'), 'MINE');
});

test('accepts the expected upload once, keeping the old world as world.previous', async () => {
  seedWorld('pack-b', 'OLD');
  ws.expectWorld('127.0.0.1', 'pack-b');
  const buf = makeZip({ 'level.dat': 'NEW', 'region/r.0.0.mca': 'x' }).toBuffer();
  assert.equal((await upload('pack-b', buf)).type, 'OK');
  assert.equal(level('pack-b'), 'NEW');
  assert.equal(fs.readFileSync(path.join(PACKS, 'pack-b', 'world.previous', 'level.dat'), 'utf8'), 'OLD');
  // One upload per accepted handoff.
  const again = await upload('pack-b', makeZip({ 'level.dat': 'AGAIN' }).toBuffer());
  assert.equal(again.type, 'ERROR');
  assert.equal(level('pack-b'), 'NEW');
});

test('refuses an upload for a different pack than the handoff', async () => {
  seedWorld('pack-c', 'C');
  ws.expectWorld('127.0.0.1', 'other-pack');
  const reply = await upload('pack-c', makeZip({ 'level.dat': 'X' }).toBuffer());
  assert.equal(reply.type, 'ERROR');
  assert.equal(level('pack-c'), 'C');
  ws.cancelExpectedWorld();
});

test('a transfer cut off halfway leaves the old world and no leftovers', async () => {
  seedWorld('pack-d', 'SAFE');
  ws.expectWorld('127.0.0.1', 'pack-d');
  const buf = makeZip({ 'level.dat': 'HALF', 'big.bin': crypto.randomBytes(200000).toString('base64') }).toBuffer();
  await upload('pack-d', buf, { cutAfter: 1000 });
  await new Promise(r => setTimeout(r, 200));
  assert.equal(level('pack-d'), 'SAFE');
  assert.deepEqual(fs.readdirSync(path.join(PACKS, 'pack-d')).sort(), ['world']);
});

test('a world zip with ../ entries is refused and the old world kept', async () => {
  seedWorld('pack-e', 'KEEP');
  ws.expectWorld('127.0.0.1', 'pack-e');
  const reply = await upload('pack-e', makeZip({ 'level.dat': 'Z', '../../escape.txt': 'bad' }).toBuffer());
  assert.equal(reply.type, 'ERROR');
  assert.equal(level('pack-e'), 'KEEP');
  assert.ok(!fs.existsSync(path.join(PACKS, 'escape.txt')));
  assert.ok(!fs.existsSync(path.join(PACKS, '..', 'escape.txt')));
});

test('only Tailscale and loopback addresses are trusted', () => {
  for (const ip of ['127.0.0.1', '::1', '::ffff:127.0.0.1', '100.64.0.1', '100.101.2.3', '100.127.255.255', 'fd7a:115c:a1e0::1']) {
    assert.ok(ws.isTrustedPeer(ip), ip);
  }
  for (const ip of ['192.168.1.20', '10.0.0.5', '100.63.0.1', '100.128.0.1', '8.8.8.8', '', undefined]) {
    assert.ok(!ws.isTrustedPeer(ip), String(ip));
  }
});

test('safeJoin refuses paths that leave the folder', () => {
  const base = path.join(PACKS, 'x');
  assert.equal(ws.safeJoin(base, 'mods/a.jar'), path.join(base, 'mods', 'a.jar'));
  for (const bad of ['../a', 'mods/../../a', '/etc/passwd', '..\\..\\a', '']) {
    assert.throws(() => ws.safeJoin(base, bad), /unsafe path/, bad);
  }
});
