const { test, after } = require('node:test');
const assert = require('node:assert');
require('./helpers');
const handoff = require('../src/handoff');

after(() => handoff.stop());

test('REQUEST_HANDOFF carries the real sender address, not the claimed one', async () => {
  handoff.setPeerProvider(async () => []);
  await handoff.start();
  const seen = new Promise((resolve) => handoff.once('incoming-handoff', (msg, ack) => {
    ack(true, {}); resolve(msg);
  }));
  const ack = await handoff.requestHandoff('127.0.0.1', 'me', 'pack', 'liar', '100.64.9.9');
  const msg = await seen;
  assert.equal(ack.accepted, true);
  assert.equal(msg.fromIp, '100.64.9.9');
  assert.equal(msg.remoteIp, '127.0.0.1');
});
