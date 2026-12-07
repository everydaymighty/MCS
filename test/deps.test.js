const { test } = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const http = require('http');
const path = require('path');
const { tmp } = require('./helpers');
const deps = require('../src/deps');

test('picks the Java version Minecraft needs', () => {
  assert.equal(deps.requiredJavaFor('1.16.5'), 8);
  assert.equal(deps.requiredJavaFor('1.18.2'), 17);
  assert.equal(deps.requiredJavaFor('1.20.4'), 17);
  assert.equal(deps.requiredJavaFor('1.20.5'), 21);
  assert.equal(deps.requiredJavaFor('1.21.1'), 21);
  assert.equal(deps.requiredJavaFor('26.1'), 25);
  assert.equal(deps.requiredJavaFor(undefined), 21);
});

test('reads Java major versions', () => {
  assert.equal(deps.parseJavaMajor('openjdk version "21.0.4" 2024-07-16'), 21);
  assert.equal(deps.parseJavaMajor('java version "1.8.0_421"'), 8);
  assert.equal(deps.parseJavaMajor('nonsense'), null);
});

test('uses a suitable Java already on PATH instead of downloading', async (t) => {
  const out = require('child_process').spawnSync('java', ['-version'], { encoding: 'utf8' });
  const major = deps.parseJavaMajor(out.stderr);
  if (!major || major < 17) return t.skip('no Java 17+ on PATH here');
  assert.equal(await deps.ensureJava(Math.min(major, 21)), 'java');
  assert.ok(!fs.existsSync(deps.JAVA_DIR), 'nothing should have been downloaded');
});

test('downloadTo streams a file and reports progress', async () => {
  const body = Buffer.alloc(300000, 1);
  const srv = http.createServer((req, res) => { res.setHeader('content-length', body.length); res.end(body); });
  await new Promise(r => srv.listen(0, '127.0.0.1', r));
  const dest = path.join(tmp, 'dl.bin');
  const seen = [];
  try {
    await deps.downloadTo(`http://127.0.0.1:${srv.address().port}/x`, dest, (p) => seen.push(p));
  } finally {
    srv.close();
  }
  assert.equal(fs.statSync(dest).size, body.length);
  assert.equal(seen[seen.length - 1], 100);
});
